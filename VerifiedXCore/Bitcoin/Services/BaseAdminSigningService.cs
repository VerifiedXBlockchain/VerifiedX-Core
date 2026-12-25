using System.Numerics;
using Nethereum.ABI;
using Nethereum.Web3;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// The node operator's signature on a vBTCb contract change (the localhost-only route SignBaseAdminAction): the V3
    /// UPGRADE message for the one move to V4, and on V4 a proposed upgrade or delay change, a proposed removal of
    /// validators or casters that went dark, or a veto of whatever is pending. The node reads the contract's version and admin nonce
    /// itself and signs for the contract and chain it is configured for, in the form that contract reads; the caller names
    /// only the action and its fields. For an upgrade it returns the implementation's code hash, for the operator to
    /// compare with the build they reviewed before handing the signature on.
    /// </summary>
    public static class BaseAdminSigningService
    {
        public const string Upgrade = "UPGRADE";
        public const string ProposeUpgrade = "PROPOSE_UPGRADE";
        public const string ProposeUpgradeDelay = "PROPOSE_UPGRADE_DELAY";
        public const string ProposeRemoval = "PROPOSE_REMOVAL";
        public const string CancelPending = "CANCEL_PENDING";

        /// <summary>The contract's bounds on upgradeDelay() (vBTCb.sol DEFAULT_UPGRADE_DELAY, MAX_UPGRADE_DELAY).</summary>
        private const long MinUpgradeDelay = 48 * 3600, MaxUpgradeDelay = 30 * 24 * 3600;

        public sealed class Request
        {
            public string Action { get; set; } = "";
            public string? Implementation { get; set; }
            public long? DelaySeconds { get; set; }
            [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Validators)] public string[]? Validators { get; set; }
            public string[]? Casters { get; set; }
            public long? VfxBlockHeight { get; set; }
            /// <summary>
            /// PROPOSE_REMOVAL only: validators among <see cref="Validators"/> that the operator names as still running on
            /// VFX but not signing on Base. The node signs the proposal although it sees them live, and does not veto
            /// that proposal on their account while it is pending (BaseRemovalOverride). Every other target is judged as
            /// without it.
            /// </summary>
            [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Validators)] public string[]? NotSigningOnBase { get; set; }
        }

        public sealed class Result
        {
            public bool Success { get; set; }
            public string? Error { get; set; }
            public string? Action { get; set; }
            public int MessageVersion { get; set; }
            public string? AdminNonce { get; set; }
            public string? Digest { get; set; }
            public string? Signature { get; set; }
            public string? Signer { get; set; }
            public string? ImplementationCodeHash { get; set; }
        }

        /// <summary>Stands in for eth_getCode in tests.</summary>
        internal static Func<string, Task<byte[]?>>? ReadCodeForTests;

        public static async Task<Result> SignAsync(Request? req)
        {
            static Result Fail(string error) => new() { Success = false, Error = error };
            if (req == null) return Fail("Empty request");
            if (string.IsNullOrEmpty(Globals.ValidatorAddress)) return Fail("Not running as a validator");
            if (!BaseBridgeService.IsBridgeConfigured) return Fail("Base bridge not configured");

            var action = (req.Action ?? "").Trim().ToUpperInvariant();
            if (action is not (Upgrade or ProposeUpgrade or ProposeUpgradeDelay or ProposeRemoval or CancelPending))
                return Fail("Unknown action");
            var view = await BaseBridgeService.ReadSignerViewAsync();
            if (view == null) return Fail("Could not read the Base contract");
            var v3 = action == Upgrade;
            if (v3 && view.MessageVersion != 3) return Fail($"UPGRADE is the V3 contract's message; this contract reads version {view.MessageVersion}");
            // V4/V5 before Globals.BaseBridgeV6Height, V6 from it (TM-B2): the same actions under that version's domain.
            var expected = VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1);
            if (!v3 && view.MessageVersion != expected) return Fail($"{action} needs a version {expected} contract; this one reads version {view.MessageVersion}");

            long chainId = BaseBridgeService.BaseChainId;
            var contract = BaseBridgeService.ContractAddress;
            string? codeHash = null;
            byte[] digest;
            Action? beforeSigning = null;
            switch (action)
            {
                case Upgrade:
                case ProposeUpgrade:
                    if (!IsAddress(req.Implementation)) return Fail("Implementation must be a 0x address");
                    var code = await ReadCodeAsync(req.Implementation!.Trim());
                    if (code == null) return Fail("Could not read the implementation's code");
                    if (code.Length == 0) return Fail("No contract at the implementation address");
                    codeHash = Hex(VbtcbTypedData.Keccak(code));
                    digest = v3
                        ? V3UpgradeHash(req.Implementation.Trim(), view.AdminNonce, chainId, contract)
                        : VbtcbTypedData.ProposeUpgradeDigest(req.Implementation.Trim(), view.AdminNonce, chainId, contract, view.MessageVersion);
                    break;
                case ProposeUpgradeDelay:
                    if (req.DelaySeconds is not long delay || delay < MinUpgradeDelay || delay > MaxUpgradeDelay)
                        return Fail($"DelaySeconds must be from {MinUpgradeDelay} to {MaxUpgradeDelay}");
                    digest = VbtcbTypedData.ProposeUpgradeDelayDigest(delay, view.AdminNonce, chainId, contract, view.MessageVersion);
                    break;
                case ProposeRemoval:
                    var targets = (req.Validators ?? Array.Empty<string>()).Select(t => t?.Trim() ?? "").ToArray();
                    var casterTargets = (req.Casters ?? Array.Empty<string>()).Select(t => t?.Trim() ?? "").ToArray();
                    if (targets.Length + casterTargets.Length == 0) return Fail("Name the validators or casters to remove");
                    if (targets.Any(t => !IsAddress(t))) return Fail("Validators must be 0x addresses");
                    if (casterTargets.Any(t => !IsAddress(t))) return Fail("Casters must be 0x addresses");
                    if (targets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length) return Fail("Validators repeat an address");
                    if (casterTargets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != casterTargets.Length) return Fail("Casters repeat an address");
                    if (targets.Any(t => !view.Validators.Contains(t, StringComparer.OrdinalIgnoreCase))) return Fail("Every address must be a validator on the contract");
                    if (casterTargets.Any(t => !view.CasterList.Contains(t, StringComparer.OrdinalIgnoreCase))) return Fail("Every caster must be a caster on the contract");
                    // The way out for validators and casters that went dark: not for one that still runs as a vBTC
                    // validator, or that still sits in the caster committee. Judged by the rule the members' veto of a
                    // pending removal is judged by, at this node's tip, so what is signed here is not what it cancels.
                    // On V6 that rule is the list the seats rule keeps (BaseSignerSetPolicy.KeptForRemovalV6At), before it
                    // whether the validator was seen on VFX (BaseSignerSetPolicy.LiveForRemovalAt).
                    // A validator the operator names as not signing on Base is not held back by either: that is the very
                    // case, and only the operator can say it (this route answers the node's own operator only).
                    var notSigning = (req.NotSigningOnBase ?? Array.Empty<string>()).Select(t => t?.Trim() ?? "").ToArray();
                    if (notSigning.Any(t => !targets.Contains(t, StringComparer.OrdinalIgnoreCase)))
                        return Fail("NotSigningOnBase names only validators the proposal removes");
                    var signingTip = Globals.LastBlock?.Height ?? -1;
                    var unnamed = targets.Where(t => !notSigning.Contains(t, StringComparer.OrdinalIgnoreCase)).ToArray();
                    var stillLive = BaseSignerSetPolicy.LiveForRemovalAt(signingTip);
                    if (view.MessageVersion == VbtcbTypedData.MessageVersionV6)
                    {
                        var kept = BaseSignerSetPolicy.KeptForRemovalV6At(signingTip);
                        if (unnamed.FirstOrDefault(t => kept.Contains(t.ToLowerInvariant())) is { } seat)
                            return Fail($"{seat} is kept on the V6 list (a seat, a seat an outage suspended, or a suspended seat on its way back); name it in NotSigningOnBase if it no longer signs on Base");
                        // From the Base list rule a removal may not leave fewer than the floor on the contract, or a list that fewer can
                        // block without the seats missing from it (what the members' veto cancels), unless the operator names the
                        // validators it removes as no longer signing.
                        // A validator change pending on the contract can run beside it, before or after.
                        var ejectedNow = BaseSignerSetPolicy.EjectionsAt(signingTip).Keys.ToHashSet(StringComparer.Ordinal);
                        if (unnamed.Any(t => !ejectedNow.Contains(t.ToLowerInvariant()))
                            && BaseSignerSetPolicy.FloorV6(VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(signingTip)) is int floor)
                        {
                            if (await BaseValidatorSyncService.StandingChangeAsync() is not { } standing)
                                return Fail("Could not read the Base contract's pending validator change");
                            var onList = targets.Where(t => view.Validators.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
                            if (BaseSignerSetPolicy.LeastLeftBy(view.Validators, onList, standing.Remove, standing.Add.Count) < floor)
                                return Fail($"The removal would leave fewer than {floor} validators on the V6 list (two thirds of the seats' reference), counting the pending validator change; name them in NotSigningOnBase if they no longer sign on Base");
                            if (BaseSignerSetPolicy.WeakensTheList(signingTip, view.Validators, onList, standing.Remove, standing.Add))
                                return Fail("The removal would leave a V6 list that a group with less than a third of the seats could block, because seats are missing from it; the validators' own change takes them off with new ones in their place. Name them in NotSigningOnBase if they no longer sign on Base");
                        }
                    }
                    else if (stillLive.LiveValidator(unnamed) is { } live)
                        return Fail($"{live} is still a registered vBTC validator (seen on VFX in the last {BaseSignerSetPolicy.RemovalLiveBlocks} blocks)");
                    if (stillLive.LiveCaster(casterTargets) is { } sitting) return Fail($"{sitting} is still in the caster committee");
                    if (req.VfxBlockHeight is not long height || height < 0) return Fail("VfxBlockHeight required");
                    // V6 has no casters: its removal names validators only, in ascending order (it refuses any other).
                    if (view.MessageVersion == VbtcbTypedData.MessageVersionV6
                        && !targets.Select(t => t.ToLowerInvariant()).SequenceEqual(targets.Select(t => t.ToLowerInvariant()).OrderBy(t => t, StringComparer.Ordinal).Distinct()))
                        return Fail("A V6 removal names its validators in ascending address order, each once");
                    digest = view.MessageVersion == VbtcbTypedData.MessageVersionV6
                        ? VbtcbTypedData.ProposeRemovalDigestV6(targets, height, view.AdminNonce, chainId, contract)
                        : VbtcbTypedData.ProposeRemovalDigest(targets, casterTargets, height, view.AdminNonce, chainId, contract);
                    if (notSigning.Length > 0)
                    {
                        // Recorded under the digest signed and the nonce it is good at, with the removal pending now (if
                        // any): that one is not the proposal this signature makes.
                        var pendingNow = await BaseBridgeService.ReadPendingRemovalAsync();
                        if (pendingNow == null) return Fail("Could not read the Base contract's pending removal");
                        var (signedDigest, signedAt) = (digest, view.AdminNonce);
                        beforeSigning = () => VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.Save(contract, signedDigest, signedAt, notSigning, pendingNow);
                    }
                    break;
                default:
                    digest = VbtcbTypedData.CancelPendingDigest(view.AdminNonce, chainId, contract, view.MessageVersion);
                    break;
            }

            var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
            if (account == null) return Fail("Validator account not loaded");
            var priv = KeyParsing.SigningKeyBytesFromStored(account.GetKey);
            if (priv == null) return Fail(BaseBridgeAttestationService.ValidatorKeyUnreadable);
            // Written before the signature is made: a proposal signed for must not be one this node then vetoes.
            beforeSigning?.Invoke();
            var signature = v3 ? ValidatorEthKeyService.EthSignMessageHex(digest, priv) : ValidatorEthKeyService.SignDigestHex(digest, priv);
            LogUtility.Log($"[BaseAdminSign] Signed {action} at admin nonce {view.AdminNonce} on {contract}" + (codeHash != null ? $" for {req.Implementation} (code hash {codeHash})" : "")
                + (beforeSigning != null ? $", naming {string.Join(", ", req.NotSigningOnBase!)} as not signing on Base" : ""), "BaseAdminSigningService");

            return new Result
            {
                Success = true, Action = action, MessageVersion = view.MessageVersion, AdminNonce = view.AdminNonce.ToString(),
                Digest = Hex(digest), Signature = signature, Signer = ValidatorEthKeyService.DeriveBaseAddress(priv), ImplementationCodeHash = codeHash,
            };
        }

        /// <summary>V3 upgradeWithValidatorApproval: keccak256(abi.encodePacked("UPGRADE", impl, adminNonce, chainid, contract)).</summary>
        internal static byte[] V3UpgradeHash(string implementation, BigInteger adminNonce, long chainId, string contractAddress) =>
            Nethereum.Util.Sha3Keccack.Current.CalculateHash(new ABIEncode().GetABIEncodedPacked(
                new ABIValue("string", Upgrade),
                new ABIValue("address", implementation),
                new ABIValue("uint256", adminNonce),
                new ABIValue("uint256", new BigInteger(chainId)),
                new ABIValue("address", contractAddress)));

        private static async Task<byte[]?> ReadCodeAsync(string address)
        {
            if (ReadCodeForTests != null) return await ReadCodeForTests(address);
            // The code as BaseRpc.RequiredAgreement providers give it alike: no single provider's word on what an upgrade runs.
            var code = await BaseRpc.AuthorizingAgreedAsync(async (web3, at) =>
            {
                var hex = await web3.Eth.GetCode.SendRequestAsync(address, at);
                var body = (hex ?? "").StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex![2..] : hex ?? "";
                return Convert.FromHexString(body);
            }, bytes => Convert.ToHexString(bytes));
            return code.Answered ? code.Value : null;
        }

        private static bool IsAddress(string? a)
        {
            var t = (a ?? "").Trim();
            return t.Length == 42 && t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && t[2..].All(Uri.IsHexDigit);
        }

        private static string Hex(byte[] b) => "0x" + Convert.ToHexString(b).ToLowerInvariant();
    }
}
