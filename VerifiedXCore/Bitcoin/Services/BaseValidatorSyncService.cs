using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Keeps the vBTCb contract's validator set in step with VFX (BaseSignerSetPolicy). The signing half: a validator signs
    /// an AddValidators or RemoveValidators only when it is exactly the change this node computes for the current epoch
    /// from its own chain and its own read of the contract, so whoever asks cannot choose what is signed. Only on a
    /// version 4 contract, whose typed messages cannot be read as anything else, and from BaseBridgeV4Height.
    /// </summary>
    public static class BaseValidatorSyncService
    {
        /// <summary>
        /// Pure selection rule for the Base minting set: with <paramref name="castersOnly"/>, only
        /// registered validators that are ALSO committee casters qualify (empty committee => empty
        /// set, fail closed). Otherwise every registered public validator qualifies (legacy).
        /// </summary>
        public static List<VBTCValidator> SelectBaseValidatorSet(IEnumerable<VBTCValidator>? validators, HashSet<string>? committee, bool castersOnly)
        {
            var list = (validators ?? Enumerable.Empty<VBTCValidator>()).Where(v => v != null && !string.IsNullOrEmpty(v.ValidatorAddress)).ToList();
            if (!castersOnly) return list;
            if (committee == null || committee.Count == 0) return new List<VBTCValidator>();
            return list.Where(v => committee.Contains(v.ValidatorAddress)).ToList();
        }

        /// <summary>The validators the caster attestation loop asks (a user's own node asks the contract's validators: UserBridgeMintService).</summary>
        public static List<VBTCValidator> SelectAttestingValidators()
        {
            var committee = BridgeCasterConsensus.GetCommitteeForHeight(Globals.LastBlock?.Height ?? 0);
            return SelectBaseValidatorSet(VBTCValidatorRegistry.GetPublicValidators(), committee, Globals.BaseValidatorSetCastersOnly);
        }

        /// <summary>Request body of <c>valapi/Validator/SignValidatorUpdate</c>.</summary>
        public class ValidatorUpdateSignRequest
        {
            /// <summary>ADD or REMOVE (validators), CASTERS, or CANCEL (a pending removal that names a live member); on V6 CHANGE, CANCEL, EJECTED (<see cref="Ejected"/>), GONE (<see cref="Gone"/>) or SEAT (<see cref="SeatAhead"/>).</summary>
            public string Action { get; set; } = "";
            /// <summary>The batch, in the order it is sent (for CASTERS, the casters added).</summary>
            [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Validators)] public string[] TargetAddresses { get; set; } = Array.Empty<string>();
            /// <summary>For CASTERS, the casters removed, in the order they are sent.</summary>
            [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Validators)] public string[] RemoveAddresses { get; set; } = Array.Empty<string>();
            /// <summary>The epoch boundary the change is computed at.</summary>
            public long VfxBlockHeight { get; set; }
            /// <summary>The contract's admin nonce the signature is for.</summary>
            public string AdminNonce { get; set; } = "";
            /// <summary>
            /// The requesting validator's VFX public key and its signature over <see cref="RequestMessage"/>. The epoch's
            /// additions in full are signed for anyone; a part of them only at the request of a validator or caster on the
            /// contract, as the member collecting signatures sends it.
            /// </summary>
            public string RequesterPublicKey { get; set; } = "";
            public string RequesterSignature { get; set; } = "";
            /// <summary>For SEAT, the requester's signatures for its own seat, ahead of time (<see cref="SeatAhead"/>); null otherwise, and then not sent.</summary>
            [VerifiedXCore.Utilities.JsonBound(Bytes = 16 * 1024)] [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
            public string? SeatSignatures { get; set; }
            /// <summary>
            /// For a V6 CHANGE, by place in TargetAddresses: that validator's signature that it is there (<see cref="SeatHereDigest"/>), or
            /// empty. Not among what the requester signs: each one is judged by itself.
            /// </summary>
            [VerifiedXCore.Utilities.JsonBound(VerifiedXCore.Utilities.ListSize.Validators)] [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
            public string[]? Here { get; set; }
        }

        /// <summary>What a requester signs: the request's every field but its own signature and those of others (<see cref="ValidatorUpdateSignRequest.Here"/>).</summary>
        internal static string RequestMessage(ValidatorUpdateSignRequest r) => string.Join("|", "VBTCB-SIGNER-UPDATE",
            (r.Action ?? "").Trim().ToUpperInvariant(), string.Join(",", r.TargetAddresses ?? Array.Empty<string>()),
            string.Join(",", r.RemoveAddresses ?? Array.Empty<string>()), r.VfxBlockHeight.ToString(), r.AdminNonce ?? "", r.RequesterPublicKey ?? "")
            + (r.SeatSignatures == null ? "" : "|" + r.SeatSignatures);

        /// <summary>A request as this node sends it, signed with its validator key.</summary>
        internal static ValidatorUpdateSignRequest SignedRequest(string action, string[] targets, string[]? removes, long epoch, string nonce, string? seatSignatures = null, string[]? here = null)
        {
            var req = new ValidatorUpdateSignRequest { Action = action, TargetAddresses = targets, RemoveAddresses = removes ?? Array.Empty<string>(), VfxBlockHeight = epoch, AdminNonce = nonce, SeatSignatures = seatSignatures, Here = here };
            var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
            if (account?.GetPrivKey != null && !string.IsNullOrEmpty(account.PublicKey))
            {
                req.RequesterPublicKey = account.PublicKey;
                req.RequesterSignature = VerifiedXCore.Services.SignatureService.CreateSignature(RequestMessage(req), account.GetPrivKey, account.PublicKey);
            }
            return req;
        }

        internal const string PartOfTheAdditionsReason =
            "A part of the epoch's additions is signed only at the request of a validator or caster on the contract.";

        /// <summary>Whether the request is signed by a validator or caster on the contract.</summary>
        private static bool RequestedByMember(ValidatorUpdateSignRequest req, BaseBridgeService.SignerView view)
        {
            if (RequesterOf(req) == null) return false;
            var baseAddress = BaseSignerSetPolicy.BaseAddressOf(req.RequesterPublicKey);
            return baseAddress.Length > 0
                && (view.Validators.Contains(baseAddress, StringComparer.OrdinalIgnoreCase) || view.CasterList.Contains(baseAddress, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>The VFX address whose key signed the request, or null.</summary>
        private static string? RequesterOf(ValidatorUpdateSignRequest req)
        {
            var pub = req.RequesterPublicKey;
            if (string.IsNullOrEmpty(pub) || string.IsNullOrEmpty(req.RequesterSignature)) return null;
            string address;
            try { address = AccountData.GetHumanAddress(pub); } catch { return null; }
            return string.IsNullOrEmpty(address) || !VerifiedXCore.Services.SignatureService.VerifySignature(address, RequestMessage(req), req.RequesterSignature) ? null : address;
        }

        internal const string AdminChangesNotSignedReason =
            "This node signs Base validator ADD/REMOVE messages only for a version 4 contract, from BaseBridgeV4Height.";

        /// <summary>A V4 contract upgraded from V3 has no casters until they are added; the validators alone change nothing.</summary>
        internal const string NoCastersYetReason = "The Base contract has no casters yet: they are added before any validator change.";

        /// <summary>
        /// A request this node will sign: the digest, and the once-an-epoch log it is recorded in (an addition or a caster
        /// change signed as a member of the contract; null for anything else).
        /// </summary>
        internal sealed record Authorized(byte[] Digest, string Action, string? LogKey, long Epoch, string AdminNonce,
            IReadOnlyList<string>? LogAdded = null, IReadOnlyList<string>? LogRemoved = null);

        /// <summary>The once-an-epoch log of caster changes this node signed as a member.</summary>
        private static string CasterLogKey => BaseBridgeService.ContractAddress + "#casters";

        /// <param name="leftOutSigned">Filled, when given, with the own-seat signatures of candidates a part leaves out that
        /// signed for this node when it checked them (<see cref="LeftOutRefusalAsync"/>); from the Base list rule on a V6 contract also, when
        /// this node signs, with those of the request's that it does not show to be there.</param>
        /// <param name="here">Filled, when given, with signatures of new seats that they are there (<see cref="SeatHereDigest"/>): this
        /// node's own when it is one of them, else those it was given when it checked them.</param>
        internal static async Task<(Authorized? Ok, string Reason)> AuthorizeAsync(ValidatorUpdateSignRequest? req, IDictionary<string, string>? leftOutSigned = null, IDictionary<string, string>? here = null)
        {
            if (req == null) return (null, "Empty request");
            if (string.IsNullOrEmpty(Globals.ValidatorAddress)) return (null, "Not a validator");
            if (!BaseBridgeService.IsBridgeConfigured) return (null, "Base bridge not configured");
            var action = (req.Action ?? "").Trim().ToUpperInvariant();
            if (action is not ("ADD" or "REMOVE" or "CASTERS" or "CANCEL" or "CHANGE" or Ejected or Gone)) return (null, "Unsupported action");
            // V6 (Globals.BaseBridgeV6Height, TM-B2): one change of the list to the seats, judged at the seats' change point;
            // and the removal of seats ejected by evidence, judged at once (B4), or of validators that lost their seat, when the change does not go.
            if (VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1) == VbtcbTypedData.MessageVersionV6)
                return action == "CHANGE" ? await AuthorizeChangeV6Async(req, leftOutSigned, here)
                    : action == "CANCEL" ? await AuthorizeCancelV6Async(req)
                    : action == Ejected ? await AuthorizeEjectedRemovalV6Async(req)
                    : action == Gone ? await AuthorizeGoneRemovalV6Async(req)
                    : (null, "From the V6 height the Base list changes by CHANGE only.");
            if (action is "CHANGE" or Ejected or Gone) return (null, $"{action} is the V6 contract's message.");
            var casters = action == "CASTERS";
            var cancel = action == "CANCEL";

            // Everything this node can judge by itself comes before the contract is read: a request it refuses anyway
            // costs it no Base call.
            if (req.VfxBlockHeight < Globals.BaseBridgeV4Height) return (null, AdminChangesNotSignedReason);
            var tip = Globals.LastBlock?.Height ?? -1;
            var epoch = BaseSignerSetPolicy.EpochAt(tip);
            if (req.VfxBlockHeight != epoch) return (null, "VfxBlockHeight is not the current epoch boundary");
            if (tip - epoch < BaseSignerSetPolicy.SettleBlocks) return (null, "The epoch boundary is not settled yet");
            if (BaseBridgeAttestationService.NotReadyToAttest() is { } notReady) return (null, notReady);
            var targets = (req.TargetAddresses ?? Array.Empty<string>()).Select(t => (t ?? "").Trim()).ToArray();
            var removing = casters ? (req.RemoveAddresses ?? Array.Empty<string>()).Select(t => (t ?? "").Trim()).ToArray() : Array.Empty<string>();
            if (!cancel && (targets.Length + removing.Length == 0 || targets.Concat(removing).Any(t => !BaseSignerSetPolicy.IsAddress(t)))) return (null, "Invalid target address");

            var view = await SignerViewForSigningAsync(req.AdminNonce);
            if (view == null) return (null, "Could not read the Base contract");
            if (view.MessageVersion != VbtcbTypedData.MessageVersion) return (null, AdminChangesNotSignedReason);
            if (!casters && !cancel && view.CasterList.Count == 0) return (null, NoCastersYetReason);
            if (req.AdminNonce != view.AdminNonce.ToString()) return (null, "Admin nonce is not the contract's");

            // A member is on either of the contract's lists: the change needs both groups' signatures.
            var myBase = ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress);
            var asMember = !string.IsNullOrEmpty(myBase)
                && (view.Validators.Contains(myBase, StringComparer.OrdinalIgnoreCase) || view.CasterList.Contains(myBase, StringComparer.OrdinalIgnoreCase));
            long chainId = BaseBridgeService.BaseChainId;

            if (cancel)
            {
                // A veto only for a removal that would push out a member this node sees live: one that merely clears
                // validators or casters gone dark is left to run.
                if (!asMember) return (null, "Only a validator or caster on the contract signs a cancellation");
                var pending = await PendingForSigningAsync();
                if (pending == null) return (null, "Could not read the Base contract");
                // Judged on what this node already knows of the pending removal: a request never makes it read Base for more.
                if (LiveTargetOf(pending, tip, view.AdminNonce, view.Validators, await StandingChangeForVetoAsync(view)) == null)
                    return (null, "No pending removal names a validator or caster that is still live");
                return (new Authorized(VetoDigest(pending, view.AdminNonce, chainId, BaseBridgeService.ContractAddress), action, null, epoch, view.AdminNonce.ToString()), "");
            }

            if (casters)
            {
                var casterPlan = BaseSignerSetPolicy.CastersForEpoch(epoch, view.CasterList);
                if (casterPlan == null) return (null, "No block at the epoch boundary");
                // The removal exactly as computed; of the additions, those that signed their own seat, in plan order (one
                // that does not answer waits for the next epoch rather than holding the others back).
                if (casterPlan.Empty || !InPlanOrder(targets, casterPlan.Add) || !removing.SequenceEqual(casterPlan.Remove, StringComparer.OrdinalIgnoreCase))
                    return (null, "Not the caster change this node computes for the epoch");
                // A caster left out of the additions waits an epoch: only a member collecting signatures leaves one out.
                if (targets.Length < casterPlan.Add.Count && !RequestedByMember(req, view)) return (null, PartOfTheAdditionsReason);
                if (targets.Length < casterPlan.Add.Count
                    && await LeftOutRefusalAsync(action, casterPlan.Add, targets, removing, epoch, view,
                        VbtcbTypedData.UpdateCastersDigest(casterPlan.Add.ToArray(), removing, epoch, view.AdminNonce, chainId, BaseBridgeService.ContractAddress), leftOutSigned) is { } casterLeftOut)
                    return (null, casterLeftOut);
                var castersAfter = view.CasterList.Count - removing.Length + targets.Length;
                if (castersAfter < BaseSignerSetPolicy.MinCasters || castersAfter > BaseSignerSetPolicy.MaxCasters)
                    return (null, "The caster change would leave the contract outside 3 to 10 casters");
                if (!asMember && !targets.Contains(myBase, StringComparer.OrdinalIgnoreCase))
                    return (null, "Only a validator or caster on the contract, or a caster being added, signs a caster change");
                if (asMember && BaseSignerSignLog.WentThrough(CasterLogKey, epoch, view.CasterList, view.CasterList))
                    return (null, "This node already signed a caster change that went through this epoch");
                return (new Authorized(VbtcbTypedData.UpdateCastersDigest(targets, removing, epoch, view.AdminNonce, chainId, BaseBridgeService.ContractAddress),
                    action, asMember ? CasterLogKey : null, epoch, view.AdminNonce.ToString(), casterPlan.Add, casterPlan.Remove), "");
            }

            var plan = BaseSignerSetPolicy.ForEpoch(epoch, view.Validators);
            if (plan == null) return (null, "No block at the epoch boundary");
            var add = action == "ADD";
            if (!add)
            {
                if (!asMember) return (null, "Only a validator or caster on the contract signs a removal");
                if (!targets.SequenceEqual(plan.Removes, StringComparer.OrdinalIgnoreCase)) return (null, "Not the removal this node computes for the epoch");
                // One removal an epoch: the next batch, computed against the smaller set, waits for the next boundary, so
                // fewer than a third leave in an epoch however often the loop runs.
                if (RemovalDone(epoch, view)) return (null, "This node already signed a removal that went through this epoch");
            }
            else
            {
                if (plan.Removes.Count > 0) return (null, "This epoch's removals come first");
                if (!InPlanOrder(targets, plan.Adds)) return (null, "Not an addition this node computes for the epoch");
                // A validator left out of the additions waits an epoch: only a member collecting signatures leaves one out.
                if (targets.Length < plan.Adds.Count && !RequestedByMember(req, view)) return (null, PartOfTheAdditionsReason);
                if (targets.Length < plan.Adds.Count
                    && await LeftOutRefusalAsync(action, plan.Adds, targets, null, epoch, view,
                        VbtcbTypedData.AddValidatorsDigest(plan.Adds.ToArray(), epoch, view.AdminNonce, chainId, BaseBridgeService.ContractAddress), leftOutSigned) is { } leftOutSigns)
                    return (null, leftOutSigns);
                if (!asMember && !targets.Contains(myBase, StringComparer.OrdinalIgnoreCase))
                    return (null, "Only a validator or caster on the contract, or one being added, signs an addition");
                if (asMember && BaseSignerSignLog.WentThrough(BaseBridgeService.ContractAddress, epoch, view.Validators, view.Validators))
                    return (null, "This node already signed an addition that went through this epoch");
            }

            var digest = add
                ? VbtcbTypedData.AddValidatorsDigest(targets, epoch, view.AdminNonce, chainId, BaseBridgeService.ContractAddress)
                : VbtcbTypedData.RemoveValidatorsDigest(targets, epoch, view.AdminNonce, chainId, BaseBridgeService.ContractAddress);
            return (new Authorized(digest, action, add && asMember ? BaseBridgeService.ContractAddress : add ? null : RemovalLogKey, epoch, view.AdminNonce.ToString(),
                add ? plan.Adds : null, add ? null : plan.Removes), "");
        }

        /// <summary>
        /// A V6 change this node signs: exactly the one it computes for the seats' change point (TM-B2), the contract's admin
        /// nonce, and signed by a validator on the contract or by one being added (for its own seat).
        /// </summary>
        private static async Task<(Authorized? Ok, string Reason)> AuthorizeChangeV6Async(ValidatorUpdateSignRequest req, IDictionary<string, string>? leftOutSigned, IDictionary<string, string>? here)
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            var changePoint = VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip);
            if (changePoint < 0 || req.VfxBlockHeight != changePoint) return (null, "VfxBlockHeight is not the seats' current change point");
            if (tip - changePoint < BaseSignerSetPolicy.SettleBlocks) return (null, "The change point is not settled yet");
            if (BaseSignerSetPolicy.BeforeTheFirstChangeV6(changePoint)) return (null, "The list is first changed at the change point after the V6 height");
            if (BaseBridgeAttestationService.NotReadyToAttest() is { } notReady) return (null, notReady);
            var add = (req.TargetAddresses ?? Array.Empty<string>()).Select(t => (t ?? "").Trim().ToLowerInvariant()).ToArray();
            var remove = (req.RemoveAddresses ?? Array.Empty<string>()).Select(t => (t ?? "").Trim().ToLowerInvariant()).ToArray();
            if (add.Length + remove.Length == 0 || add.Concat(remove).Any(t => !BaseSignerSetPolicy.IsAddress(t))) return (null, "Invalid target address");

            var view = await SignerViewForSigningAsync(req.AdminNonce);
            if (view == null) return (null, "Could not read the Base contract");
            if (view.MessageVersion != VbtcbTypedData.MessageVersionV6) return (null, "CHANGE is the V6 contract's message");
            if (req.AdminNonce != view.AdminNonce.ToString()) return (null, "Admin nonce is not the contract's");
            var contacts = BaseSignerSetPolicy.SeatContactsV6(tip);
            var target = BaseSignerSetPolicy.TargetV6(changePoint, tip + 1, contacts);
            if (target == null) return (null, "No seats are kept");
            if (BaseSignerSetPolicy.DrawSeedV6(changePoint, view.AdminNonce) is not { } drawSeed) return (null, "The change point has no seed yet");
            // A removal pending beside the change takes its validators off too (BaseSignerSetPolicy.ChangeTo keeps the minimum counting it).
            var pendingRemoval = await PendingForSigningAsync();
            if (pendingRemoval == null) return (null, "Could not read the Base contract");
            var alsoLeaving = RemovalStands(pendingRemoval, TimeUtil.GetTime()) ? pendingRemoval.Validators : null;
            var change = BaseSignerSetPolicy.ChangeTo(changePoint, target, view.Validators, drawSeed, alsoLeaving, contacts);
            // From the Base list rule who signs says which of the additions go, and so how many may leave (BySignaturesV6).
            var rule = view.SeatSignatures ? BaseSignerSetPolicy.BySignaturesV6.Of(change, target, view.Validators, drawSeed, alsoLeaving, contacts) : null;
            if (!InPlanOrder(add, change.Add) || (rule == null && !remove.SequenceEqual(change.Remove, StringComparer.Ordinal))) return (null, NotThisChangeReason);
            var myBase = (ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress) ?? "").ToLowerInvariant();
            // On a contract that takes seat signatures a new validator signs its own seat alone, for any request whose change
            // adds it: the signature names no other validator, so it holds whichever of them the change adds, and whoever
            // holds it can hand it on (a member that checked this validator, to the member collecting).
            byte[] SeatDigest(string validator) =>
                VbtcbTypedData.AcceptSeatDigest(validator, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            if (view.SeatSignatures && myBase.Length > 0 && add.Contains(myBase) && !view.Validators.Contains(myBase, StringComparer.OrdinalIgnoreCase))
            {
                if (here != null && AccountData.GetSingleAccount(Globals.ValidatorAddress) is { } own && KeyParsing.SigningKeyBytesFromStored(own.GetKey) is { } priv)
                    here[myBase] = ValidatorEthKeyService.SignDigestHex(SeatHereDigest(myBase, changePoint, drawSeed), priv);
                return (new Authorized(SeatDigest(myBase), "CHANGE", null, changePoint, view.AdminNonce.ToString(), add, remove), "");
            }
            // From the Base list rule this node signs what goes by all it knows itself: who shows that it is there, to the one that
            // asks or to this node, and who signed ahead of time. When that is another change, the one that asks is given what this
            // node knows, and works the change out anew. So nobody chooses who goes, whoever sends the change and whichever seats
            // answer it: neither one that is there and is left out, nor one that is away and is not needed.
            if (rule != null)
            {
                if (!view.Validators.Contains(myBase, StringComparer.OrdinalIgnoreCase)) return (null, "Only a validator on the contract, or one being added, signs a change");
                if (change.Add.Count > 0 && !RequestedByMember(req, view)) return (null, PartOfTheAdditionsReason);
                // A sender passes on only what it has checked itself: a wrong one ends it. One that held is not calculated again.
                var there = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (a, proof) in add.Zip(req.Here ?? Array.Empty<string>()))
                {
                    if (string.IsNullOrEmpty(proof)) continue;
                    if (!(_hereHeld.TryGetValue(a, out var held) && held == (changePoint, drawSeed, proof)))
                    {
                        if (!IsHere(a, proof, changePoint, drawSeed)) break;
                        _hereHeld[a] = (changePoint, drawSeed, proof);
                    }
                    there.Add(a);
                }
                var (signed, shown) = await AskNewSeatsAsync(change.Add.Where(a => !there.Contains(a)).ToList(), change.Add, rule.Goes(change.Add).Remove, changePoint, view, SeatDigest,
                    drawSeed, LeftOutDeadline, TimeSpan.FromMinutes(1));
                var goes = rule.Goes(there.Concat(shown.Keys).ToList(), add.Concat(signed.Keys));
                var signs = add.SequenceEqual(goes.Add, StringComparer.Ordinal) && remove.SequenceEqual(goes.Remove, StringComparer.Ordinal);
                // Those that go and are not in the request first, then those that are there: the reply has a limit. When this node signs, those
                // in the request that do not show there that they are there: the one that asks may hold nothing of them.
                if (leftOutSigned != null && here != null)
                    foreach (var a in signed.Keys.Where(a => !signs || add.Contains(a)).OrderByDescending(a => goes.Add.Contains(a) && !add.Contains(a)).ThenByDescending(shown.ContainsKey).ThenBy(a => a, StringComparer.Ordinal))
                    {
                        if (leftOutSigned.Count + here.Count + 2 > MaxLeftOutSignaturesHandedBack) break;
                        leftOutSigned[a] = signed[a];
                        if (shown.TryGetValue(a, out var proof)) here[a] = proof;
                    }
                if (!signs)
                    return (null, goes.Add.FirstOrDefault(a => !add.Contains(a)) is { } leftOut ? $"{LeftOutSignsReason}: {leftOut}"
                        : goes.Add.Length < add.Length ? AdditionsWaitReason : NotThisChangeReason);
                if (BaseSignerSetPolicy.LeftAfter(view.Validators, remove, add.Length, alsoLeaving) < BaseSignerSetPolicy.MinValidators)
                    return (null, $"The change would leave fewer than {BaseSignerSetPolicy.MinValidators} validators on the contract");
                return (new Authorized(VbtcbTypedData.ProposeValidatorChangeDigest(add, remove, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress),
                    "CHANGE", null, changePoint, view.AdminNonce.ToString(), add, remove), "");
            }
            // An addition that does not sign its own seat must not hold the change back. A member collecting signatures may
            // leave it out: then this node first asks each one left out itself, and refuses if any signs (as for V5 ADD). So for
            // a change of the removals alone: signed without the newcomers only when none of them answers, so removals never
            // wait on a newcomer that is down, and a member cannot keep the ones that answer off the list a delay longer.
            if (add.Length < change.Add.Count)
            {
                if (!RequestedByMember(req, view)) return (null, PartOfTheAdditionsReason);
                if (await LeftOutRefusalAsync("CHANGE", change.Add, add, remove, changePoint, view,
                        VbtcbTypedData.ProposeValidatorChangeDigest(change.Add, remove, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress), leftOutSigned,
                        view.SeatSignatures ? SeatDigest : null) is { } leftOutSigns)
                    return (null, leftOutSigns);
                // A shorter change still leaves the contract its minimum, beside a pending removal too, or the contract refuses it.
                if (BaseSignerSetPolicy.LeftAfter(view.Validators, remove, add.Length, alsoLeaving) < BaseSignerSetPolicy.MinValidators)
                    return (null, $"The change would leave fewer than {BaseSignerSetPolicy.MinValidators} validators on the contract");
            }
            if (!view.Validators.Contains(myBase, StringComparer.OrdinalIgnoreCase) && !add.Contains(myBase))
                return (null, "Only a validator on the contract, or one being added, signs a change");
            return (new Authorized(VbtcbTypedData.ProposeValidatorChangeDigest(add, remove, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress),
                "CHANGE", null, changePoint, view.AdminNonce.ToString(), add, remove), "");
        }

        internal const string NotThisChangeReason = "Not the change this node computes for the seats' change point";

        internal const string AdditionsWaitReason =
            "By the new seats that are there and those that signed ahead of time, not all of these additions go";

        /// <summary>
        /// A V6 veto this node signs: a validator on the contract, the contract's admin nonce, and a pending removal that names
        /// someone the seats rule keeps on the list (<see cref="LiveTargetOf"/>). The veto cancels the removal alone.
        /// </summary>
        private static async Task<(Authorized? Ok, string Reason)> AuthorizeCancelV6Async(ValidatorUpdateSignRequest req)
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            var epoch = BaseSignerSetPolicy.EpochAt(tip);
            if (req.VfxBlockHeight != epoch) return (null, "VfxBlockHeight is not the current epoch boundary");
            if (tip - epoch < BaseSignerSetPolicy.SettleBlocks) return (null, "The epoch boundary is not settled yet");
            if (BaseBridgeAttestationService.NotReadyToAttest() is { } notReady) return (null, notReady);
            var view = await SignerViewForSigningAsync(req.AdminNonce);
            if (view == null) return (null, "Could not read the Base contract");
            if (view.MessageVersion != VbtcbTypedData.MessageVersionV6) return (null, "This node vetoes for the V6 contract from the V6 height");
            if (req.AdminNonce != view.AdminNonce.ToString()) return (null, "Admin nonce is not the contract's");
            var myBase = ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress) ?? "";
            if (!view.Validators.Contains(myBase, StringComparer.OrdinalIgnoreCase)) return (null, "Only a validator on the contract signs a cancellation");
            var pending = await PendingForSigningAsync();
            if (pending == null) return (null, "Could not read the Base contract");
            if (LiveTargetOf(pending, tip, view.AdminNonce, view.Validators, await StandingChangeForVetoAsync(view)) == null)
                return (null, "No pending removal names a seat the list keeps");
            return (new Authorized(VetoDigest(pending, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress), "CANCEL", null, epoch, view.AdminNonce.ToString()), "");
        }

        /// <summary>
        /// The V6 proposeRemoval of seats ejected by evidence (from Globals.SlashBurnHeight), signed without the operator: the
        /// request's TargetAddresses are the validators it removes, ascending, and its VfxBlockHeight the block that ejected
        /// the last of them.
        /// </summary>
        public const string Ejected = "EJECTED";

        internal const string EjectedRequestedByMemberReason = "An ejected seat's removal is signed only at the request of a validator on the contract.";

        /// <summary>
        /// A V6 removal this node signs by itself, only at the request of a validator on the contract (signed with its key, as
        /// the member collecting signatures sends it): every validator it names is ejected on this node's chain by a block
        /// <see cref="BaseSignerSetPolicy.EjectionRemovalDepth"/> deep and below a block with a valid V2 certificate
        /// (<see cref="BaseSignerSetPolicy.EjectedForRemovalAt"/>), in ascending order, each on the contract; its height is the
        /// block that ejected the last of them; the admin nonce is the contract's; the contract keeps its minimum, counting a
        /// validator change pending beside it; this node is a validator on the contract; no removal is pending (the contract
        /// takes one at a time, so a second proposal is never signed while one stands); and the list is the very one this node
        /// would propose itself (<see cref="BaseSignerSetPolicy.EjectedRemovalOf"/>), so no part of it can be pushed alone to
        /// hold the rest back for the contract's delay. Any other list is refused whole. Node-local key use: nothing here
        /// changes what a block may hold.
        /// </summary>
        private static async Task<(Authorized? Ok, string Reason)> AuthorizeEjectedRemovalV6Async(ValidatorUpdateSignRequest req)
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            if (BaseBridgeAttestationService.NotReadyToAttest() is { } notReady) return (null, notReady);
            var targets = (req.TargetAddresses ?? Array.Empty<string>()).Select(t => (t ?? "").Trim().ToLowerInvariant()).ToArray();
            if (targets.Length == 0 || targets.Any(t => !BaseSignerSetPolicy.IsAddress(t)) || (req.RemoveAddresses?.Length ?? 0) > 0) return (null, "Invalid target address");
            if (!targets.SequenceEqual(targets.OrderBy(t => t, StringComparer.Ordinal).Distinct()))
                return (null, "A V6 removal names its validators in ascending address order, each once");

            var view = await SignerViewForSigningAsync(req.AdminNonce);
            if (view == null) return (null, "Could not read the Base contract");
            if (view.MessageVersion != VbtcbTypedData.MessageVersionV6) return (null, $"{Ejected} is the V6 contract's message");
            if (req.AdminNonce != view.AdminNonce.ToString()) return (null, "Admin nonce is not the contract's");
            // Before the chain is read: a request from outside the contract costs this node nothing more.
            if (!RequestedByMember(req, view)) return (null, EjectedRequestedByMemberReason);

            var ejected = BaseSignerSetPolicy.EjectedForRemovalAt(tip);
            if (targets.FirstOrDefault(t => !ejected.ContainsKey(t)) is { } notEjected)
                return (null, $"{notEjected} is not ejected on this node's chain by a block {BaseSignerSetPolicy.EjectionRemovalDepth} deep below a certified one");
            var height = targets.Max(t => ejected[t]);
            if (req.VfxBlockHeight != height) return (null, "VfxBlockHeight is not the block that ejected the last of them");
            if (targets.Any(t => !view.Validators.Contains(t, StringComparer.OrdinalIgnoreCase))) return (null, "Every address must be a validator on the contract");
            if (view.Validators.Count - targets.Length < BaseSignerSetPolicy.MinValidators)
                return (null, $"The removal would leave fewer than {BaseSignerSetPolicy.MinValidators} validators on the contract");
            var myBase = ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress) ?? "";
            if (!view.Validators.Contains(myBase, StringComparer.OrdinalIgnoreCase)) return (null, "Only a validator on the contract signs a removal");
            var pending = await PendingForSigningAsync();
            if (pending == null) return (null, "Could not read the Base contract");
            if (RemovalStands(pending, TimeUtil.GetTime())) return (null, "A removal is already pending on the contract");
            var change = await PendingChangeForSigningAsync();
            if (change == null) return (null, "Could not read the Base contract");
            var standing = change.Stands(TimeUtil.GetTime());
            var own = BaseSignerSetPolicy.EjectedRemovalOf(ejected, view.Validators, standing ? change.Add : null, standing ? change.Remove : null);
            if (!targets.SequenceEqual(own, StringComparer.Ordinal))
                return (null, own.Length < targets.Length && targets.Take(own.Length).SequenceEqual(own, StringComparer.Ordinal) && standing
                    ? $"Beside the pending validator change the removal would leave fewer than {BaseSignerSetPolicy.MinValidators} validators on the contract"
                    : $"Not the removal this node proposes for the ejected seats ({own.Length} named)");
            return (new Authorized(VbtcbTypedData.ProposeRemovalDigestV6(targets, height, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress),
                Ejected, null, height, view.AdminNonce.ToString()), "");
        }

        /// <summary>
        /// The V6 proposeRemoval of validators that lost their seat, signed without the operator where the change that takes them off does not
        /// get its two thirds (<see cref="BaseSignerSetPolicy.GoneRemovalOf"/>): TargetAddresses are the validators it removes, ascending, and
        /// VfxBlockHeight the seats' change point.
        /// </summary>
        public const string Gone = "GONE";

        internal const string NotThisRemovalReason = "Not the removal of validators without a seat that this node proposes itself";

        /// <summary>
        /// A V6 removal this node signs by itself, only at the request of a validator on the contract: exactly the validators it would name
        /// itself (<see cref="BaseSignerSetPolicy.GoneRemovalOf"/>) at the seats' change point and the contract's admin nonce, while
        /// neither a removal nor a validator change stands on the contract. It notes that it agreed to this very removal
        /// (<see cref="VerifiedXCore.Bitcoin.Models.BaseRemovalOverride"/>) and does not veto it later, if it is proposed right away. One of them that comes back in the contract's delay is
        /// a new seat, and as with a change it goes off and comes on anew: were the removal cancelled for it, a few that
        /// take turns to come back would keep those gone for good on the list. It vetoes it only where so many are back that the
        /// list would be easier to block without them (<see cref="LiveTargetOf(BaseBridgeService.PendingRemoval, long, System.Numerics.BigInteger, IReadOnlyCollection{string}, PendingChangeV6)"/>). Nothing here changes what a block may hold.
        /// </summary>
        private static async Task<(Authorized? Ok, string Reason)> AuthorizeGoneRemovalV6Async(ValidatorUpdateSignRequest req)
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            var changePoint = VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip);
            if (changePoint < 0 || req.VfxBlockHeight != changePoint) return (null, "VfxBlockHeight is not the seats' current change point");
            if (BaseSignerSetPolicy.BeforeTheFirstChangeV6(changePoint)) return (null, "The list is first changed at the change point after the V6 height");
            if (BaseBridgeAttestationService.NotReadyToAttest() is { } notReady) return (null, notReady);
            var view = await SignerViewForSigningAsync(req.AdminNonce);
            if (view == null) return (null, "Could not read the Base contract");
            if (view.MessageVersion != VbtcbTypedData.MessageVersionV6) return (null, $"{Gone} is the V6 contract's message");
            if (req.AdminNonce != view.AdminNonce.ToString()) return (null, "Admin nonce is not the contract's");
            // Before the chain is read: a request from outside the contract costs this node nothing more.
            if (!RequestedByMember(req, view)) return (null, "The removal is signed only at the request of a validator on the contract");
            var myBase = ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress) ?? "";
            if (!view.Validators.Contains(myBase, StringComparer.OrdinalIgnoreCase)) return (null, "Only a validator on the contract signs a removal");
            var (pending, standing) = (await PendingForSigningAsync(), await PendingChangeForSigningAsync());
            if (pending == null || standing == null) return (null, "Could not read the Base contract");
            if (RemovalStands(pending, TimeUtil.GetTime())) return (null, "A removal is already pending on the contract");
            if (standing.Stands(TimeUtil.GetTime())) return (null, "A validator change is pending on the contract");

            var contacts = BaseSignerSetPolicy.SeatContactsV6(tip);
            var target = BaseSignerSetPolicy.TargetV6(changePoint, tip + 1, contacts);
            if (target == null) return (null, "No seats are kept");
            if (BaseSignerSetPolicy.DrawSeedV6(changePoint, view.AdminNonce) is not { } drawSeed) return (null, "The change point has no seed yet");
            var change = BaseSignerSetPolicy.ChangeTo(changePoint, target, view.Validators, drawSeed, null, contacts);
            var rule = view.SeatSignatures ? BaseSignerSetPolicy.BySignaturesV6.Of(change, target, view.Validators, drawSeed, null, contacts) : null;
            var targets = (req.TargetAddresses ?? Array.Empty<string>()).Select(t => (t ?? "").Trim().ToLowerInvariant()).ToArray();
            if (rule == null || targets.Length == 0 || (req.RemoveAddresses?.Length ?? 0) > 0
                || !targets.SequenceEqual(BaseSignerSetPolicy.GoneRemovalOf(tip, change, rule, view.Validators), StringComparer.Ordinal))
                return (null, NotThisRemovalReason);
            var digest = VbtcbTypedData.ProposeRemovalDigestV6(targets, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.Save(BaseBridgeService.ContractAddress, digest, view.AdminNonce, targets, pending, EjectedProposalUnplacedWait);
            return (new Authorized(digest, Gone, null, changePoint, view.AdminNonce.ToString()), "");
        }

        /// <summary>Whether a pending removal stops another being proposed, as V6's proposeRemoval judges it: one proposed from V5, not lapsed.</summary>
        internal static bool RemovalStands(BaseBridgeService.PendingRemoval pending, long now) =>
            pending.Eta != 0 && pending.Nonce != 0 && now <= pending.Eta + ProposalGraceSeconds;

        /// <summary>The once-an-epoch log of validator removals this node signed.</summary>
        private static string RemovalLogKey => BaseBridgeService.ContractAddress + "#remove";

        /// <summary>Whether a removal this node signed this epoch went through: one it removes is off the contract.</summary>
        private static bool RemovalDone(long epoch, BaseBridgeService.SignerView view) =>
            BaseSignerSignLog.WentThrough(RemovalLogKey, epoch, Array.Empty<string>(), view.Validators);

        /// <summary>Seconds one read of the contract answers every signing request for (one read in flight at a time).</summary>
        internal const int SignerViewSeconds = 10;
        private static readonly object SignerViewLock = new();
        internal static (DateTime At, string Contract, Task<BaseBridgeService.SignerView?> View)? SignerViewCache;

        /// <summary>
        /// The soonest a request naming a higher admin nonce than the read held has the contract read again
        /// (<see cref="SignerViewForSigningAsync"/>).
        /// </summary>
        internal static readonly TimeSpan SignerViewRefreshAfter = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The contract as SignValidatorUpdate judges it. The route is open to anyone, so requests share one read for a few
        /// seconds rather than each making its own Base calls; a nonce read a moment late only makes the signature one the
        /// contract refuses. A request naming a higher admin nonce than the read held (the contract's only grows: the read is
        /// out of date, or the request is wrong) has it read again, at most once every <see cref="SignerViewRefreshAfter"/>:
        /// otherwise a newcomer whose read was out of date gave no signature for its own seat for up to
        /// <see cref="SignerViewSeconds"/>, to the member collecting and to the nodes checking it alike, and a member asking
        /// just then had it left out of the additions.
        /// </summary>
        private static Task<BaseBridgeService.SignerView?> SignerViewForSigningAsync(string? requestNonce = null)
        {
            lock (SignerViewLock)
            {
                var contract = BaseBridgeService.ContractAddress ?? "";
                if (SignerViewCache is { } c && c.Contract == contract && (DateTime.UtcNow - c.At).TotalSeconds < SignerViewSeconds
                    && !(c.View.IsCompletedSuccessfully && c.View.Result is { } held && DateTime.UtcNow - c.At >= SignerViewRefreshAfter
                         && requestNonce is { Length: > 0 and <= 78 } && System.Numerics.BigInteger.TryParse(requestNonce, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var asked)
                         && asked > held.AdminNonce))
                    return c.View;
                var view = BaseBridgeService.ReadSignerViewAsync();
                SignerViewCache = (DateTime.UtcNow, contract, view);
                return view;
            }
        }

        internal static (DateTime At, string Contract, Task<BaseBridgeService.PendingRemoval?> Pending)? PendingCache;

        /// <summary>The contract's pending removal as SignValidatorUpdate judges it, shared like the signer view.</summary>
        private static Task<BaseBridgeService.PendingRemoval?> PendingForSigningAsync()
        {
            lock (SignerViewLock)
            {
                var contract = BaseBridgeService.ContractAddress ?? "";
                if (PendingCache is { } c && c.Contract == contract && (DateTime.UtcNow - c.At).TotalSeconds < SignerViewSeconds)
                    return c.Pending;
                var pending = BaseBridgeService.ReadPendingRemovalAsync();
                PendingCache = (DateTime.UtcNow, contract, pending);
                return pending;
            }
        }

        internal static (DateTime At, string Contract, Task<PendingChangeV6?> Change)? PendingChangeCache;

        /// <summary>
        /// <see cref="StandingChangeAsync"/> for a veto, read only on a V6 contract: when the change cannot be read the
        /// removal is judged without it, as it was before the rule.
        /// </summary>
        private static async Task<PendingChangeV6?> StandingChangeForVetoAsync(BaseBridgeService.SignerView view) =>
            view.MessageVersion == VbtcbTypedData.MessageVersionV6 ? await StandingChangeAsync() : null;

        /// <summary>
        /// The contract's pending V6 change while it can still run (one that adds and removes nobody when none stands), read as
        /// SignValidatorUpdate reads it; null when the providers do not agree on it. A pending removal and the change can both
        /// run, in either order, so the floor counts the two together.
        /// </summary>
        internal static async Task<PendingChangeV6?> StandingChangeAsync()
        {
            var change = await PendingChangeForSigningAsync();
            if (change == null) return null;
            return change.Stands(TimeUtil.GetTime()) ? change : new PendingChangeV6(Array.Empty<string>(), Array.Empty<string>(), 0);
        }

        /// <summary>The contract's pending validator change as SignValidatorUpdate judges it, shared like the signer view.</summary>
        private static Task<PendingChangeV6?> PendingChangeForSigningAsync()
        {
            lock (SignerViewLock)
            {
                var contract = BaseBridgeService.ContractAddress ?? "";
                if (PendingChangeCache is { } c && c.Contract == contract && (DateTime.UtcNow - c.At).TotalSeconds < SignerViewSeconds)
                    return c.Change;
                var change = ReadPendingChangeV6Async();
                PendingChangeCache = (DateTime.UtcNow, contract, change);
                return change;
            }
        }

        /// <summary>
        /// The first member a pending removal names that this node sees live at its tip, by the rule the operator's
        /// signature on a proposal is given by (<see cref="BaseSignerSetPolicy.LiveForRemovalAt"/>): a caster in its
        /// current caster record, or a funded validator seen on VFX. Null when it names none, as when it clears members
        /// that went dark. A validator this node's operator named as not signing on Base, when signing this very proposal,
        /// is not counted (BaseRemovalOverride, which tells that proposal from any other by the digest signed and the admin
        /// nonce the pending removal was proposed under): the node does not veto what its operator approved, for that
        /// validator; nor what it signed by itself for validators that lost their seat (<see cref="Gone"/>), unless the list is easier to block without those of them that are back. <paramref name="adminNonce"/> is the contract's now. Reads nothing from Base.
        /// From V5, also the first caster a caster replacement would seat that is not in the current caster record. Null
        /// for a removal proposed before V5: the contract never executes it.
        /// </summary>
        internal static string? LiveTargetOf(BaseBridgeService.PendingRemoval pending, long tip, System.Numerics.BigInteger adminNonce,
            IReadOnlyCollection<string>? contractValidators, PendingChangeV6? standing) =>
            LiveTargetOf(pending, tip, adminNonce, contractValidators, standing?.Remove, standing?.Add.Count ?? 0, standing?.Add);

        /// <summary>The same beside a standing change that removes <paramref name="changeRemoves"/> and seats <paramref name="changeAdds"/>, those of <paramref name="added"/>.</summary>
        internal static string? LiveTargetOf(BaseBridgeService.PendingRemoval pending, long tip, System.Numerics.BigInteger adminNonce,
            IReadOnlyCollection<string>? contractValidators = null, IReadOnlyCollection<string>? changeRemoves = null, int changeAdds = 0,
            IReadOnlyCollection<string>? added = null)
        {
            if (pending.Eta == 0 || pending.Nonce == 0) return null;
            // V6 (TM-B2): the Base list is the seats and seats in their hold. A removal naming one of them is hostile, unless
            // this node's operator named it as not signing when signing this very proposal. A seat ejected by evidence on this
            // node's chain (at any depth) is not kept, though it stays in P until the change point: its removal is left to run.
            if (VbtcbTypedData.ExpectedVersion(tip + 1) == VbtcbTypedData.MessageVersionV6)
            {
                var kept = BaseSignerSetPolicy.KeptForRemovalV6At(tip);
                var overridden = VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.For(BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId,
                    pending, adminNonce, BaseRemovalProposal.ProposedUnder(pending));
                if (pending.Validators.FirstOrDefault(v => kept.Contains((v ?? "").Trim().ToLowerInvariant()) && !overridden.Contains((v ?? "").Trim().ToLowerInvariant())) is { } keptSeat)
                    return keptSeat;
                // What this node signed by itself it takes back once so many of those it names are back that the list would be easier to block
                // without them: a group could then keep them off it.
                var back = overridden.Count == 0 || contractValidators == null ? new List<string>() : VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.For(BaseBridgeService.ContractAddress,
                    BaseBridgeService.BaseChainId, pending, adminNonce, BaseRemovalProposal.ProposedUnder(pending), byItself: true).Where(kept.Contains).ToList();
                if (back.Count > 0 && BaseSignerSetPolicy.WeakensTheList(tip, contractValidators!, pending.Validators.ToList(), changeRemoves, added, back)) return back[0];
                // From the Base list rule a removal that would leave fewer than the floor on the contract is cancelled too, or a list
                // that fewer can block and that does not hold without the seats missing from it (BaseSignerSetPolicy.WeakensTheList),
                // as the changes this node signs never do (an ejected seat's removal is left to run; so is what the operator named).
                if (contractValidators != null && BaseSignerSetPolicy.FloorV6(VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip)) is int floor)
                {
                    var ejected = BaseSignerSetPolicy.EjectionsAt(tip).Keys.ToHashSet(StringComparer.Ordinal);
                    var targets = pending.Validators.Select(v => (v ?? "").Trim().ToLowerInvariant())
                        .Where(v => contractValidators.Contains(v, StringComparer.OrdinalIgnoreCase)).Distinct().ToList();
                    // A standing validator change may run beside it, before or after.
                    if (targets.FirstOrDefault(v => !ejected.Contains(v) && !overridden.Contains(v)) is { } missed
                        && (BaseSignerSetPolicy.LeastLeftBy(contractValidators, targets, changeRemoves, changeAdds) < floor
                            || BaseSignerSetPolicy.WeakensTheList(tip, contractValidators, targets, changeRemoves, added)))
                        return missed;
                }
                return null;
            }
            var live = BaseSignerSetPolicy.LiveForRemovalAt(tip);
            if (live.LiveCaster(pending.Casters) is { } caster) return caster;
            if (pending.CasterAdds.Count > 0)
            {
                // The committee in force for the next block: a promotion no block has carried yet may never govern.
                var committee = (VerifiedXCore.Services.CasterMembershipStore.GetForHeight(tip + 1)?.Casters ?? new List<VerifiedXCore.Models.CasterInfo>())
                    .Select(c => BaseSignerSetPolicy.BaseAddressOf(c.PublicKey).ToLowerInvariant()).Where(a => a.Length > 0).ToHashSet();
                if (pending.CasterAdds.FirstOrDefault(c => !committee.Contains((c ?? "").ToLowerInvariant())) is { } stranger) return stranger;
            }
            if (live.LiveValidator(pending.Validators) == null) return null;
            var named = VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.For(BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId,
                pending, adminNonce, BaseRemovalProposal.ProposedUnder(pending));
            return live.LiveValidator(pending.Validators.Where(v => !named.Contains((v ?? "").Trim().ToLowerInvariant())));
        }

        /// <summary>
        /// Whether a veto of this pending removal names what it cancels: on a V5 contract, which gives a pending removal
        /// the admin nonce it was proposed under (an earlier contract has no such number, and a removal proposed before
        /// the upgrade has none either and is not vetoed at all). There the veto is cancelPendingKinds for the removal
        /// alone, so that a pending upgrade or upgrade delay stays pending; cancelPending drops all three. An earlier
        /// contract has only cancelPending.
        /// </summary>
        internal static bool VetoNamesItsKinds(BaseBridgeService.PendingRemoval pending) => pending.Nonce > 0;

        /// <summary>What a member signs to veto this pending removal: the same on the member asked and the member asking.</summary>
        internal static byte[] VetoDigest(BaseBridgeService.PendingRemoval pending, System.Numerics.BigInteger adminNonce, long chainId, string contractAddress) =>
            VetoNamesItsKinds(pending)
                ? VbtcbTypedData.CancelPendingKindsDigest(VbtcbTypedData.PendingRemoval, adminNonce, chainId, contractAddress, VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1))
                : VbtcbTypedData.CancelPendingDigest(adminNonce, chainId, contractAddress);

        /// <summary>
        /// This node's signature on the request, or null and why not (see <see cref="AuthorizeAsync"/>). A part refused
        /// because a candidate it leaves out signed its own seat here leaves that signature in <paramref name="leftOutSigned"/>,
        /// for the member that asked; <paramref name="here"/> as in <see cref="AuthorizeAsync"/>.
        /// </summary>
        public static async Task<(string? Signature, string Reason)> SignValidatorUpdateAsync(ValidatorUpdateSignRequest? req, IDictionary<string, string>? leftOutSigned = null, IDictionary<string, string>? here = null)
        {
            // Nothing is signed for it: this node only keeps what a new validator signed for its own seat.
            if (string.Equals(req?.Action?.Trim(), SeatAhead, StringComparison.OrdinalIgnoreCase)) return TakeSeatSignatures(req!) is { } refused ? (null, refused) : ("", "");
            var (auth, reason) = await AuthorizeAsync(req, leftOutSigned, here);
            if (auth == null) return (null, reason);
            var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
            if (account == null) return (null, "Validator account not loaded");
            var priv = KeyParsing.SigningKeyBytesFromStored(account.GetKey);
            if (priv == null) return (null, BaseBridgeAttestationService.ValidatorKeyUnreadable);
            var signature = ValidatorEthKeyService.SignDigestHex(auth.Digest, priv);
            if (auth.LogKey != null)
            {
                try { BaseSignerSignLog.Save(auth.LogKey, auth.Epoch, auth.LogAdded ?? Array.Empty<string>(), auth.LogRemoved ?? Array.Empty<string>()); }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"The signature record could not be saved: {ex.Message}", "BaseValidatorSyncService.SignValidatorUpdateAsync");
                    return (null, "The record of this signature is not known to be on disk. Try again later.");
                }
            }
            LogUtility.Log($"[BaseValidatorSync] Signed {auth.Action} of {(req!.TargetAddresses?.Length ?? 0) + (req.RemoveAddresses?.Length ?? 0)} for epoch {auth.Epoch} at admin nonce {auth.AdminNonce}", "BaseValidatorSyncService");
            return (signature, "");
        }

        // ── The submitting half ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Blocks each contract validator waits after the one before it in the epoch's order (keccak256(boundary block
        /// hash, address)) before it gathers the signatures and sends the change itself: one sender at a time, and the next
        /// steps in when one has no gas or is down. A second send of the same change fails at the gas estimate (the admin
        /// nonce has moved), so it costs nothing.
        /// </summary>
        public const int SubmitTurnBlocks = 50;

        private const string ValidatorSetAbi = @"[
            {""inputs"":[{""internalType"":""address[]"",""name"":""newValidators"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""},{""internalType"":""bytes[]"",""name"":""newValidatorSignatures"",""type"":""bytes[]""}],""name"":""addValidatorBatch"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},
            {""inputs"":[{""internalType"":""address[]"",""name"":""oldValidators"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""removeValidatorBatch"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},
            {""inputs"":[{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""cancelPending"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},
            {""inputs"":[{""internalType"":""uint256"",""name"":""kinds"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""cancelPendingKinds"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""},
            {""inputs"":[{""internalType"":""address[]"",""name"":""add"",""type"":""address[]""},{""internalType"":""address[]"",""name"":""remove"",""type"":""address[]""},{""internalType"":""uint256"",""name"":""vfxBlockHeight"",""type"":""uint256""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""},{""internalType"":""bytes[]"",""name"":""newCasterSignatures"",""type"":""bytes[]""}],""name"":""updateCasters"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""}
        ]";

        /// <summary>Stands in for the Base transaction in tests: function name and arguments in, transaction hash out.</summary>
        internal static Func<string, object[], Task<string?>>? SubmitForTests;

        /// <summary>Stands in for the Base block a test's transaction landed in (<see cref="SubmitForTests"/>); none: not known.</summary>
        internal static Func<string, long?>? SubmittedBlockForTests;

        /// <summary>
        /// Background: the contract's members veto a pending removal that names a live member, and once an epoch bring its
        /// casters and validators in step with VFX.
        /// </summary>
        public static Task ValidatorSyncLoop() =>
            PausableLoop.RunAsync(async () =>
            {
                try { await CancelHostileRemovalAsync(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"[BaseValidatorSync] {ex.Message}", "BaseValidatorSyncService.ValidatorSyncLoop"); }
                try { await SyncOnceAsync(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"[BaseValidatorSync] {ex.Message}", "BaseValidatorSyncService.ValidatorSyncLoop"); }
            }, 60_000, "BaseValidatorSyncService.ValidatorSyncLoop");

        /// <summary>
        /// The most minutes each member waits after the one before it, in an order drawn from the proposal, before it gathers
        /// the veto and sends the cancellation itself: one sender at a time inside the proposal's delay, the next stepping in
        /// when one is down or has no gas. With more members than the delay holds turns of this length, the turns are shorter
        /// (<see cref="CancelTurnCame"/>).
        /// </summary>
        public const int CancelTurnMinutes = 10;

        /// <summary>The clock the cancel turns run on (tests move it).</summary>
        internal static Func<DateTime> Clock = () => DateTime.UtcNow;

        /// <summary>
        /// Whether the member at <paramref name="turn"/> of <paramref name="members"/> may send the veto at
        /// <paramref name="now"/>. The turns run from the proposal's time on the contract, eta less the delay, which every
        /// member reads alike and a restart does not move, and are min(<see cref="CancelTurnMinutes"/>, delay / members) apart,
        /// so the last one still comes before eta. A delay changed after the proposal moves the start, and with it every turn,
        /// alike for every member; the turns still end before eta.
        /// </summary>
        internal static bool CancelTurnCame(System.Numerics.BigInteger eta, System.Numerics.BigInteger delay, int turn, int members, DateTime now)
        {
            if (delay <= 0) delay = BaseRemovalProposal.MinDelaySeconds;
            var spacing = System.Numerics.BigInteger.Min(CancelTurnMinutes * 60, delay / Math.Max(1, members));
            var nowSeconds = (long)Math.Floor((DateTime.SpecifyKind(now, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds);
            return nowSeconds >= eta - delay + Math.Max(0, turn) * spacing;
        }

        /// <summary>
        /// A pending proposeRemoval that names a member this node sees live (a caster still in the committee, a validator
        /// still seen on VFX) is how a group could push the other out while it is running, after 48 hours. Every member that
        /// sees one asks the others for their veto (each signs only when it sees the same itself) and, in its turn, sends
        /// the cancellation once either group's blocking minority signed (<see cref="VetoNamesItsKinds"/>: for the removal
        /// alone on a V5 contract). A proposal that only clears dark members is left.
        /// </summary>
        internal static async Task CancelHostileRemovalAsync()
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || !BaseBridgeService.IsBridgeConfigured) return;
            var tip = Globals.LastBlock?.Height ?? -1;
            var epoch = BaseSignerSetPolicy.EpochAt(tip);
            // V4/V5 before Globals.BaseBridgeV6Height, V6 from it (TM-B2; V6 has no casters, so only validators veto). The V4
            // height gates the V4/V5 veto only: a chain whose contract starts at V6 leaves it unset, and its veto runs from V6.
            var v6 = VbtcbTypedData.ExpectedVersion(tip + 1) == VbtcbTypedData.MessageVersionV6;
            if (epoch < 0 || (!v6 && epoch < Globals.BaseBridgeV4Height) || tip - epoch < BaseSignerSetPolicy.SettleBlocks) return;
            if (BaseBridgeAttestationService.NotReadyToAttest() != null) return;

            var view = await BaseBridgeService.ReadSignerViewAsync();
            if (view == null || view.MessageVersion != VbtcbTypedData.ExpectedVersion(tip + 1)) return;
            var myBase = ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress);
            var members = view.Validators.Concat(view.CasterList).Select(m => m.ToLowerInvariant()).Distinct().ToList();
            if (string.IsNullOrEmpty(myBase) || !members.Contains(myBase.ToLowerInvariant())) return;
            var pending = await BaseBridgeService.ReadPendingRemovalAsync();
            if (pending == null || pending.Eta == 0) return;
            // Only here is Base read for the nonce the pending removal was proposed under (one attempt a pass, and only
            // while a removal this node's operator signed waits on it).
            if (VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.WaitsOnTheProposalsNonce(BaseBridgeService.ContractAddress, pending, view.AdminNonce))
                await BaseRemovalProposal.SearchAsync(pending);
            if (LiveTargetOf(pending, tip, view.AdminNonce, view.Validators, await StandingChangeForVetoAsync(view)) is not { } live) return;

            var seed = pending.Eta.ToString();
            var turn = members.OrderBy(m => BaseSignerSetPolicy.RankOf(seed, m), StringComparer.Ordinal).ToList().IndexOf(myBase.ToLowerInvariant());
            if (!CancelTurnCame(pending.Eta, pending.Delay, turn, members.Count, Clock())) return;

            var ipOf = VBTCValidatorRegistry.GetActiveValidatorsAt(tip)
                .Select(v => (Base: BaseSignerSetPolicy.BaseAddressOf(v.FrostPublicKey).ToLowerInvariant(), v.IPAddress))
                .Where(x => x.Base.Length > 0 && !string.IsNullOrEmpty(x.IPAddress))
                .GroupBy(x => x.Base).ToDictionary(g => g.Key, g => g.First().IPAddress);
            foreach (var s in UserBridgeMintService.ContractSigners(view)) ipOf.TryAdd(s.BaseAddress.ToLowerInvariant(), s.IPAddress);
            if (v6)
                foreach (var (_, c) in BaseSignerSetPolicy.SeatContactsV6(tip))   // the seats, over their sign-of-life window
                    if (BaseSignerSetPolicy.BaseAddressOf(c.PublicKey).ToLowerInvariant() is { Length: > 0 } b && !string.IsNullOrEmpty(c.IPAddress))
                        ipOf.TryAdd(b, c.IPAddress);

            var validatorVeto = view.Validators.Count - view.RequiredMintSignatures + 1;
            var casterVeto = view.CasterList.Count == 0 ? int.MaxValue : view.CasterList.Count - view.RequiredCasterSignatures + 1;
            bool Vetoed(IEnumerable<string> signers)
            {
                var set = signers.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return view.Validators.Count(set.Contains) >= validatorVeto || view.CasterList.Count(set.Contains) >= casterVeto;
            }
            var nonce = view.AdminNonce.ToString();
            var digest = VetoDigest(pending, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            var sigs = await CollectAsync("CANCEL", Array.Empty<string>(), epoch, nonce, members, ipOf, myBase, view, digest, null, Vetoed);
            if (!Vetoed(sigs.Keys))
            {
                LogUtility.Log($"[BaseValidatorSync] A pending removal names {live}, still live; veto so far: {Tally(view, sigs)}.", "BaseValidatorSyncService");
                return;
            }
            LogUtility.Log($"[BaseValidatorSync] Cancelling the pending removal that names {live}, still live.", "BaseValidatorSyncService");
            // On a V5 contract only the removal is cancelled: an upgrade or upgrade delay pending beside it is left pending.
            if (v6)
                // V6 counts signatures in ascending signer order only, and cancels the removal alone.
                await SubmitAsync("cancelPendingKinds", new object[] { new System.Numerics.BigInteger(VbtcbTypedData.PendingRemoval), BaseMintV6.InSignerOrder(sigs).Select(HexBytes).ToList() },
                    BaseBridgeService.CONTRACT_ABI_V6);
            else if (VetoNamesItsKinds(pending))
                await SubmitAsync("cancelPendingKinds", new object[] { new System.Numerics.BigInteger(VbtcbTypedData.PendingRemoval), sigs.Values.Select(HexBytes).ToList() });
            else
                await SubmitAsync("cancelPending", new object[] { sigs.Values.Select(HexBytes).ToList() });
        }

        /// <summary>Where each validator and caster, on the contract or joining it, is asked: by Base address, lowercase.</summary>
        private static Dictionary<string, string> AddressesOf(BaseBridgeService.SignerView view, long epoch, long tip)
        {
            var ipOf = VBTCValidatorRegistry.GetActiveValidatorsAt(tip)
                .Select(v => (Base: BaseSignerSetPolicy.BaseAddressOf(v.FrostPublicKey).ToLowerInvariant(), v.IPAddress))
                .Where(x => x.Base.Length > 0 && !string.IsNullOrEmpty(x.IPAddress))
                .GroupBy(x => x.Base).ToDictionary(g => g.Key, g => g.First().IPAddress);
            foreach (var s in UserBridgeMintService.ContractSigners(view))   // casters too, at the address their record gives
                ipOf.TryAdd(s.BaseAddress.ToLowerInvariant(), s.IPAddress);
            foreach (var c in VerifiedXCore.Services.CasterMembershipStore.GetForHeight(epoch)?.Casters ?? new List<VerifiedXCore.Models.CasterInfo>())
                if (BaseSignerSetPolicy.BaseAddressOf(c.PublicKey) is { Length: > 0 } b && !string.IsNullOrEmpty(c.PeerIP))
                    ipOf.TryAdd(b.ToLowerInvariant(), c.PeerIP);                // casters joining the contract
            return ipOf;
        }

        /// <summary><see cref="AddressesOf"/>, and each seat where its latest registration or heartbeat says, over the window its key was found in.</summary>
        private static Dictionary<string, string> SeatAddressesOf(BaseBridgeService.SignerView view, long changePoint, long tip)
        {
            var ipOf = AddressesOf(view, changePoint, tip);
            foreach (var (_, c) in BaseSignerSetPolicy.SeatContactsV6(tip))
                if (BaseSignerSetPolicy.BaseAddressOf(c.PublicKey).ToLowerInvariant() is { Length: > 0 } b && !string.IsNullOrEmpty(c.IPAddress))
                    ipOf.TryAdd(b, c.IPAddress);
            return ipOf;
        }

        internal const string LeftOutSignsReason =
            "A candidate left out of the epoch's additions signs its own seat on the full list when this node asks it";

        /// <summary>
        /// The longest a signer waits for the candidates it asks: well inside the peer deadline of the member that asked it,
        /// so a candidate that takes the request and never answers does not make this node's signature arrive too late.
        /// </summary>
        internal static TimeSpan LeftOutDeadline = TimeSpan.FromSeconds(4);

        /// <summary>At most this many answers are kept; past it the oldest go.</summary>
        private const int LeftOutAnswersKept = 1_024;

        /// <summary>
        /// At most this many signatures of left-out candidates go back to the member that asked, about 185 bytes each in a reply
        /// the asker reads to NodeHttp.MaxPeerReplyBytes.
        /// </summary>
        internal const int MaxLeftOutSignaturesHandedBack = 64;

        /// <summary>
        /// By candidate and list: the candidate's own signature over the full list, or null when it gave none. For a new seat from the Base
        /// list rule, by validator and proposal: its signature for its seat, and the one that it is there (<see cref="SeatHereDigest"/>).
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, string? Signature, long Epoch, string? Here)> _leftOutAnswers = new(StringComparer.Ordinal);

        /// <summary>
        /// Why this node refuses to sign a part of the epoch's additions, or null. A list is shortened for one reason: a
        /// newcomer that does not sign its own seat. So before signing one, this node asks each candidate left out for its own
        /// signature over the full list itself, all of them at once, every one to the end of the deadline. One that gives it
        /// is not absent, and the part is refused: a member collecting signatures cannot have honest nodes leave out a
        /// candidate that is there, and whichever list lands first, none of them names who gets in. Each answer is kept for
        /// the list it was given for (its digest is in the key): one that signed, for as long as the epoch; one that did not
        /// answer, for a minute. So a collector asking many nodes does not have each candidate asked many times by one node.
        /// Each signature a left-out candidate gave this node goes into <paramref name="leftOutSigned"/> (at most
        /// <see cref="MaxLeftOutSignaturesHandedBack"/>), and SignValidatorUpdate hands them to the member that asked. A candidate
        /// that signs for the nodes checking it but not for the member collecting has then signed for the collector too, which
        /// sends the full list: leaving itself out that way blocks nobody. With <paramref name="signedOver"/> (a contract that
        /// takes seat signatures) each candidate's own signature is over its seat alone, and is asked for as such.
        /// (V6 from the Base list rule: <see cref="AskNewSeatsAsync"/>.)
        /// </summary>
        private static async Task<string?> LeftOutRefusalAsync(string action, IReadOnlyList<string> full, string[] targets, string[]? removes, long epoch,
            BaseBridgeService.SignerView view, byte[] fullDigest, IDictionary<string, string>? leftOutSigned = null, Func<string, byte[]>? signedOver = null)
        {
            var leftOut = full.Where(c => !targets.Contains(c, StringComparer.OrdinalIgnoreCase)).Select(c => c.ToLowerInvariant()).Distinct().ToList();
            if (leftOut.Count == 0) return null;
            var nonce = view.AdminNonce.ToString();
            var list = Convert.ToHexString(fullDigest);
            // Keyed by this node too: one process answering as several nodes (the tests' network) keeps each one's answers apart.
            var me = Globals.ValidatorAddress ?? "";
            string Key(string c) => $"{me}|{action}|{epoch}|{nonce}|{list}|{c}";
            var now = DateTime.UtcNow;
            PruneLeftOutAnswers(epoch, now);
            var signed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var c in leftOut)
                if (_leftOutAnswers.TryGetValue(Key(c), out var known) && known.Signature != null) signed[c] = known.Signature;
            if (signed.Count > 0) return Refused();
            var tip = Globals.LastBlock?.Height ?? -1;
            // A seat joining the V6 list is asked where its latest registration or heartbeat says.
            var ipOf = VbtcbTypedData.ExpectedVersion(tip + 1) == VbtcbTypedData.MessageVersionV6 ? SeatAddressesOf(view, epoch, tip) : AddressesOf(view, epoch, tip);
            var ask = leftOut.Where(c => !signed.ContainsKey(c) && !(_leftOutAnswers.TryGetValue(Key(c), out var known) && now - known.At < TimeSpan.FromMinutes(1)) && ipOf.ContainsKey(c)).ToList();
            var fullList = full.ToArray();
            var body = RequestBody(action, fullList, removes, epoch, nonce);
            // Every candidate asked is waited for, to the deadline: a check cut short because another signed first would
            // be kept as "did not answer", and a member could then leave out only that one.
            var answers = await VerifiedXCore.Utilities.PeerAsk.AskAsync(ask,
                (c, ct) => AskAsync(ipOf[c], action, fullList, epoch, nonce, signedOver?.Invoke(c) ?? fullDigest, c, removes, ct, body: body),
                signature => signature != null, enough: ask.Count, perPeer: LeftOutDeadline, grace: TimeSpan.Zero);
            foreach (var c in ask)
            {
                var signature = answers.TryGetValue(c, out var given) ? given : null;
                _leftOutAnswers[Key(c)] = (DateTime.UtcNow, signature, epoch, null);
                if (signature != null) signed[c] = signature;
            }
            return signed.Count > 0 ? Refused() : null;

            string Refused()
            {
                if (leftOutSigned != null)
                    foreach (var c in leftOut.Where(signed.ContainsKey))
                        if (leftOutSigned.Count < MaxLeftOutSignaturesHandedBack) leftOutSigned[c] = signed[c];
                return $"{LeftOutSignsReason}: {leftOut.First(signed.ContainsKey)}";
            }
        }

        /// <summary>
        /// V6 from the Base list rule: what this node itself learns of <paramref name="seats"/>, new seats of the change that adds
        /// <paramref name="full"/>. All of them are asked at once, each within <paramref name="deadline"/>. In Here are those that signed that
        /// they are there; in Signed those and every other one with a signature for its seat, given now or ahead of time
        /// (<see cref="SignedAhead"/>). An answer holds for the change point and nonce, so a seat that answers and then falls silent is
        /// not a different case for each node that asks; one that did not answer is asked again after <paramref name="silentFor"/>.
        /// </summary>
        private static async Task<(Dictionary<string, string> Signed, Dictionary<string, string> Here)> AskNewSeatsAsync(IReadOnlyCollection<string> seats, IReadOnlyList<string> full, string[] removes,
            long changePoint, BaseBridgeService.SignerView view, Func<string, byte[]> seatDigest, string drawSeed, TimeSpan deadline, TimeSpan silentFor)
        {
            var (signed, here) = (new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal));
            if (seats.Count == 0) return (signed, here);
            var (nonce, me, now) = (view.AdminNonce.ToString(), Globals.ValidatorAddress ?? "", DateTime.UtcNow);
            string Key(string c) => $"{me}|{SeatAhead}|{changePoint}|{nonce}|{c}";
            PruneLeftOutAnswers(changePoint, now);
            var ipOf = SeatAddressesOf(view, changePoint, Globals.LastBlock?.Height ?? -1);
            var ask = seats.Where(c => ipOf.ContainsKey(c) && !(_leftOutAnswers.TryGetValue(Key(c), out var known) && (known.Here != null || now - known.At < silentFor))).ToList();
            var fullList = full.ToArray();
            var body = RequestBody("CHANGE", fullList, removes, changePoint, nonce);
            var shown = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var answers = await VerifiedXCore.Utilities.PeerAsk.AskAsync(ask,
                (c, ct) => AskAsync(ipOf[c], "CHANGE", fullList, changePoint, nonce, seatDigest(c), c, removes, ct, body: body, here: (a, proof) => shown[a] = proof, hereSeed: drawSeed),
                signature => signature != null, enough: ask.Count, perPeer: deadline, grace: TimeSpan.Zero);
            foreach (var c in ask)
            {
                var before = _leftOutAnswers.TryGetValue(Key(c), out var known) ? known : default;
                _leftOutAnswers[Key(c)] = (DateTime.UtcNow, (answers.TryGetValue(c, out var given) ? given : null) ?? before.Signature, changePoint, shown.TryGetValue(c, out var proof) ? proof : before.Here);
            }
            foreach (var c in seats)
            {
                if (!_leftOutAnswers.TryGetValue(Key(c), out var answer) || answer.Signature == null)
                {
                    if (SignedAhead(c, changePoint, view.AdminNonce, seatDigest(c)) is not { } early) continue;
                    signed[c] = early;
                    if (answer.At != default) _leftOutAnswers[Key(c)] = answer with { Signature = early };     // checked once for this change
                    continue;
                }
                signed[c] = answer.Signature;
                if (answer.Here != null) here[c] = answer.Here;
            }
            return (signed, here);
        }

        /// <summary>Drops the answers of other epochs and the "did not answer" ones past their minute; past the limit, the oldest.</summary>
        private static void PruneLeftOutAnswers(long epoch, DateTime now)
        {
            foreach (var entry in _leftOutAnswers.ToArray())
                if (entry.Value.Epoch != epoch || (entry.Value.Signature == null && now - entry.Value.At > TimeSpan.FromMinutes(1)))
                    _leftOutAnswers.TryRemove(entry.Key, out _);
            var over = _leftOutAnswers.Count - LeftOutAnswersKept;
            if (over > 0)
                foreach (var entry in _leftOutAnswers.ToArray().OrderBy(e => e.Value.At).Take(over))
                    _leftOutAnswers.TryRemove(entry.Key, out _);
        }

        internal static int LeftOutAnswersHeld => _leftOutAnswers.Count;

        internal static void ForgetLeftOutAnswers() => _leftOutAnswers.Clear();

        /// <summary>
        /// One step: when it is this node's turn, it sends the epoch's caster change, else its validator removal, or once there
        /// is none its addition. Every
        /// signature is asked of the validator itself through SignValidatorUpdate, where each node checks the change
        /// against its own computation, and kept only when it recovers to that validator.
        /// </summary>
        internal static async Task SyncOnceAsync()
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || !BaseBridgeService.IsBridgeConfigured) return;
            var tip = Globals.LastBlock?.Height ?? -1;
            if (VbtcbTypedData.ExpectedVersion(tip + 1) == VbtcbTypedData.MessageVersionV6)
            {
                // The removal of ejected seats does not wait for the change point, and a failure in it does not hold the change back.
                try { await RemoveEjectedV6Async(tip); }
                catch (Exception ex) { ErrorLogUtility.LogError($"[BaseValidatorSync] Removal of ejected seats: {ex.Message}", "BaseValidatorSyncService.SyncOnceAsync"); }
                await SyncV6Async(tip);
                return;
            }
            var epoch = BaseSignerSetPolicy.EpochAt(tip);
            if (epoch < 0 || epoch < Globals.BaseBridgeV4Height || tip - epoch < BaseSignerSetPolicy.SettleBlocks) return;
            if (BaseBridgeAttestationService.NotReadyToAttest() != null) return;

            var view = await BaseBridgeService.ReadSignerViewAsync();
            if (view == null || view.MessageVersion != VbtcbTypedData.MessageVersion) return;
            var myBase = ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress);
            var members = view.Validators.Concat(view.CasterList).Select(m => m.ToLowerInvariant()).Distinct().ToList();
            if (string.IsNullOrEmpty(myBase) || !members.Contains(myBase.ToLowerInvariant())) return;
            var epochHash = VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(epoch); // the signer order is drawn from the boundary block's seed
            if (string.IsNullOrEmpty(epochHash)) return;

            var turn = members.OrderBy(m => BaseSignerSetPolicy.RankOf(epochHash, m), StringComparer.Ordinal).ToList().IndexOf(myBase.ToLowerInvariant());
            if (tip < epoch + BaseSignerSetPolicy.SettleBlocks + (long)turn * SubmitTurnBlocks) return;

            var ipOf = AddressesOf(view, epoch, tip);
            var nonce = view.AdminNonce.ToString();

            // The casters' change goes first (a contract upgraded from V3 has none, and nothing else changes until it has),
            // once an epoch: after one went through, this node signs no second one, so it does not try to send one.
            var casterPlan = BaseSignerSetPolicy.CastersForEpoch(epoch, view.CasterList);
            var casterChangeDone = BaseSignerSignLog.WentThrough(CasterLogKey, epoch, view.CasterList, view.CasterList);
            // A caster change that cannot be made (a new caster does not answer, too few sign) does not hold the validators'
            // change back: the loop goes on to it.
            if (casterPlan is { Empty: false } && !casterChangeDone
                && await SendCasterChangeAsync(casterPlan, view, epoch, nonce, members, ipOf, myBase))
                return;
            if (view.CasterList.Count == 0) return;

            var plan = BaseSignerSetPolicy.ForEpoch(epoch, view.Validators);
            if (plan == null || (plan.Removes.Count == 0 && plan.Adds.Count == 0)) return;

            if (plan.Removes.Count > 0)
            {
                if (RemovalDone(epoch, view)) return;                            // the rest leave at the next boundary
                var removes = plan.Removes.ToArray();
                var sigs = await CollectAsync("REMOVE", removes, epoch, nonce, members, ipOf, myBase, view,
                    VbtcbTypedData.RemoveValidatorsDigest(removes, epoch, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress));
                if (!UserBridgeMintService.Enough(view, view.RequiredMintSignatures, sigs.Keys))
                {
                    LogUtility.Log($"[BaseValidatorSync] Removal for epoch {epoch}: {Tally(view, sigs)}. If too many went dark, a proposal removes them (SignBaseAdminAction PROPOSE_REMOVAL).", "BaseValidatorSyncService");
                    return;
                }
                await SubmitAsync("removeValidatorBatch", new object[] { removes.ToList(), new System.Numerics.BigInteger(epoch), sigs.Values.Select(HexBytes).ToList() });
                return;
            }

            // Each newcomer signs its own addition over the exact list; one that does not answer waits for the next epoch.
            var full = plan.Adds.ToArray();
            byte[] AddDigest(string[] list) => VbtcbTypedData.AddValidatorsDigest(list, epoch, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            var fullDigest = AddDigest(full);
            var handedBack = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Func<string, CancellationToken, Task<string?>> AskSeat(string[] list, byte[] digest)
            {
                var body = RequestBody("ADD", list, null, epoch, nonce);
                return (m, ct) => AskAsync(ipOf[m], "ADD", list, epoch, nonce, digest, m, cancel: ct, fullDigest: fullDigest, leftOutSigned: (c, sig) => handedBack[c] = sig, body: body);
            }
            var (adds, own, overFull) = await SeatSignaturesAsync(full, AddDigest, AskSeat, ipOf.ContainsKey);
            // A newcomer left out that signed its own seat for those who checked it (a newcomer still on the list, or a
            // member) and had that signature handed back: the full list is sent.
            async Task<bool> TakeTheFullList()
            {
                if (adds.Length == full.Length || await FullListSignedAsync(full, fullDigest, overFull, handedBack, AskSeat, ipOf.ContainsKey) is not { } fullOwn) return false;
                LogUtility.Log($"[BaseValidatorSync] Addition for epoch {epoch}: a newcomer left out signed its own seat for those that checked it; the full list is sent.", "BaseValidatorSyncService");
                (adds, own) = (full, fullOwn);
                return true;
            }
            if (!await TakeTheFullList() && adds.Length == 0) return;
            var memberSigs = await CollectAsync("ADD", adds, epoch, nonce, members, ipOf, myBase, view, AddDigest(adds),
                fullDigest: adds.Length < full.Length ? fullDigest : null, leftOutSigned: handedBack);
            if (!UserBridgeMintService.Enough(view, view.RequiredMintSignatures, memberSigs.Keys) && await TakeTheFullList())
                memberSigs = await CollectAsync("ADD", adds, epoch, nonce, members, ipOf, myBase, view, fullDigest);
            if (!UserBridgeMintService.Enough(view, view.RequiredMintSignatures, memberSigs.Keys))
            {
                LogUtility.Log($"[BaseValidatorSync] Addition for epoch {epoch}: {Tally(view, memberSigs)}.", "BaseValidatorSyncService");
                return;
            }
            await SubmitAsync("addValidatorBatch", new object[]
            {
                adds.ToList(), new System.Numerics.BigInteger(epoch), memberSigs.Values.Select(HexBytes).ToList(), adds.Select(a => HexBytes(own[a])).ToList(),
            });
        }

        internal enum V6Step { Propose, Wait, Execute }

        /// <summary>
        /// What a V6 pending change (its eta; 0: none) calls for at <paramref name="now"/>: wait for its delay, run it, or (none,
        /// or one past the contract's grace period, which can no longer run) propose the next.
        /// </summary>
        internal static V6Step PendingStep(System.Numerics.BigInteger eta, long now) =>
            eta == 0 || now > eta + ProposalGraceSeconds ? V6Step.Propose : eta <= now ? V6Step.Execute : V6Step.Wait;

        /// <summary>V6's PROPOSAL_GRACE_PERIOD: a proposal not run this long after its eta has lapsed.</summary>
        public const long ProposalGraceSeconds = 14L * 24 * 3600;

        /// <summary>Stands in for the contract's pendingChangeEta in tests.</summary>
        internal static Func<Task<System.Numerics.BigInteger?>>? PendingChangeEtaForTests;

        /// <summary>V6's pendingChangeEta as the providers agree on it at their finalized blocks (0: none pending); null while they do not.</summary>
        private static async Task<System.Numerics.BigInteger?> PendingChangeEtaAsync()
        {
            if (PendingChangeEtaForTests != null) return await PendingChangeEtaForTests();
            var agreed = await BaseRpc.AgreedAmongAsync(BaseRpc.DistinctProviders(),
                url => BaseRpc.AuthorizingAtAsync(url, async (web3, at) =>
                    await web3.Eth.GetContract(BaseBridgeService.CONTRACT_ABI_V6, BaseBridgeService.ContractAddress).GetFunction("pendingChangeEta").CallAsync<System.Numerics.BigInteger>(at)),
                v => v.ToString());
            return agreed.Answered ? agreed.Value : (System.Numerics.BigInteger?)null;
        }

        /// <summary>V6's pending validator change: what it seats and removes, and its eta (0: none pending).</summary>
        internal sealed record PendingChangeV6(IReadOnlyList<string> Add, IReadOnlyList<string> Remove, System.Numerics.BigInteger Eta)
        {
            /// <summary>Whether it can still run at <paramref name="now"/>: proposed and not past the contract's grace period.</summary>
            public bool Stands(long now) => Eta != 0 && now <= Eta + ProposalGraceSeconds;
        }

        /// <summary>Stands in for the contract's pending validator change in tests.</summary>
        internal static Func<Task<PendingChangeV6?>>? PendingChangeForTests;

        [Nethereum.ABI.FunctionEncoding.Attributes.FunctionOutput]
        public sealed class PendingValidatorChangeOutput : Nethereum.ABI.FunctionEncoding.Attributes.IFunctionOutputDTO
        {
            [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("address[]", "added", 1)] public List<string> Added { get; set; } = new();
            [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("address[]", "removed", 2)] public List<string> Removed { get; set; } = new();
        }

        /// <summary>V6's pending validator change as the providers agree on it at their finalized blocks; null while they do not.</summary>
        private static async Task<PendingChangeV6?> ReadPendingChangeV6Async()
        {
            if (PendingChangeForTests != null) return await PendingChangeForTests();
            if (!BaseBridgeService.IsBridgeConfigured) return null;
            var agreed = await BaseRpc.AgreedAmongAsync(BaseRpc.DistinctProviders(),
                url => BaseRpc.AuthorizingAtAsync(url, async (web3, at) =>
                {
                    var c = web3.Eth.GetContract(BaseBridgeService.CONTRACT_ABI_V6, BaseBridgeService.ContractAddress);
                    var eta = await c.GetFunction("pendingChangeEta").CallAsync<System.Numerics.BigInteger>(at);
                    if (eta == 0) return new PendingChangeV6(Array.Empty<string>(), Array.Empty<string>(), 0);
                    var lists = await c.GetFunction("getPendingValidatorChange").CallDeserializingToObjectAsync<PendingValidatorChangeOutput>(at);
                    return new PendingChangeV6(lists.Added ?? new List<string>(), lists.Removed ?? new List<string>(), eta);
                }),
                p => p.Eta + "|" + string.Join(",", p.Add.Select(a => (a ?? "").ToLowerInvariant())) + "|" + string.Join(",", p.Remove.Select(a => (a ?? "").ToLowerInvariant())));
            return agreed.Answered ? agreed.Value : null;
        }

        /// <summary>
        /// V6 (TM-B2): when it is this validator's turn at the seats' change point, a change that is due is run
        /// (executeValidatorChange, which anyone may send once the delay is over); with none pending, the change to the seats
        /// is proposed with 2/3 of the validators' signatures and each added validator's own, all in ascending signer order.
        /// The validators alone sign: there are no casters. Where the change does not get its two thirds, a majority takes off those that lost
        /// their seat (<see cref="BaseSignerSetPolicy.GoneRemovalOf"/>); a removal that names only such ones is carried out here too.
        /// </summary>
        private static async Task SyncV6Async(long tip)
        {
            var changePoint = VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip);
            if (changePoint < 0 || tip - changePoint < BaseSignerSetPolicy.SettleBlocks) return;
            if (BaseBridgeAttestationService.NotReadyToAttest() != null) return;
            var view = await BaseBridgeService.ReadSignerViewAsync();
            if (view == null || view.MessageVersion != VbtcbTypedData.MessageVersionV6) return;
            var myBase = (ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress) ?? "").ToLowerInvariant();
            var members = view.Validators.Select(m => m.ToLowerInvariant()).Distinct().ToList();
            if (myBase.Length == 0) return;
            if (!members.Contains(myBase))
            {
                await GiveSeatSignaturesAsync(changePoint, view, members, myBase, tip);
                return;
            }
            var seed = VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(changePoint);
            if (string.IsNullOrEmpty(seed)) return;
            var turn = members.OrderBy(m => BaseSignerSetPolicy.RankOf(seed, m), StringComparer.Ordinal).ToList().IndexOf(myBase);
            if (tip < changePoint + BaseSignerSetPolicy.SettleBlocks + (long)turn * SubmitTurnBlocks) return;

            var eta = await PendingChangeEtaAsync();
            if (eta == null) return;
            var step = PendingStep(eta.Value, TimeUtil.GetTime());
            if (step == V6Step.Execute) await SubmitAsync("executeValidatorChange", Array.Empty<object>(), BaseBridgeService.CONTRACT_ABI_V6);
            if (step != V6Step.Propose || BaseSignerSetPolicy.BeforeTheFirstChangeV6(changePoint)) return;

            var contacts = BaseSignerSetPolicy.SeatContactsV6(tip);
            var target = BaseSignerSetPolicy.TargetV6(changePoint, tip + 1, contacts);
            if (target == null) return;
            if (BaseSignerSetPolicy.DrawSeedV6(changePoint, view.AdminNonce) is not { } drawSeed) return;
            var pendingRemoval = await BaseBridgeService.ReadPendingRemovalAsync();
            if (pendingRemoval == null) return;
            var alsoLeaving = RemovalStands(pendingRemoval, TimeUtil.GetTime()) ? pendingRemoval.Validators : null;
            var change = BaseSignerSetPolicy.ChangeTo(changePoint, target, view.Validators, drawSeed, alsoLeaving, contacts);
            // One already off the contract is left out by executeRemoval. One this node would veto is not carried out; one it agreed to is.
            var agreed = alsoLeaving is { Count: > 0 } ? VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.For(BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId, pendingRemoval,
                view.AdminNonce, BaseRemovalProposal.ProposedUnder(pendingRemoval)) : Array.Empty<string>();
            if (alsoLeaving is { Count: > 0 } && alsoLeaving.Select(v => (v ?? "").Trim().ToLowerInvariant()).All(v => change.Leavers.Contains(v) || !members.Contains(v) || agreed.Contains(v)))
            {
                if (pendingRemoval.VfxBlockHeight is { } proposedAt) EjectedProposalSeen(alsoLeaving, proposedAt, pendingRemoval.ReadAtBaseBlocks?.Highest + 1);
                if (TimeUtil.GetTime() >= pendingRemoval.Eta && LiveTargetOf(pendingRemoval, tip, view.AdminNonce, view.Validators, null) == null)
                {
                    await SubmitAsync("executeRemoval", Array.Empty<object>(), BaseBridgeService.CONTRACT_ABI_V6);
                    return;
                }
            }
            if (change.Empty) return;
            var add = change.Add.ToArray();
            var remove = change.Remove.ToArray();
            var nonce = view.AdminNonce.ToString();
            var ipOf = SeatAddressesOf(view, changePoint, tip);

            if (view.SeatSignatures)
            {
                var rule = BaseSignerSetPolicy.BySignaturesV6.Of(change, target, view.Validators, drawSeed, alsoLeaving, contacts);
                if (await SendV6ChangeWithSeatsAsync(changePoint, view, members, ipOf, myBase, nonce, change, alsoLeaving, drawSeed, rule) || rule == null || alsoLeaving != null) return;
                var gone = BaseSignerSetPolicy.GoneRemovalOf(tip, change, rule, view.Validators);
                if (gone.Length > 0 && EjectedRemovalMayBeProposed(gone, changePoint, tip, pendingRemoval.ReadAtBaseBlocks?.Lowest))
                    await ProposeRemovalV6Async(Gone, gone, changePoint, $"without a seat at change point {changePoint}", view, members, ipOf, myBase);
                return;
            }

            // Each added validator signs the same change itself. One that does not answer is left out and the others are asked
            // again over the shorter list (what they signed was the longer one's digest); it waits for a later change point.
            var full = add;
            byte[] ChangeDigest(string[] list) => VbtcbTypedData.ProposeValidatorChangeDigest(list, remove, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            var fullDigest = ChangeDigest(full);
            var handedBack = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Func<string, CancellationToken, Task<string?>> AskSeat(string[] list, byte[] digest)
            {
                var body = RequestBody("CHANGE", list, remove, changePoint, nonce);
                return (m, ct) => AskAsync(ipOf[m], "CHANGE", list, changePoint, nonce, digest, m, remove, ct, fullDigest, (c, sig) => handedBack[c] = sig, body);
            }
            var (signedAdd, own, overFull) = await SeatSignaturesAsync(full, ChangeDigest, AskSeat, ipOf.ContainsKey);
            add = signedAdd;
            if (add.Length < full.Length)
                LogUtility.Log($"[BaseValidatorSync] V6 change at {changePoint}: {add.Length} of {full.Length} new validators signed their own seat; the others wait.", "BaseValidatorSyncService");

            // The full list, once a validator the shorter one leaves out has signed its own seat for those who checked it (a
            // new validator still on the list, or a member) and that signature was handed back; else the change as it stands,
            // and the full list if the members refused it for that reason; then (when the signers refuse to leave additions
            // out) the removals alone: a removal never waits on an addition.
            var triedTheFullList = false;
            if (add.Length < full.Length && await TheFullList() is { } fullFirst)
            {
                triedTheFullList = true;
                if (await SendChangeAsync(full, fullFirst, false)) return;
            }
            // With every addition left out too: the members ask the newcomers before signing the removals alone, so the signatures
            // they are handed back are gathered here as for a part, and the full list is tried with them.
            if (await SendChangeAsync(add, own, add.Length < full.Length)) return;
            if (!triedTheFullList && add.Length < full.Length && await TheFullList() is { } fullOwn && await SendChangeAsync(full, fullOwn, false)) return;
            if (add.Length > 0 && add.Length < full.Length && remove.Length > 0) await SendChangeAsync(Array.Empty<string>(), own, false);

            async Task<Dictionary<string, string>?> TheFullList()
            {
                if (await FullListSignedAsync(full, fullDigest, overFull, handedBack, AskSeat, ipOf.ContainsKey) is not { } signed) return null;
                LogUtility.Log($"[BaseValidatorSync] V6 change at {changePoint}: a new validator left out signed its own seat for those that checked it; the full list is sent.", "BaseValidatorSyncService");
                return signed;
            }

            async Task<bool> SendChangeAsync(string[] adding, IReadOnlyDictionary<string, string> seats, bool takeHandedBack)
            {
                if (adding.Length + remove.Length == 0) return false;
                if (BaseSignerSetPolicy.LeftAfter(view.Validators, remove, adding.Length, alsoLeaving) < BaseSignerSetPolicy.MinValidators) return false;
                var memberSigs = await CollectAsync("CHANGE", adding, changePoint, nonce, members, ipOf, myBase, view, ChangeDigest(adding), remove,
                    fullDigest: takeHandedBack ? fullDigest : null, leftOutSigned: takeHandedBack ? handedBack : null);
                if (!UserBridgeMintService.Enough(view, view.RequiredMintSignatures, memberSigs.Keys))
                {
                    LogUtility.Log($"[BaseValidatorSync] V6 change at {changePoint} ({adding.Length} added, {remove.Length} removed): {view.Validators.Count(memberSigs.ContainsKey)}/{view.RequiredMintSignatures} validator signatures.", "BaseValidatorSyncService");
                    return false;
                }
                await SubmitAsync("proposeValidatorChange", new object[]
                {
                    adding.ToList(), remove.ToList(), new System.Numerics.BigInteger(changePoint),
                    BaseMintV6.InSignerOrder(memberSigs).Select(HexBytes).ToList(), adding.Select(a => HexBytes(seats[a])).ToList(),
                }, BaseBridgeService.CONTRACT_ABI_V6);
                return true;
            }
        }

        /// <summary>
        /// The V6 change on a contract that takes seat signatures. Each added validator is asked once for its seat; its
        /// signature names no list, so the change carries those that gave one. When the validators refuse it because one left
        /// out signed its seat for them (BaseValidatorSyncService.LeftOutRefusalAsync), they hand that signature back and the
        /// change is sent again with it, at most once per added validator: one that signs for anyone goes in, and only one
        /// that signs for nobody is left out. Then, if the additions still cannot go, the removals alone. From the Base list rule
        /// <paramref name="rule"/> says who goes and who leaves with them, by which of them are there (<see cref="SeatHereDigest"/>) and
        /// which signed ahead of time (<see cref="SeatAhead"/>). What the validators know of that and this node does not, they hand back too.
        /// When enough have signed a change and others hand back more for it, it is worked out again first; if that is not signed, the signed one goes.
        /// False when none was sent.
        /// </summary>
        private static async Task<bool> SendV6ChangeWithSeatsAsync(long changePoint, BaseBridgeService.SignerView view, List<string> members,
            Dictionary<string, string> ipOf, string myBase, string nonce, BaseSignerSetPolicy.ChangeV6 change, IReadOnlyList<string>? alsoLeaving, string drawSeed,
            BaseSignerSetPolicy.BySignaturesV6? rule)
        {
            var full = change.Add.ToArray();
            byte[] SeatDigest(string validator) =>
                VbtcbTypedData.AcceptSeatDigest(validator, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            byte[] ChangeDigest(string[] list, string[] remove) =>
                VbtcbTypedData.ProposeValidatorChangeDigest(list, remove, changePoint, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            var (seats, here) = (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, string>(StringComparer.Ordinal));
            (string[] Add, string[] Remove) Goes()
            {
                var signed = full.Where(seats.ContainsKey).ToArray();
                return rule?.Goes(signed.Where(here.ContainsKey).ToArray(), signed) ?? (signed, change.Remove.ToArray());
            }
            if (rule != null)
                (seats, here) = await AskNewSeatsAsync(full, full, rule.Goes(full).Remove, changePoint, view, SeatDigest, drawSeed, VerifiedXCore.Utilities.NodeHttp.PeerReplyTimeout, TimeSpan.Zero);
            else if (full.Length > 0)
            {
                var whole = change.Remove.ToArray();
                var body = RequestBody("CHANGE", full, whole, changePoint, nonce);
                foreach (var (a, sig) in await AskEachAsync(full.Where(ipOf.ContainsKey), (m, ct) => AskAsync(ipOf[m], "CHANGE", full, changePoint, nonce, SeatDigest(m), m, whole, ct, body: body)))
                    seats[a] = sig;
            }
            var (adding, removing) = Goes();
            var (thisChange, askedAboutThoseThatWait) = ($"{myBase}|{changePoint}|{nonce}", false);
            (string[] Add, string[] Remove, object[] Call)? signedChange = null;       // by enough, while more was handed back for it
            for (var pass = 0; pass <= 2 * full.Length; pass++)            // each one ends it or brings a signature: two for each seat
            {
                var handedBack = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var shown = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (await SendAsync(adding, removing, handedBack, shown)) return true;
                var more = More(handedBack, shown);
                if (more.Count == 0) break;
                foreach (var a in more)
                {
                    if (handedBack.TryGetValue(a, out var signature)) seats.TryAdd(a, signature);
                    if (shown.TryGetValue(a, out var proof)) here[a] = proof;
                }
                (adding, removing) = Goes();
                if (signedChange is { } same && adding.SequenceEqual(same.Add) && removing.SequenceEqual(same.Remove)) break;
                // It was worth asking about those that had to wait: if the change is not sent now, ask again on the next pass.
                if (adding.Length + removing.Length > 0) _thoseThatWaitAsked.TryRemove(thisChange, out _);
                LogUtility.Log($"[BaseValidatorSync] V6 change at {changePoint}: {more.Count} new validator(s) signed for the validators that checked them; the change is worked out again with that.", "BaseValidatorSyncService");
            }
            if (signedChange is { } signedOne)
            {
                await SubmitAsync("proposeValidatorChange", signedOne.Call, BaseBridgeService.CONTRACT_ABI_V6);
                return true;
            }
            if (adding.Length < full.Length)
                LogUtility.Log($"[BaseValidatorSync] V6 change at {changePoint}: {seats.Count} of {full.Length} new validators signed their seat{(rule == null ? "" : $" ({here.Count} are there now)")}, {adding.Length} may go; the others wait.", "BaseValidatorSyncService");
            return rule == null && adding.Length > 0 && adding.Length < full.Length && await SendAsync(Array.Empty<string>(), change.Remove.ToArray(), null, null);

            // The new validators of whom the others handed back a signature this node does not hold.
            List<string> More(IReadOnlyDictionary<string, string> handedBack, IReadOnlyDictionary<string, string> shown) =>
                full.Where(a => (!seats.ContainsKey(a) && handedBack.ContainsKey(a)) || (rule != null && !here.ContainsKey(a) && shown.ContainsKey(a))).ToList();

            async Task<bool> SendAsync(string[] list, string[] remove, System.Collections.Concurrent.ConcurrentDictionary<string, string>? handedBack,
                System.Collections.Concurrent.ConcurrentDictionary<string, string>? shown)
            {
                // A list that would leave the contract below its minimum is not sent; while newcomers are missing from it,
                // the validators are still asked, for the seat signatures they hand back (they check the newcomers left out
                // before they judge the minimum), so the change can be sent with them. So they are when all that signed have to
                // wait: asked about those, they check the others first too. From the Base list rule also when none signed for this
                // node, or some have not shown it that they are there: asked about all of them, the validators hand back what they
                // hold, whether they sign or not. That can last for weeks, so not on every pass.
                var gathering = handedBack != null && list.Length < full.Length;
                var allWait = list.Length + remove.Length == 0;
                if (allWait && gathering && full.Any(a => !seats.ContainsKey(a) || (rule != null && !here.ContainsKey(a)))) list = rule != null && seats.Count == 0 ? full : full.Where(seats.ContainsKey).ToArray();
                if (list.Length + remove.Length == 0) return false;
                if (allWait)
                {
                    if (!askedAboutThoseThatWait && !MayAskAboutThoseThatWait(thisChange)) return false;
                    askedAboutThoseThatWait = true;
                }
                var belowMinimum = BaseSignerSetPolicy.LeftAfter(view.Validators, remove, list.Length, alsoLeaving) < BaseSignerSetPolicy.MinValidators;
                if (belowMinimum && !gathering) return false;
                var held = seats.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);       // those handed back are checked once each
                var memberSigs = await CollectAsync("CHANGE", list, changePoint, nonce, members, ipOf, myBase, view, ChangeDigest(list, remove), remove,
                    leftOutSigned: gathering ? handedBack : null, handedBackOver: a => held.Contains(a) || handedBack?.ContainsKey(a) == true ? null : SeatDigest(a),
                    here: rule == null ? null : list.Select(a => here.TryGetValue(a, out var proof) ? proof : "").ToArray(), handedHere: gathering ? shown : null, hereSeed: drawSeed);
                if (belowMinimum || allWait) return false;
                if (!UserBridgeMintService.Enough(view, view.RequiredMintSignatures, memberSigs.Keys))
                {
                    LogUtility.Log($"[BaseValidatorSync] V6 change at {changePoint} ({list.Length} added, {remove.Length} removed): {view.Validators.Count(memberSigs.ContainsKey)}/{view.RequiredMintSignatures} validator signatures.", "BaseValidatorSyncService");
                    return false;
                }
                var call = new object[]
                {
                    list.ToList(), remove.ToList(), new System.Numerics.BigInteger(changePoint),
                    BaseMintV6.InSignerOrder(memberSigs).Select(HexBytes).ToList(), list.Select(a => HexBytes(seats[a])).ToList(),
                };
                if (handedBack != null && shown != null && More(handedBack, shown).Count > 0)
                {
                    signedChange = (list, remove, call);
                    return false;
                }
                await SubmitAsync("proposeValidatorChange", call, BaseBridgeService.CONTRACT_ABI_V6);
                return true;
            }
        }

        /// <summary>How long a sender waits before it asks the validators again about new ones that all have to wait.</summary>
        private static readonly TimeSpan ThoseThatWaitAskedAgain = TimeSpan.FromMinutes(30);

        /// <summary>By sender, change point and nonce, whoever signed: when the validators were last asked about new ones that all have to wait.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _thoseThatWaitAsked = new(StringComparer.Ordinal);

        /// <summary>Whether the validators were not asked about them for this change in the last <see cref="ThoseThatWaitAskedAgain"/>; they count as asked now.</summary>
        private static bool MayAskAboutThoseThatWait(string change)
        {
            var now = Clock();
            foreach (var past in _thoseThatWaitAsked.Where(a => now - a.Value >= ThoseThatWaitAskedAgain).ToList()) _thoseThatWaitAsked.TryRemove(past);
            return _thoseThatWaitAsked.TryAdd(change, now);
        }

        // ── A new validator's own signatures: ahead of time, and that it is there ───────────────────────────────

        /// <summary>
        /// What a new validator signs with its Base key, beside its seat, when it is asked for a change: that it is there. The draw's
        /// seed (<see cref="BaseSignerSetPolicy.DrawSeedV6"/>) is not known before the change point, so this cannot be given ahead of time,
        /// and whoever holds it can pass it on. It is no message of the contract.
        /// </summary>
        internal static byte[] SeatHereDigest(string validator, long changePoint, string drawSeed) =>
            new Nethereum.Util.Sha3Keccack().CalculateHash(System.Text.Encoding.UTF8.GetBytes(
                $"VBTCB-SEAT-HERE|{BaseBridgeService.BaseChainId}|{BaseBridgeService.ContractAddress.ToLowerInvariant()}|{validator}|{changePoint}|{drawSeed}"));

        /// <summary>By validator: the last one that held of those sent with a change that adds it, so at most one for each that was ever due to come on.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long ChangePoint, string DrawSeed, string Signature)> _hereHeld = new(StringComparer.Ordinal);

        private static bool IsHere(string validator, string? signature, long changePoint, string drawSeed) =>
            signature is { Length: > 0 and <= VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.SignatureBytes }
            && string.Equals(ValidatorEthKeyService.RecoverSigner(SeatHereDigest(validator, changePoint, drawSeed), signature, personalMessage: false), validator, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The request in which a new validator gives the validators on the list its signatures for its own seat, ahead of time:
        /// AcceptSeat names a change point and an admin nonce, and both can be told in advance. So it can come on while it is away, where
        /// the list needs it or some have to wait and it is drawn (<see cref="BaseSignerSetPolicy.BySignaturesV6"/>), and only one that has
        /// not run for days is missing then. The request is signed with its VFX key; SeatSignatures holds its signatures as hex, for <see cref="SeatChangePointsAhead"/>
        /// change points from VfxBlockHeight on and for each of them <see cref="SeatNoncesAhead"/> nonces from AdminNonce on.
        /// </summary>
        public const string SeatAhead = "SEAT";

        /// <summary>
        /// The change points a seat signs for, the current one included: a seat with no sign of life for
        /// Globals.SeatSuspendBlocks is suspended at the next change point, and is then not due to come on.
        /// </summary>
        internal static int SeatChangePointsAhead => (int)(Globals.SeatSuspendBlocks / Math.Max(1, Globals.SeatChangePointBlocks)) + 2;

        /// <summary>The admin nonces a seat signs for: a change and a removal each take two (proposed, and run 48 hours later at the earliest).</summary>
        internal const int SeatNoncesAhead = 10;

        /// <summary>A new validator gives its signatures again after this long, or as soon as the change point or the nonce has moved: for a validator that was not reached.</summary>
        internal static readonly TimeSpan SeatSignaturesGivenAgain = TimeSpan.FromMinutes(30);

        /// <summary>Past this many, signatures are taken only from validators that have their seat (at most ValidatorSeats.MaxSeats), about 3 KB each.</summary>
        internal static int SeatsAheadKept = 2_048;

        private const int SeatSignatureBytes = 65;

        private static int SeatSignaturesBytes => SeatSignatureBytes * SeatChangePointsAhead * SeatNoncesAhead;

        /// <summary>
        /// What one validator gives is written to disk (<see cref="BaseSeatAhead"/>) no more often than this, however often it gives it: what is there
        /// covers change points and nonces ahead.
        /// </summary>
        private static readonly TimeSpan SeatsAheadWrittenAgain = TimeSpan.FromMinutes(10);

        /// <summary>
        /// By this node and the validator's Base address: what it signed ahead of time, from which change point and nonce on, and when that was
        /// last written to disk. Read from there at first use, so a restart loses none.
        /// </summary>
        private static Lazy<System.Collections.Concurrent.ConcurrentDictionary<string, (long ChangePoint, ulong Nonce, byte[] Signatures, DateTime WrittenAt)>> _signedAhead = SeatsAheadOnDisk();

        /// <summary>A read that fails is made again at the next use. Signatures for another number of change points or nonces are passed over.</summary>
        private static Lazy<System.Collections.Concurrent.ConcurrentDictionary<string, (long ChangePoint, ulong Nonce, byte[] Signatures, DateTime WrittenAt)>> SeatsAheadOnDisk() => new(() =>
        {
            var held = new System.Collections.Concurrent.ConcurrentDictionary<string, (long ChangePoint, ulong Nonce, byte[] Signatures, DateTime WrittenAt)>(StringComparer.Ordinal);
            foreach (var row in BaseSeatAhead.All())
                if (row.Signatures?.Length == SeatSignaturesBytes && ulong.TryParse(row.AdminNonce, out var nonce)) held[row.Id] = (row.ChangePoint, nonce, row.Signatures, default);
            return held;
        }, System.Threading.LazyThreadSafetyMode.PublicationOnly);

        /// <summary>By this node: when it last gave its own, and for which change point and nonce.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long ChangePoint, System.Numerics.BigInteger Nonce, DateTime At)> _seatSignaturesGiven = new(StringComparer.Ordinal);

        private static DateTime _keyNotReadLogged;

        /// <summary>Keyed by this node too: one process answering as several nodes (the tests' network) keeps what each one has apart.</summary>
        private static string AheadKey(string baseAddress) => $"{Globals.ValidatorAddress}|{baseAddress.ToLowerInvariant()}";

        internal static int SeatsAheadHeld => _signedAhead.Value.Count;

        /// <summary>Forgets what is kept in memory, as a restart does (tests).</summary>
        internal static void ForgetSeatsAhead() { _signedAhead = SeatsAheadOnDisk(); _seatSignaturesGiven.Clear(); }

        /// <summary>This node has a seat, or may have one soon, and is not on the list: it signs for its seat ahead of time and gives that to every validator on the list.</summary>
        private static async Task GiveSeatSignaturesAsync(long changePoint, BaseBridgeService.SignerView view, List<string> members, string myBase, long tip)
        {
            var (me, now) = (Globals.ValidatorAddress!, Clock());
            if (!view.SeatSignatures || !VerifiedXCore.Services.ValidatorSeats.MaySitBy(me, changePoint + SeatChangePointsAhead * Globals.SeatChangePointBlocks)) return;
            if (_seatSignaturesGiven.TryGetValue(me, out var last) && last.ChangePoint == changePoint && last.Nonce == view.AdminNonce && now - last.At < SeatSignaturesGivenAgain) return;
            var priv = AccountData.GetSingleAccount(me) is { } account ? KeyParsing.SigningKeyBytesFromStored(account.GetKey) : null;
            if (priv == null)
            {
                if (now - _keyNotReadLogged < SeatSignaturesGivenAgain) return;
                _keyNotReadLogged = now;
                LogUtility.Log($"[BaseValidatorSync] The key of {me} cannot be read (is the wallet locked?): this validator does not sign for its place on the Base list until it can.", "BaseValidatorSyncService");
                return;
            }
            _seatSignaturesGiven[me] = (changePoint, view.AdminNonce, now);
            var signatures = new System.Text.StringBuilder();
            for (var c = 0; c < SeatChangePointsAhead; c++)
                for (var n = 0; n < SeatNoncesAhead; n++)
                    signatures.Append(ValidatorEthKeyService.SignDigestHex(VbtcbTypedData.AcceptSeatDigest(myBase, changePoint + c * Globals.SeatChangePointBlocks, view.AdminNonce + n,
                        BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress), priv)[2..]);
            var body = Newtonsoft.Json.JsonConvert.SerializeObject(SignedRequest(SeatAhead, Array.Empty<string>(), null, changePoint, view.AdminNonce.ToString(), signatures.ToString()));
            var ipOf = SeatAddressesOf(view, changePoint, tip);
            await AskEachAsync(members.Where(ipOf.ContainsKey), async (m, ct) =>
            {
                await VerifiedXCore.Utilities.NodeHttp.PostWithoutReadingAsync($"http://{ipOf[m].Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/Validator/SignValidatorUpdate", body, ct);
                return null;
            });
        }

        /// <summary>
        /// Keeps what a new validator signed for its own seat ahead of time (<see cref="SeatAhead"/>), in place of what it gave before,
        /// or says why not. Each signature is checked when it is used (<see cref="SignedAhead"/>): only the validator itself can
        /// give any for its seat, so wrong ones leave out nobody else.
        /// </summary>
        private static string? TakeSeatSignatures(ValidatorUpdateSignRequest req)
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            var changePoint = VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip);
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || VbtcbTypedData.ExpectedVersion(tip + 1) != VbtcbTypedData.MessageVersionV6) return "Not a validator of the V6 contract";
            if (changePoint < 0 || req.VfxBlockHeight != changePoint) return "VfxBlockHeight is not the seats' current change point";
            if (!ulong.TryParse(req.AdminNonce, out var nonce)) return "Invalid admin nonce";
            if ((req.SeatSignatures ?? "").Length != 2 * SeatSignaturesBytes) return "Not one signature for each change point and nonce";
            if (RequesterOf(req) is not { } address) return "Not signed by the validator";
            if (!VerifiedXCore.Services.ValidatorSeats.MaySitBy(address, changePoint + SeatChangePointsAhead * Globals.SeatChangePointBlocks)) return "No seat it has or may have soon";
            byte[] signatures;
            try { signatures = VerifiedXCore.Utilities.BoundedDecode.Hex(req.SeatSignatures!, SeatSignaturesBytes); } catch (FormatException) { return "Invalid signatures"; }
            // One at a time: of two that arrive together the older one does not come after the newer one, in memory or on disk.
            lock (_takingSeats) return KeepSeatSignatures(address, AheadKey(BaseSignerSetPolicy.BaseAddressOf(req.RequesterPublicKey)), changePoint, nonce, signatures);
        }

        private static readonly object _takingSeats = new();

        /// <summary>Keeps them under <paramref name="key"/>, in memory and on disk, or says why not (<see cref="TakeSeatSignatures"/>, which holds the lock).</summary>
        private static string? KeepSeatSignatures(string address, string key, long changePoint, ulong nonce, byte[] signatures)
        {
            var (ahead, now) = (_signedAhead.Value, Clock());
            foreach (var old in ahead.Where(s => s.Value.ChangePoint + SeatChangePointsAhead * Globals.SeatChangePointBlocks <= changePoint).ToList())
                if (ahead.TryRemove(old)) BaseSeatAhead.Delete(old.Key);
            var known = ahead.TryGetValue(key, out var held);
            if (known && (held.ChangePoint, held.Nonce).CompareTo((changePoint, nonce)) > 0) return "Older than what it gave before";
            if (!known && ahead.Count >= SeatsAheadKept && VerifiedXCore.Services.ValidatorSeats.Row(address)?.State != VerifiedXCore.Services.SeatState.Seat) return "No room for one without a seat";
            ahead[key] = (changePoint, nonce, signatures, held.WrittenAt);
            if (known && now - held.WrittenAt < SeatsAheadWrittenAgain) return null;
            BaseSeatAhead.Save(key, changePoint, nonce, signatures);
            ahead[key] = (changePoint, nonce, signatures, now);                      // only once it is there: after a write that failed the next gift is written
            return null;
        }

        /// <summary>The signature for its own seat that a new validator gave this node ahead of time, over <paramref name="digest"/>; null when it gave none that holds.</summary>
        internal static string? SignedAhead(string validator, long changePoint, System.Numerics.BigInteger adminNonce, byte[] digest)
        {
            if (!_signedAhead.Value.TryGetValue(AheadKey(validator), out var held)) return null;
            var (point, nonce) = ((changePoint - held.ChangePoint) / Math.Max(1, Globals.SeatChangePointBlocks), adminNonce - held.Nonce);
            if (changePoint < held.ChangePoint || point >= SeatChangePointsAhead || nonce < 0 || nonce >= SeatNoncesAhead) return null;
            var signature = "0x" + Convert.ToHexString(held.Signatures, (int)(point * SeatNoncesAhead + (int)nonce) * SeatSignatureBytes, SeatSignatureBytes).ToLowerInvariant();
            return string.Equals(ValidatorEthKeyService.RecoverSigner(digest, signature, personalMessage: false), validator, StringComparison.OrdinalIgnoreCase) ? signature : null;
        }

        /// <summary>
        /// V6, from Globals.SlashBurnHeight (B4): seats ejected by evidence leave the Base list without waiting for the change
        /// point. Once every one of them is <see cref="BaseSignerSetPolicy.EjectionRemovalDepth"/> blocks deep below a certified
        /// block (<see cref="BaseSignerSetPolicy.EjectedForRemovalAt"/>), the validator in turn (ranked by the seed of the
        /// block that ejected the last of them, <see cref="SubmitTurnBlocks"/> apart) proposes their removal with a majority
        /// of the validators' signatures, each given by the signer's own judgment (<see cref="AuthorizeEjectedRemovalV6Async"/>),
        /// in ascending signer order; never below the contract's minimum, counting a validator change pending beside it (the
        /// highest addresses wait: <see cref="BaseSignerSetPolicy.EjectedRemovalOf"/>). While a removal stands it proposes
        /// none; once one that names only ejected seats (or validators already off the contract) is due, the validators in
        /// turn (by minutes since it fell due, <see cref="CancelTurnMinutes"/> apart) carry it out. A removal that names anyone
        /// else is left to its proposer and the veto. A removal of the same seats that went away without being carried out (vetoed, or lapsed) is proposed
        /// again only after a wait that doubles each time (<see cref="EjectedRetryFirstWait"/>), and never once a change point
        /// above the ejection has passed: the change removes them then. Nothing is read from Base while no seat on this node's
        /// chain is ready for removal.
        /// </summary>
        internal static async Task RemoveEjectedV6Async(long tip)
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || !BaseBridgeService.IsBridgeConfigured) return;
            if (BaseBridgeAttestationService.NotReadyToAttest() != null) return;
            var ejected = BaseSignerSetPolicy.EjectedForRemovalAt(tip);
            if (ejected.Count == 0) return;
            var view = await BaseBridgeService.ReadSignerViewAsync();
            if (view == null || view.MessageVersion != VbtcbTypedData.MessageVersionV6) return;
            var myBase = (ValidatorEthKeyService.DeriveBaseAddressFromAccount(Globals.ValidatorAddress) ?? "").ToLowerInvariant();
            var members = view.Validators.Select(m => m.ToLowerInvariant()).Distinct().ToList();
            if (myBase.Length == 0 || !members.Contains(myBase)) return;

            var pending = await BaseBridgeService.ReadPendingRemovalAsync();
            if (pending == null) return;
            var now = TimeUtil.GetTime();
            if (RemovalStands(pending, now))
            {
                // Gone only from a finalized block past the newest one it was read pending at.
                if (pending.VfxBlockHeight is { } proposedAt) EjectedProposalSeen(pending.Validators, proposedAt, pending.ReadAtBaseBlocks?.Highest + 1);
                // A validator already off the contract (a validator change removed it) is left out by executeRemoval
                // (vBTCb.sol _stillSeated): it does not stop the rest being carried out, or the removal being cleared.
                var ofEjectedOnly = pending.Validators.Count > 0 && pending.Validators.All(v =>
                    ejected.ContainsKey((v ?? "").Trim().ToLowerInvariant()) || !members.Contains((v ?? "").Trim().ToLowerInvariant()));
                if (!ofEjectedOnly || now < pending.Eta) return;
                var dueSeed = pending.Eta.ToString();
                var executeTurn = members.OrderBy(m => BaseSignerSetPolicy.RankOf(dueSeed, m), StringComparer.Ordinal).ToList().IndexOf(myBase);
                if (now < pending.Eta + (long)executeTurn * CancelTurnMinutes * 60) return;
                LogUtility.Log($"[BaseValidatorSync] Carrying out the removal of {pending.Validators.Count} ejected seat(s), due since {pending.Eta}.", "BaseValidatorSyncService");
                await SubmitAsync("executeRemoval", Array.Empty<object>(), BaseBridgeService.CONTRACT_ABI_V6);
                return;
            }

            var change = await ReadPendingChangeV6Async();
            if (change == null) return;
            var changeStands = change.Stands(now);
            var names = BaseSignerSetPolicy.EjectedRemovalOf(ejected, members, changeStands ? change.Add : null, changeStands ? change.Remove : null);
            if (names.Length == 0) return;
            var height = names.Max(b => ejected[b]);
            var seed = VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(height);
            if (string.IsNullOrEmpty(seed)) return;
            var turn = members.OrderBy(m => BaseSignerSetPolicy.RankOf(seed, m), StringComparer.Ordinal).ToList().IndexOf(myBase);
            if (tip < height + BaseSignerSetPolicy.EjectionRemovalDepth + (long)turn * SubmitTurnBlocks) return;
            if (!EjectedRemovalMayBeProposed(names, height, tip, pending.ReadAtBaseBlocks?.Lowest)) return;

            var ipOf = AddressesOf(view, height, tip);
            foreach (var (_, c) in BaseSignerSetPolicy.SeatContactsV6(tip))
                if (BaseSignerSetPolicy.BaseAddressOf(c.PublicKey).ToLowerInvariant() is { Length: > 0 } b && !string.IsNullOrEmpty(c.IPAddress))
                    ipOf.TryAdd(b, c.IPAddress);
            await ProposeRemovalV6Async(Ejected, names, height, $"ejected by block {height}", view, members, ipOf, myBase);
        }

        /// <summary>
        /// Proposes the V6 removal of <paramref name="names"/> at <paramref name="height"/> once a majority of the validators has signed it, each by
        /// its own judgment of <paramref name="action"/>. For <see cref="Gone"/> all of them are asked to the end, not only until a majority has signed:
        /// who signs it does not veto it. <paramref name="why"/> goes in the log.
        /// </summary>
        private static async Task ProposeRemovalV6Async(string action, string[] names, long height, string why, BaseBridgeService.SignerView view, List<string> members,
            Dictionary<string, string> ipOf, string myBase)
        {
            // vBTCb.sol _validatorMajority(): a strict majority, and never fewer than MIN_REQUIRED_SIGNATURES (2).
            var majority = Math.Max(2, view.Validators.Count / 2 + 1);
            bool Majority(IEnumerable<string> signed)
            {
                var set = signed.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return view.Validators.Count(set.Contains) >= majority;
            }
            var digest = VbtcbTypedData.ProposeRemovalDigestV6(names, height, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            var sigs = await CollectAsync(action, names, height, view.AdminNonce.ToString(), members, ipOf, myBase, view, digest, null, action == Gone ? _ => false : Majority);
            if (!Majority(sigs.Keys))
            {
                LogUtility.Log($"[BaseValidatorSync] Removal of {names.Length} validator(s) {why}: {view.Validators.Count(sigs.ContainsKey)}/{majority} validator signatures.", "BaseValidatorSyncService");
                return;
            }
            LogUtility.Log($"[BaseValidatorSync] Proposing the removal of {names.Length} validator(s) {why}.", "BaseValidatorSyncService");
            var (proposed, landedIn) = await SubmitPlacedAsync("proposeRemoval", new object[]
            {
                names.ToList(), new System.Numerics.BigInteger(height), BaseMintV6.InSignerOrder(sigs).Take(majority).Select(HexBytes).ToList(),
            }, BaseBridgeService.CONTRACT_ABI_V6);
            if (proposed) EjectedProposalSeen(names, height, landedIn);
        }

        // ── Proposing an ejected seats' removal again ─────────────────────────────────────────────────────────────
        // Kept in memory, not on disk: a restart forgets it, so a node proposes a vetoed removal once more after a restart and
        // then waits again. That costs one proposal's gas a restart; a stored record would need a schema of its own and would
        // outlive the reorganisations and contract changes that make it stale. The change point ends it either way. The removal of
        // validators without a seat (Gone) is held back the same way; its height is the change point, so each one starts anew.

        /// <summary>The first wait before a removal of ejected seats that went away uncarried is proposed again; it doubles each time.</summary>
        public static readonly TimeSpan EjectedRetryFirstWait = TimeSpan.FromHours(6);

        /// <summary>
        /// How long after this node last saw a removal of ejected seats (sent it, or read it pending) its absence is not yet
        /// taken as a veto, whatever block it is read at. Time alone does not decide it: the contract is read at the
        /// providers' finalized blocks, which trail the newest one by however long Base takes to finalize (21 to 22 minutes
        /// on Base Sepolia, December 2026), so the absence also has to be read at a finalized block at or past the one the
        /// removal landed in, or past the newest one it was read pending at.
        /// </summary>
        public static readonly TimeSpan EjectedProposalVisibleWait = TimeSpan.FromMinutes(30);

        /// <summary>
        /// How long the absence of a removal this node sent is not taken as a veto when its block is not known (no receipt
        /// came while it waited for one, and it was not read pending since): about four times the finality lag measured on
        /// Base Sepolia. A transaction still unmined this long after it was sent is taken as dropped.
        /// </summary>
        public static readonly TimeSpan EjectedProposalUnplacedWait = TimeSpan.FromMinutes(90);

        private const int EjectedAttemptsKept = 256;

        private sealed class EjectedAttempt
        {
            public DateTime? LastSeen;
            /// <summary>The lowest finalized Base block an absence counts at: where it landed, or one past where it was last read pending; null: not known.</summary>
            public long? GoneFromBlock;
            public int GoneUncarried;
            public DateTime NotBefore;
            public long Height;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, EjectedAttempt> _ejectedAttempts = new(StringComparer.Ordinal);

        internal static void ForgetEjectedAttempts() => _ejectedAttempts.Clear();

        private static string EjectedAttemptKey(IEnumerable<string> names, System.Numerics.BigInteger height) =>
            $"{BaseBridgeService.ContractAddress}|{height}|" + string.Join(",", names.Select(n => (n ?? "").Trim().ToLowerInvariant()).OrderBy(n => n, StringComparer.Ordinal));

        /// <summary>
        /// A removal of these seats at this height was sent by this node or read pending on the contract. Its absence counts
        /// only when read at a finalized Base block at or past <paramref name="goneFromBlock"/>: the block it landed in, or
        /// one past the block it was read pending at; null when that is not known (this node sent it and saw no receipt).
        /// </summary>
        private static void EjectedProposalSeen(IEnumerable<string> names, System.Numerics.BigInteger height, long? goneFromBlock)
        {
            var attempt = _ejectedAttempts.GetOrAdd(EjectedAttemptKey(names, height), _ => new EjectedAttempt { Height = (long)height });
            lock (attempt)
            {
                attempt.LastSeen = Clock();
                // A send whose block is not known may land later than any block seen so far; a sighting never lowers one.
                attempt.GoneFromBlock = goneFromBlock is { } from ? Math.Max(from, attempt.GoneFromBlock ?? from) : null;
            }
            if (_ejectedAttempts.Count > EjectedAttemptsKept)
                foreach (var old in _ejectedAttempts.ToArray().OrderBy(e => e.Value.Height).Take(_ejectedAttempts.Count - EjectedAttemptsKept))
                    _ejectedAttempts.TryRemove(old.Key, out _);
        }

        /// <summary>
        /// Whether this node may propose the removal of <paramref name="names"/> at <paramref name="height"/> now, while no
        /// removal stands (as read at the finalized Base block <paramref name="absentAtBlock"/>, the lowest the agreeing
        /// providers read at): always the first time; after one went away without being carried out, once the wait
        /// (doubling with each) has passed, and never once a change point above the ejection has passed (it removes the
        /// seats). One this node saw is taken as gone only once <see cref="EjectedProposalVisibleWait"/> has passed and it
        /// is absent at a finalized block at or past the one it landed in or was last read pending at; while that block is
        /// not known, once <see cref="EjectedProposalUnplacedWait"/> has passed. A removal still on its way to finality is
        /// never counted as vetoed, however long Base takes to finalize it.
        /// </summary>
        internal static bool EjectedRemovalMayBeProposed(IReadOnlyList<string> names, long height, long tip, long? absentAtBlock)
        {
            if (!_ejectedAttempts.TryGetValue(EjectedAttemptKey(names, height), out var attempt)) return true;
            var now = Clock();
            lock (attempt)
            {
                if (attempt.LastSeen is { } seen)
                {
                    if (now - seen < EjectedProposalVisibleWait) return false;
                    if (attempt.GoneFromBlock is { } goneFrom ? absentAtBlock is not { } at || at < goneFrom : now - seen < EjectedProposalUnplacedWait)
                        return false;
                    attempt.LastSeen = null;
                    attempt.GoneFromBlock = null;
                    attempt.GoneUncarried++;
                    attempt.NotBefore = now + EjectedRetryFirstWait * Math.Pow(2, Math.Min(attempt.GoneUncarried - 1, 10));
                    LogUtility.Log($"[BaseValidatorSync] The removal of {names.Count} validator(s) named at block {height} went away without being carried out ({attempt.GoneUncarried} time(s)); proposing it again from {attempt.NotBefore:u} unless a change point removes them first.", "BaseValidatorSyncService");
                }
                if (attempt.GoneUncarried == 0) return true;
                if (VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(tip) > height) return false;
                return now >= attempt.NotBefore;
            }
        }

        /// <summary>
        /// Gathers and sends the epoch's caster change: each new caster's own signature (one that does not answer is left
        /// out and the others asked again over the shorter list, as for validators), then the members'. False when there is
        /// nothing it can send this time.
        /// </summary>
        private static async Task<bool> SendCasterChangeAsync(BaseSignerSetPolicy.CasterPlan plan, BaseBridgeService.SignerView view, long epoch,
            string nonce, List<string> members, Dictionary<string, string> ipOf, string myBase)
        {
            var full = plan.Add.ToArray();
            var remove = plan.Remove.ToArray();
            byte[] CasterDigest(string[] list) => VbtcbTypedData.UpdateCastersDigest(list, remove, epoch, view.AdminNonce, BaseBridgeService.BaseChainId, BaseBridgeService.ContractAddress);
            var fullDigest = CasterDigest(full);
            var handedBack = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Func<string, CancellationToken, Task<string?>> AskSeat(string[] list, byte[] digest)
            {
                var body = RequestBody("CASTERS", list, remove, epoch, nonce);
                return (m, ct) => AskAsync(ipOf[m], "CASTERS", list, epoch, nonce, digest, m, remove, ct, fullDigest, (c, sig) => handedBack[c] = sig, body);
            }
            var (add, seat, overFull) = await SeatSignaturesAsync(full, CasterDigest, AskSeat, ipOf.ContainsKey);
            // A caster left out that signed its own seat for those who checked it (a new caster still on the list, or a
            // member) and had that signature handed back: the full list is sent.
            async Task<bool> TakeTheFullList()
            {
                if (add.Length == full.Length || view.CasterList.Count - remove.Length + full.Length > BaseSignerSetPolicy.MaxCasters
                    || await FullListSignedAsync(full, fullDigest, overFull, handedBack, AskSeat, ipOf.ContainsKey) is not { } fullSeat) return false;
                LogUtility.Log($"[BaseValidatorSync] Caster change for epoch {epoch}: a new caster left out signed its own seat for those that checked it; the full list is sent.", "BaseValidatorSyncService");
                (add, seat) = (full, fullSeat);
                return true;
            }
            await TakeTheFullList();
            var after = view.CasterList.Count - remove.Length + add.Length;
            if (add.Length + remove.Length == 0 || after < BaseSignerSetPolicy.MinCasters || after > BaseSignerSetPolicy.MaxCasters)
            {
                LogUtility.Log($"[BaseValidatorSync] Caster change for epoch {epoch}: {plan.Add.Count - add.Length} new casters did not sign their own seat; nothing to send yet.", "BaseValidatorSyncService");
                return false;
            }
            var sigs = await CollectAsync("CASTERS", add, epoch, nonce, members, ipOf, myBase, view, CasterDigest(add), remove,
                signed => UserBridgeMintService.EnoughForCasterChange(view, signed), add.Length > 0 && add.Length < full.Length ? fullDigest : null, handedBack);
            // Refused because a caster it leaves out signed its own seat for the members that checked it: the full list.
            if (!UserBridgeMintService.EnoughForCasterChange(view, sigs.Keys) && add.Length > 0 && await TakeTheFullList())
                sigs = await CollectAsync("CASTERS", add, epoch, nonce, members, ipOf, myBase, view, fullDigest, remove,
                    signed => UserBridgeMintService.EnoughForCasterChange(view, signed));
            if (!UserBridgeMintService.EnoughForCasterChange(view, sigs.Keys))
            {
                LogUtility.Log($"[BaseValidatorSync] Caster change for epoch {epoch}: {Tally(view, sigs)}.", "BaseValidatorSyncService");
                return false;
            }
            await SubmitAsync("updateCasters", new object[]
            {
                add.ToList(), remove.ToList(), new System.Numerics.BigInteger(epoch), sigs.Values.Select(HexBytes).ToList(), add.Select(a => HexBytes(seat[a])).ToList(),
            });
            return true;
        }

        /// <summary>
        /// Distinct members' signatures over the digest by their Base address, this node's own first, until they meet both of
        /// the contract's thresholds (2/3 of its validators and a majority of its casters).
        /// </summary>
        private static async Task<Dictionary<string, string>> CollectAsync(string action, string[] targets, long epoch, string nonce, List<string> members,
            Dictionary<string, string> ipOf, string myBase, BaseBridgeService.SignerView view, byte[] digest, string[]? removes = null,
            Func<IEnumerable<string>, bool>? done = null, byte[]? fullDigest = null, System.Collections.Concurrent.ConcurrentDictionary<string, string>? leftOutSigned = null,
            Func<string, byte[]?>? handedBackOver = null, string[]? here = null, System.Collections.Concurrent.ConcurrentDictionary<string, string>? handedHere = null, string? hereSeed = null)
        {
            var sigs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var (mine, _) = await SignValidatorUpdateAsync(SignedRequest(action, targets, removes, epoch, nonce, here: here), leftOutSigned, handedHere);
            if (mine != null) sigs[myBase] = mine;
            bool Done(IEnumerable<string> signed) => done?.Invoke(signed) ?? UserBridgeMintService.Enough(view, view.RequiredMintSignatures, signed);
            if (Done(sigs.Keys)) return sigs;

            // The members are asked together and the wait ends once the signatures that have come meet the thresholds. Asked
            // one after another, each member that did not answer added its whole deadline to the collection.
            var asked = members.Where(m => !sigs.ContainsKey(m) && ipOf.ContainsKey(m)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var body = RequestBody(action, targets, removes, epoch, nonce, here);
            var signedSoFar = new HashSet<string>(sigs.Keys, StringComparer.OrdinalIgnoreCase);
            var answers = await VerifiedXCore.Utilities.PeerAsk.AskAsync(asked,
                async (m, ct) => (Member: m, Signature: await AskAsync(ipOf[m], action, targets, epoch, nonce, digest, m, removes, ct, fullDigest,
                    leftOutSigned == null ? null : (candidate, signature) => leftOutSigned[candidate] = signature, body, handedBackOver,
                    handedHere == null ? null : (candidate, proof) => handedHere[candidate] = proof, hereSeed)),
                answer =>
                {
                    if (answer.Signature == null) return false;
                    lock (signedSoFar) { signedSoFar.Add(answer.Member); return Done(signedSoFar.ToList()); }
                },
                enough: 1, perPeer: VerifiedXCore.Utilities.NodeHttp.PeerReplyTimeout, grace: TimeSpan.Zero);
            // Taken in the contract's order, and no more than the thresholds need: the contract checks every one sent.
            foreach (var m in asked)
            {
                if (Done(sigs.Keys)) break;
                if (answers.TryGetValue(m, out var answer) && answer.Signature != null) sigs[m] = answer.Signature;
            }
            return sigs;
        }

        /// <summary>Asks each of them for its own signature at once, each within the peer deadline, and returns the ones given.</summary>
        private static async Task<List<(string Member, string Signature)>> AskEachAsync(IEnumerable<string> members, Func<string, CancellationToken, Task<string?>> ask)
        {
            var asked = members.ToList();
            var answers = await VerifiedXCore.Utilities.PeerAsk.AskAsync(asked, ask, signature => signature != null,
                enough: asked.Count, perPeer: VerifiedXCore.Utilities.NodeHttp.PeerReplyTimeout, grace: TimeSpan.Zero);
            return asked.Where(m => answers.TryGetValue(m, out var signature) && signature != null).Select(m => (m, answers[m]!)).ToList();
        }

        /// <summary>
        /// The additions' own signatures over the list that is sent. Each round asks every addition on the list as it stands;
        /// one that does not sign is left out and the rest are asked again over the shorter list (what they signed was the
        /// longer one's digest). The rounds go on while the list still loses someone, so additions that stop answering one
        /// after another each cost a round and leave the others to go in: at most one round per addition, and the list the
        /// last round asked for is signed by everyone on it (or empty). The first round's signatures, over the full list,
        /// are returned too (<see cref="FullListSignedAsync"/>). <paramref name="askFor"/> gives, for a list and its digest, how
        /// each addition is asked (the request built once for all of them).
        /// </summary>
        internal static async Task<(string[] List, Dictionary<string, string> Own, Dictionary<string, string> OverFull)> SeatSignaturesAsync(
            string[] full, Func<string[], byte[]> digestOf, Func<string[], byte[], Func<string, CancellationToken, Task<string?>>> askFor, Func<string, bool> reachable)
        {
            var list = full;
            var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string>? overFull = null;
            while (list.Length > 0)
            {
                var asked = list;
                var digest = digestOf(asked);
                own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (a, sig) in await AskEachAsync(asked.Where(reachable), askFor(asked, digest)))
                    own[a] = sig;
                overFull ??= new Dictionary<string, string>(own, StringComparer.OrdinalIgnoreCase);
                if (asked.All(own.ContainsKey)) break;
                list = asked.Where(own.ContainsKey).ToArray();
            }
            return (list, own, overFull ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The full list's own signatures, once members refused a shorter list because a candidate it leaves out signed its own
        /// seat for them and handed that signature back (<paramref name="handedBack"/>): the first round's, the ones handed back,
        /// and the rest asked again over the full list. Null while any is missing, or when nothing was handed back.
        /// </summary>
        internal static async Task<Dictionary<string, string>?> FullListSignedAsync(string[] full, byte[] fullDigest, IReadOnlyDictionary<string, string> overFull,
            IReadOnlyDictionary<string, string> handedBack, Func<string[], byte[], Func<string, CancellationToken, Task<string?>>> askFor, Func<string, bool> reachable)
        {
            if (handedBack.Count == 0) return null;
            var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in full)
                if (overFull.TryGetValue(a, out var signature) || handedBack.TryGetValue(a, out signature)) own[a] = signature;
            var missing = full.Where(a => !own.ContainsKey(a)).ToArray();
            if (missing.Length > 0)
                foreach (var (a, sig) in await AskEachAsync(missing.Where(reachable), askFor(full, fullDigest)))
                    own[a] = sig;
            return full.All(own.ContainsKey) ? own : null;
        }

        private static string Tally(BaseBridgeService.SignerView view, Dictionary<string, string> sigs) =>
            $"{view.Validators.Count(sigs.ContainsKey)}/{view.RequiredMintSignatures} validator and {view.CasterList.Count(sigs.ContainsKey)}/{view.RequiredCasterSignatures} caster signatures";

        /// <summary>
        /// One validator's signature over the digest, or null when it refuses, cannot be reached, or signs with another key.
        /// With <paramref name="fullDigest"/>, an answer that hands back left-out candidates' own signatures gives each one that
        /// is that candidate's over the full list to <paramref name="leftOutSigned"/>; with <paramref name="handedBackOver"/>,
        /// each one that is over that candidate's own message (its seat; null: not wanted). Each signature of a new seat that it is there, in the draw
        /// of <paramref name="hereSeed"/> (<see cref="SeatHereDigest"/>), goes to <paramref name="here"/>.
        /// </summary>
        private static async Task<string?> AskAsync(string ip, string action, string[] targets, long epoch, string nonce, byte[] digest, string expectedSigner, string[]? removes = null, CancellationToken cancel = default,
            byte[]? fullDigest = null, Action<string, string>? leftOutSigned = null, string? body = null, Func<string, byte[]?>? handedBackOver = null,
            Action<string, string>? here = null, string? hereSeed = null)
        {
            try
            {
                body ??= RequestBody(action, targets, removes, epoch, nonce);
                var text = await VerifiedXCore.Utilities.NodeHttp.PostForShortReplyAsync($"http://{ip.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/Validator/SignValidatorUpdate", body, cancel);
                if (text == null) return null;
                if (text.TrimStart().StartsWith("\"")) text = Newtonsoft.Json.JsonConvert.DeserializeObject<string>(text) ?? "";
                var reply = Newtonsoft.Json.Linq.JObject.Parse(text);
                if (here != null && hereSeed != null && reply["Here"] is Newtonsoft.Json.Linq.JObject shown)
                    foreach (var given in shown.Properties().Take(MaxLeftOutSignaturesHandedBack))
                        if (VerifiedXCore.Utilities.BoundedJson.TextOf(given.Value, VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.SignatureBytes) is { } proof
                            && IsHere(given.Name.Trim().ToLowerInvariant(), proof, epoch, hereSeed))
                            here(given.Name.Trim().ToLowerInvariant(), proof);
                if ((handedBackOver != null || fullDigest != null) && leftOutSigned != null && reply["LeftOutSignatures"] is Newtonsoft.Json.Linq.JObject handedBack)
                    foreach (var given in handedBack.Properties().Take(MaxLeftOutSignaturesHandedBack))
                        if (BaseSignerSetPolicy.IsAddress(given.Name)
                            && VerifiedXCore.Utilities.BoundedJson.TextOf(given.Value, VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.SignatureBytes) is { } theirs
                            && (handedBackOver != null ? handedBackOver(given.Name.Trim().ToLowerInvariant()) : fullDigest) is { } over
                            && string.Equals(ValidatorEthKeyService.RecoverSigner(over, theirs, personalMessage: false),
                                given.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                            leftOutSigned(given.Name.Trim().ToLowerInvariant(), theirs);
                var sig = VerifiedXCore.Utilities.BoundedJson.TextOf(reply["Signature"], VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.SignatureBytes);
                return sig != null && string.Equals(ValidatorEthKeyService.RecoverSigner(digest, sig, personalMessage: false), expectedSigner, StringComparison.OrdinalIgnoreCase) ? sig : null;
            }
            catch { return null; }
        }

        /// <summary>A request as this node sends it (<see cref="SignedRequest"/>), built once for every node a batch asks.</summary>
        private static string RequestBody(string action, string[] targets, string[]? removes, long epoch, string nonce, string[]? here = null) =>
            Newtonsoft.Json.JsonConvert.SerializeObject(SignedRequest(action, targets, removes, epoch, nonce, here: here));

        /// <summary>Sends the change from this validator's Base address (it pays the gas); a send the contract would refuse stops at the estimate.</summary>
        /// <summary>Sends one contract call from this validator's Base address. False when nothing was sent, or it reverted.</summary>
        private static async Task<bool> SubmitAsync(string function, object[] args, string? abi = null) =>
            (await SubmitPlacedAsync(function, args, abi)).Sent;

        /// <summary>
        /// <see cref="SubmitAsync"/>, and the Base block the transaction landed in: null when its receipt did not come
        /// within <see cref="ReceiptWait"/>.
        /// </summary>
        private static async Task<(bool Sent, long? Block)> SubmitPlacedAsync(string function, object[] args, string? abi = null)
        {
            string? txHash;
            if (SubmitForTests != null)
            {
                txHash = await SubmitForTests(function, args);
                if (!string.IsNullOrEmpty(txHash) && SubmittedBlockForTests?.Invoke(function) is { } landedIn) return (true, landedIn);
            }
            else
            {
                var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                if (account == null) return (false, null);
                var priv = KeyParsing.SigningKeyBytesFromStored(account.GetKey);
                if (priv == null) return (false, null);
                var ethAccount = new Nethereum.Web3.Accounts.Account(new Nethereum.Signer.EthECKey(priv, true), BaseBridgeService.BaseChainId);
                var (ethOk, eth, _) = await BaseBridgeService.GetEthBalanceAsync(ethAccount.Address);
                if (!ethOk || eth <= 0)
                {
                    LogUtility.Log($"[BaseValidatorSync] {function}: this validator's Base address {ethAccount.Address} has no ETH for gas; the next validator in turn sends it.", "BaseValidatorSyncService");
                    return (false, null);
                }
                var web3 = await BaseRpc.SenderAsync(ethAccount);
                var fn = web3.Eth.GetContract(abi ?? ValidatorSetAbi, BaseBridgeService.ContractAddress).GetFunction(function);
                var gas = await fn.EstimateGasAsync(ethAccount.Address, null, null, args);
                txHash = await fn.SendTransactionAsync(ethAccount.Address, new Nethereum.Hex.HexTypes.HexBigInteger(gas.Value * 12 / 10), null, null, args);
                // Wait for it, so the next step reads the contract after it rather than sending it again.
                var receipt = await PollAsync(() => web3.Eth.Transactions.GetTransactionReceipt.SendRequestAsync(txHash), ReceiptPollEvery, ReceiptWait);
                if (receipt != null)
                {
                    LogUtility.Log($"[BaseValidatorSync] {function} {txHash} {(receipt.Status?.Value == 1 ? "confirmed" : "reverted")} in Base block {receipt.BlockNumber?.Value}", "BaseValidatorSyncService");
                    return (receipt.Status?.Value == 1, receipt.BlockNumber?.Value is { } block ? (long)block : null);
                }
            }
            LogUtility.Log($"[BaseValidatorSync] Sent {function}: {txHash}", "BaseValidatorSyncService");
            return (!string.IsNullOrEmpty(txHash), null);
        }

        internal static readonly TimeSpan ReceiptPollEvery = TimeSpan.FromSeconds(3);

        /// <summary>
        /// How long a change this validator sent is waited for. It was 60 polls, however long each took: with a provider
        /// that answered each one slowly the sync loop, and the veto that runs in it, stood still for many times this.
        /// </summary>
        internal static readonly TimeSpan ReceiptWait = TimeSpan.FromMinutes(3);

        /// <summary>
        /// Asks <paramref name="read"/> every <paramref name="every"/> until it gives an answer or <paramref name="limit"/>
        /// has passed, whichever comes first. A read still open at the limit is left; null when no answer came in time.
        /// </summary>
        internal static async Task<T?> PollAsync<T>(Func<Task<T?>> read, TimeSpan every, TimeSpan limit) where T : class
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var left = limit - waited.Elapsed;
                if (left <= every) return null;
                await Task.Delay(every);
                var reading = read();
                if (await Task.WhenAny(reading, Task.Delay(limit - waited.Elapsed > TimeSpan.Zero ? limit - waited.Elapsed : TimeSpan.Zero)) != reading)
                {
                    _ = reading.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return null;
                }
                if (await reading is { } answer) return answer;
            }
        }

        private static byte[] HexBytes(string hex) => Convert.FromHexString(hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex);

        /// <summary>Every target is in the plan's list, without repeats, in the plan's order.</summary>
        private static bool InPlanOrder(string[] targets, IReadOnlyList<string> plan)
        {
            var at = 0;
            foreach (var t in targets)
            {
                while (at < plan.Count && !string.Equals(plan[at], t, StringComparison.OrdinalIgnoreCase)) at++;
                if (at == plan.Count) return false;
                at++;
            }
            return true;
        }
    }
}
