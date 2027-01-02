using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// S3C §12: best-effort, IN-MEMORY orchestrator for one-click S3C → public companion → Base.
    /// Persists nothing; on restart the orchestration is lost but all on-chain/companion state
    /// survives and the user finishes via the manual path. No consensus surface — pure
    /// orchestration over the §5/§6 manual primitives. Must run on the node that owns the companion.
    /// </summary>
    public static class S3CAutoBridgeService
    {
        private static readonly ConcurrentDictionary<string, S3CAutoBridgeState> _orchestrations = new();

        private const int FeeRate = 10;                          // sat/vB default for the S3C withdrawal
        private const int CeremonyPollSeconds = 5;
        private const int CeremonyMaxSeconds = 600;              // ~10 min without progress in the DKG
        private const int ContractFreePollSeconds = 15;
        private const int ContractFreeMaxSeconds = 1800;         // ~30 min wait for the §0 slot
        private const int BtcArrivalPollSeconds = 45;            // dedicated poll (§12.4)
        private const int BtcArrivalMaxSeconds = 3600;           // BTC confirmation ceiling
        private const int GasPollSeconds = 30;
        private const int GasMaxSeconds = 3600;                  // <= 1h gas window (§12.4)
        private const int CompanionConfirmMaxSeconds = 1800;     // NEW-26 follow-up: wait for the companion to be on chain

        /// <summary>
        /// How long after its timestamp a transaction can still be mined, by this node's clock: a block carries it while the
        /// block's timestamp is at most the age limit plus the margin in a block past it
        /// (LedgerIntegrityRules.TimestampOutsideItsBlock); the future-block allowance and the clock skew on top cover a
        /// producer whose clock runs behind this node's and the block's way here.
        /// </summary>
        internal const long MinedWithinSeconds = Globals.MaxTxAgeSeconds + VerifiedXCore.Services.LedgerIntegrityRules.BlockTimeMarginSeconds
            + VerifiedXCore.Services.BlockValidatorService.FutureBlockAllowanceSeconds + Globals.MaxFutureSkewSeconds;

        /// <summary>The clock the withdrawal request's deadline is read against (tests move it).</summary>
        internal static Func<long> RequestClock = () => TimeUtil.GetTime();
        /// <summary>How often the run asks whether its withdrawal request is mined (tests shorten it).</summary>
        internal static TimeSpan RequestPoll = TimeSpan.FromSeconds(CeremonyPollSeconds);
        /// <summary>The clock a companion's ceremony is timed against, and how often it is asked after (tests move and shorten them).</summary>
        internal static Func<long> CeremonyClock = () => TimeUtil.GetTime();
        internal static TimeSpan CeremonyPoll = TimeSpan.FromSeconds(CeremonyPollSeconds);
        /// <summary>How often the run looks for the withdrawal's coin at the companion (tests shorten it).</summary>
        internal static int BtcArrivalPoll = BtcArrivalPollSeconds;

        public static S3CAutoBridgeState? GetStatus(string orchestrationId)
        {
            if (!_orchestrations.TryGetValue(orchestrationId, out var s)) return null;
            HearAgain(s);
            SettleLock(s);
            return s;
        }

        /// <summary>The run's transaction may have been sent again since none of the peers took it: what they answered last is what the run shows.</summary>
        private static void HearAgain(S3CAutoBridgeState s)
        {
            if (s.NotRelayed is not { } note) return;
            var latest = TransactionData.TakenSince(note.Hash) ? null : TransactionData.NotRelayedNoteFor(note.Hash) ?? note;
            Interlocked.CompareExchange(ref s.NotRelayed, latest, note); // the run itself may have gone on to its next transaction
        }

        /// <summary>
        /// A run whose lock no peer had taken is completed once a peer took it or the chain holds the lock, and failed once the lock can no longer
        /// come: it left this node's mempool unmined. Looked at when the run's status is asked.
        /// </summary>
        private static void SettleLock(S3CAutoBridgeState s)
        {
            if (s.Status != S3CAutoBridgeStatus.LockWaiting) return;
            if (s.NotRelayed == null || VBTCBridgeLockState.GetByLockId(s.LockId!) is { } onChain && VBTCService.IsOwnersLock(onChain, s.RequesterAddress))
            {
                s.NotRelayed = null;
                Set(s, S3CAutoBridgeStatus.Completed);
            }
            // (The lock's record names its transaction: a retry of the lock makes a new one.)
            else if (!TransactionData.WasSubmitted(BridgeLockRecord.GetByLockId(s.LockId!)?.VfxLockTxHash ?? s.LockTxHash))
                Set(s, S3CAutoBridgeStatus.Failed, $"The bridge lock {s.LockTxHash} was never mined and has left this node's mempool. Funds safe as vBTC in the companion: bridge manually, or retry lock {s.LockId}.");
        }

        /// <summary>
        /// Kick off an orchestration. Returns immediately with the initial state (incl. the derived
        /// Base gas address + ETH balance so the user can fund gas during the BTC-withdrawal window).
        /// </summary>
        public static S3CAutoBridgeState StartAutoBridge(string s3cContractUID, string requesterAddress,
            decimal amount, string evmDestination, decimal? priorityFee = null)
        {
            var now = TimeUtil.GetTime();
            var state = new S3CAutoBridgeState
            {
                OrchestrationId = Guid.NewGuid().ToString(),
                S3CContractUID = s3cContractUID,
                RequesterAddress = requesterAddress,
                RequestedAmount = amount,
                PriorityFee = priorityFee,
                EvmDestination = evmDestination,
                Status = S3CAutoBridgeStatus.ResolvingCompanion,
                StartedTimestamp = now,
                UpdatedTimestamp = now
            };

            // Surface the gas address + balance up front so the user funds gas during the slow window.
            state.BaseGasAddress = ValidatorEthKeyService.DeriveBaseAddressFromAccount(requesterAddress);
            if (!string.IsNullOrEmpty(state.BaseGasAddress))
            {
                try
                {
                    var eth = BaseBridgeService.GetEthBalanceAsync(state.BaseGasAddress).GetAwaiter().GetResult();
                    if (eth.Success) state.BaseGasEthBalance = eth.BalanceEth;
                }
                catch { }
            }

            _orchestrations[state.OrchestrationId] = state;
            _ = Task.Run(() => RunOrchestration(state));
            return state;
        }

        private static void Set(S3CAutoBridgeState s, S3CAutoBridgeStatus status, string? error = null)
        {
            s.Status = status;
            if (error != null) s.Error = error;
            s.UpdatedTimestamp = TimeUtil.GetTime();
            LogUtility.Log($"[S3C AutoBridge] {s.OrchestrationId}: {status}{(error != null ? $" — {error}" : "")}",
                "S3CAutoBridgeService.RunOrchestration");
        }

        /// <summary>The run's last step: its lock is made. Not completed while no peer has taken it: this node is the only one known to have it.</summary>
        internal static void LockMade(S3CAutoBridgeState s, string? lockId, string? txHash)
        {
            s.LockId = lockId;
            s.LockTxHash = txHash;
            s.NotRelayed = txHash == null ? null : TransactionData.NotRelayedNoteFor(txHash);
            Set(s, s.NotRelayed == null ? S3CAutoBridgeStatus.Completed : S3CAutoBridgeStatus.LockWaiting);
        }

        internal static async Task RunOrchestration(S3CAutoBridgeState s)
        {
            try
            {
                // 1. Resolve or create the companion (§12.2).
                var companion = DiscoverCompanion(s.RequesterAddress, s.S3CContractUID, out var taken);
                if (taken != null)
                {
                    Set(s, S3CAutoBridgeStatus.Abandoned, $"The vault on chain under the companion's UID {taken} is not the one this wallet created; it is never used, and nothing moved. A retry creates a new companion.");
                    return;
                }
                if (companion == null)
                {
                    Set(s, S3CAutoBridgeStatus.CreatingCompanion);
                    string? why = null;
                    var created = await CreateCompanion(s.RequesterAddress, s.S3CContractUID, s.PriorityFee, reason => why = reason);
                    if (created == null) { Set(s, S3CAutoBridgeStatus.Failed, "Companion creation failed (public DKG)." + (string.IsNullOrEmpty(why) ? "" : " " + why)); return; }
                    s.PublicScUID = created.Value.scUID;
                    s.PublicDepositAddress = created.Value.depositAddress;
                    s.CompanionCreateTxHash = created.Value.txHash;
                    s.NotRelayed = created.Value.txHash == null ? null : TransactionData.NotRelayedNoteFor(created.Value.txHash);
                    companion = VBTCContractV2.GetContract(created.Value.scUID);
                    s.CompanionBalanceBefore = 0M;   // fresh companion
                }
                else
                {
                    s.PublicScUID = companion.SmartContractUID;
                    s.PublicDepositAddress = companion.DepositAddress;
                    // Snapshot the reused companion's balance so we bridge only the arrived delta (§12.3).
                    var bal = await VBTCService.TryGetAvailableTransparentVbtcBalance(s.PublicScUID, s.RequesterAddress);
                    if (!bal.success)
                    {
                        // A zero "before" would bridge the companion's whole existing balance as if it had just arrived.
                        Set(s, S3CAutoBridgeStatus.Abandoned, $"Could not read the companion's balance ({bal.error}); nothing moved. Retry later.");
                        return;
                    }
                    s.CompanionBalanceBefore = bal.availableBalance;
                }
                Set(s, S3CAutoBridgeStatus.AwaitingCompanionReady);

                // NEW-26 (follow-up): BTC goes only to a companion that exists on chain. The create response (and a local
                // record) carries the deposit address before the creation is mined; if it never is, BTC sent there has no
                // contract and no withdrawal path. Wait - at most until the creation can no longer be mined - then take the
                // address from the confirmation-gated GetMPCDepositAddress. Nothing has moved yet if this gives up.
                var waitSeconds = companion == null ? CompanionConfirmMaxSeconds
                    : (int)Math.Clamp(CreationDeadline(companion) - TimeUtil.GetTime() + CeremonyPollSeconds, 0, CompanionConfirmMaxSeconds);
                var confirmedDeposit = await WaitForCompanionOnChain(s.PublicScUID!, waitSeconds, CeremonyPollSeconds, s.RequesterAddress);
                if (string.IsNullOrEmpty(confirmedDeposit) && VBTCContractV2.GetContract(s.PublicScUID!)?.TakenByAnotherVault == true)
                {
                    Set(s, S3CAutoBridgeStatus.Abandoned, $"The vault on chain under the companion's UID {s.PublicScUID} is not the one this wallet created; it is never used, and nothing moved. A retry creates a new companion.");
                    return;
                }
                if (string.IsNullOrEmpty(confirmedDeposit))
                {
                    var dead = companion != null && StateOf(companion, TimeUtil.GetTime()) == CompanionState.Dead;
                    Set(s, S3CAutoBridgeStatus.Abandoned, dead
                        ? "The companion's creation was never mined and can no longer be; nothing moved. A retry will create a new companion."
                        : "The companion's creation is still pending; nothing moved. Retry later - it will be reused once it confirms.");
                    return;
                }
                s.PublicDepositAddress = confirmedDeposit;
                s.NotRelayed = null;

                // 2. Wait for the S3C contract's withdrawal slot to be free (§0 / §12.4).
                Set(s, S3CAutoBridgeStatus.WaitingForContractFree);
                if (!await WaitForContractFree(s.S3CContractUID))
                { Set(s, S3CAutoBridgeStatus.Abandoned, "S3C contract stayed busy past the wait window; nothing moved."); return; }

                // 3. Submit + complete the S3C withdrawal → companion deposit address.
                Set(s, S3CAutoBridgeStatus.WithdrawingFromS3C);
                var (reqOk, reqTxHash) = await VBTCService.RequestWithdrawal(
                    s.S3CContractUID, s.RequesterAddress, s.PublicDepositAddress!, s.RequestedAmount, FeeRate);
                if (!reqOk)
                { Set(s, S3CAutoBridgeStatus.Failed, $"Withdrawal request failed: {reqTxHash}. Funds still in the S3C contract."); return; }

                s.NotRelayed = TransactionData.NotRelayedNoteFor(reqTxHash);

                // A block may carry the request until it is older than its block allows; its timestamp is no later than now.
                var requestDeadline = RequestClock() + MinedWithinSeconds;

                // Give the request a moment to be mined so the contract's Active* fields are populated.
                await Task.Delay(RequestPoll);
                var comp = await WaitUntilMined(s.S3CContractUID, reqTxHash, requestDeadline, RequestPoll);
                // On a vault the chain watches nothing is completed from here: the vault's signers pay the request and
                // the answer says it is in the chain's hands. That is not a failure; the next step waits for the BTC.
                // Not mined by the time no block of an ordinary producer can carry it. A holder of a share of the vault's key may
                // still put it in a block for up to four days (LedgerIntegrityRules.AgedWithdrawalRequestRefusal), so the run
                // does not say the funds stayed: a retry before then could withdraw twice.
                if (!comp.Success && Attestation.BtcVaultView.IsNotMinedYet(comp.ErrorMessage))
                { Set(s, S3CAutoBridgeStatus.Failed, $"Withdrawal request {reqTxHash} was not mined in time ({comp.ErrorMessage}). A holder of the vault's key may still mine it for up to four days: check the S3C contract's withdrawal requests before trying again."); return; }
                if (!comp.Success && !Attestation.BtcVaultView.IsInTheChainsHands(comp.ErrorMessage))
                { Set(s, S3CAutoBridgeStatus.Failed, $"Withdrawal completion failed: {comp.ErrorMessage}. Funds still in the S3C contract."); return; }

                s.NotRelayed = null;
                // 4. Wait for the BTC to arrive at the companion deposit address (confirmed delta).
                Set(s, S3CAutoBridgeStatus.AwaitingBTCArrival);
                var arrivalWindow = Attestation.BtcAttestBalance.IsAttestedVault(s.PublicScUID) ? BtcArrivalMaxSeconds * 4 : BtcArrivalMaxSeconds;
                var (arrived, closedUnpaid) = await WaitForBtcArrival(s.PublicScUID!, s.RequesterAddress, s.CompanionBalanceBefore,
                    s.S3CContractUID, reqTxHash, arrivalWindow, BtcArrivalPoll);
                if (closedUnpaid != null)
                { Set(s, S3CAutoBridgeStatus.Failed, $"The S3C withdrawal was closed without paying the companion ({closedUnpaid}); nothing arrived, and the vBTC was returned to the requester on the S3C contract."); return; }
                if (arrived <= 0M)
                { Set(s, S3CAutoBridgeStatus.Abandoned, "BTC did not arrive within the window; funds safe in the companion — bridge manually."); return; }
                s.ArrivedAmount = arrived;

                // 5. Wait for ETH gas on the derived Base address (<= 1h).
                Set(s, S3CAutoBridgeStatus.AwaitingGas);
                if (!await WaitForGas(s))
                { Set(s, S3CAutoBridgeStatus.Abandoned, "Gas not funded within 1h; funds safe as vBTC in the companion — bridge manually."); return; }

                // 6. Bridge the arrived delta. ExecuteBridgeToBase hands off to the BridgeLockRecord flow.
                Set(s, S3CAutoBridgeStatus.Bridging);
                var bridge = await UserBridgeMintService.ExecuteBridgeToBase(
                    s.PublicScUID!, s.RequesterAddress, s.ArrivedAmount, s.EvmDestination);
                if (!bridge.Success)
                { Set(s, S3CAutoBridgeStatus.Failed, $"Bridge submission failed: {bridge.Message}. Funds safe as vBTC in the companion."); return; }
                LockMade(s, bridge.LockId, bridge.VfxTxHash);
            }
            catch (Exception ex)
            {
                Set(s, S3CAutoBridgeStatus.Failed, $"Unexpected error: {ex.Message}");
            }
        }

        // ── NEW-26 (follow-up): a companion is on chain, pending, or dead - decided by time, not by this node's mempool ──

        /// <summary>Taken: a vault that is not this wallet's (another owner or another key) is on chain under the companion's UID.</summary>
        internal enum CompanionState { OnChain, Pending, Dead, Taken }

        /// <summary>Longest a finished ceremony can wait for its contract to be created (controller cleanup: active + terminal TTL).</summary>
        private const long CeremonyLifetimeSeconds = 2 * 3600;

        /// <summary>
        /// The last moment a companion's creation can still be mined: its creation timestamp + <see cref="MinedWithinSeconds"/>
        /// (a block refuses an older transaction). Records made before the timestamp was stored fall back to the ceremony
        /// start in the contract UID + the longest a ceremony stays usable + the same.
        /// </summary>
        internal static long CreationDeadline(VBTCContractV2 c)
        {
            const long ageLimit = MinedWithinSeconds;
            if (c.CreateTxTimestamp.HasValue) return c.CreateTxTimestamp.Value + ageLimit;
            var parts = (c.SmartContractUID ?? "").Split(':');
            return parts.Length == 2 && long.TryParse(parts[1], out var start) ? start + CeremonyLifetimeSeconds + ageLimit : 0;
        }

        internal static CompanionState StateOf(VBTCContractV2 c, long now)
        {
            if (c.TakenByAnotherVault) return CompanionState.Taken;
            // On chain only as the vault this wallet created: its owner and the key of the wallet's own ceremony. A contract
            // under the UID that cannot be read as a vault is judged by time, as if nothing were there.
            var vault = string.IsNullOrEmpty(c.SmartContractUID) ? null : VBTCChainView.GetVault(c.SmartContractUID);
            if (vault != null)
                return VBTCChainView.IsVaultOf(vault, c) ? CompanionState.OnChain : CompanionState.Taken;
            return now <= CreationDeadline(c) ? CompanionState.Pending : CompanionState.Dead;
        }

        /// <summary>Records that the vault on chain under a companion's UID is not this wallet's, so it is never used again.</summary>
        internal static void MarkTaken(VBTCContractV2 c)
        {
            if (c.TakenByAnotherVault) return;
            c.TakenByAnotherVault = true;
            if (!VBTCContractV2.SaveCompanionTaken(c)) return;
            var onChain = VBTCChainView.GetVault(c.SmartContractUID);
            ErrorLogUtility.LogError($"[S3C AutoBridge] The vault on chain under companion {c.SmartContractUID} is not the one this wallet created "
                + $"(owner {onChain?.OwnerAddress ?? "?"}, expected {c.OwnerAddress}; key {onChain?.Feature.FrostGroupPublicKey ?? "?"}, expected {c.FrostGroupPublicKey}). "
                + "It is never used and no Bitcoin is sent to it.", "S3CAutoBridgeService.MarkTaken");
        }

        // §12.2: scan the requester's owned contracts for an existing public companion linked to the S3C.
        // NEW-26 (follow-up): a companion on chain is reused; otherwise a companion whose creation can still be mined is
        // waited for (a retry must not create a duplicate while it is pending); a dead one (its creation can never be mined)
        // is ignored, so a retry creates a new one. Local records are never deleted: a creation this node dropped can still
        // be mined through a peer, and then the companion is found and served as usual.
        internal static VBTCContractV2? DiscoverCompanion(string requester, string s3cUID) => DiscoverCompanion(requester, s3cUID, out _);

        /// <summary>
        /// The same, and reports in <paramref name="newlyTaken"/> the UID of a record found in this call to have another
        /// vault on chain under it (now marked, and never returned); null if none.
        /// </summary>
        internal static VBTCContractV2? DiscoverCompanion(string requester, string s3cUID, out string? newlyTaken)
        {
            newlyTaken = null;
            var now = TimeUtil.GetTime();
            VBTCContractV2? onChain = null, pending = null;
            foreach (var c in VBTCContractV2.GetContractsByOwner(requester))
            {
                if (c.IsS3C || c.LinkedContractUID != s3cUID || string.IsNullOrEmpty(c.SmartContractUID) || c.TakenByAnotherVault) continue;
                switch (StateOf(c, now))
                {
                    case CompanionState.Taken:
                        MarkTaken(c);
                        newlyTaken ??= c.SmartContractUID;
                        break;
                    case CompanionState.OnChain: onChain ??= c; break;
                    case CompanionState.Pending: pending ??= c; break;
                }
            }
            return onChain ?? pending;
        }

        /// <summary>
        /// Waits for a companion's ceremony held here: true once it completes, false once it fails (or is not held), null once
        /// <see cref="CeremonyMaxSeconds"/> pass without progress in it. Counted from its last progress, not its start: a
        /// ceremony that drops a stalling validator and runs again goes on past the limit while it still progresses.
        /// </summary>
        internal static async Task<bool?> WaitForCeremony(string ceremonyId)
        {
            while (true)
            {
                var ceremony = VBTCController.HeldCeremony(ceremonyId);
                if (ceremony == null || ceremony.Status == CeremonyStatus.Failed || ceremony.Status == CeremonyStatus.TimedOut) return false;
                if (ceremony.Status == CeremonyStatus.Completed) return true;
                if (CeremonyClock() - ceremony.LastActiveAt() >= CeremonyMaxSeconds) return null;
                await Task.Delay(CeremonyPoll);
            }
        }

        // §12.2: create a public companion linked to the S3C contract via the live ceremony path
        // (forcePublic so the DKG uses the public pool even on an S3C-configured node).
        // The reason its ceremony failed is handed to `failed`: it may name the priority fee that would have won it its places.
        private static async Task<(string scUID, string depositAddress, string? txHash)?> CreateCompanion(string requester, string s3cUID, decimal? priorityFee, Action<string?> failed)
        {
            try
            {
                var controller = new VBTCController();
                var initJson = await controller.InitiateMPCCeremony(requester, forcePublic: true, priorityFee: priorityFee);
                var initObj = JObject.Parse(initJson);
                if (initObj["Success"]?.ToObject<bool>() != true) return null;
                var ceremonyId = initObj["CeremonyId"]?.ToObject<string>();
                if (string.IsNullOrEmpty(ceremonyId)) return null;

                // Wait on the shared in-memory ceremony state until completion.
                var finished = await WaitForCeremony(ceremonyId);
                if (finished == false)
                {
                    failed(VBTCController.HeldCeremony(ceremonyId)?.ErrorMessage);
                    return null;
                }
                if (finished == null)
                {
                    await controller.CancelCeremony(ceremonyId, requester); // no longer waited for: it pays no priority fee from here
                    return null;
                }

                var createJson = await controller.CreateVBTCContract(new VBTCContractPayload
                {
                    OwnerAddress = requester,
                    Name = "S3C Companion",
                    Ticker = "vBTC",
                    CeremonyId = ceremonyId,
                    LinkedContractUID = s3cUID
                });
                var createObj = JObject.Parse(createJson);
                if (createObj["Success"]?.ToObject<bool>() != true) return null;
                var scUID = createObj["SmartContractUID"]?.ToObject<string>();
                var deposit = createObj["DepositAddress"]?.ToObject<string>();
                if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(deposit)) return null;
                return (scUID, deposit, createObj["TransactionHash"]?.ToObject<string>());
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[S3C AutoBridge] CreateCompanion error: {ex.Message}", "S3CAutoBridgeService.CreateCompanion");
                return null;
            }
        }

        /// <summary>
        /// NEW-26 (follow-up): the companion's deposit address once its contract is on chain, polling up to
        /// <paramref name="maxSeconds"/>; null if it never confirms. Uses GetMPCDepositAddress, which answers only for a
        /// contract in chain state, and only for the vault this wallet created under the UID (owned by
        /// <paramref name="requester"/> when given). A vault that is not that one is never waited for: the local record is
        /// marked and null is returned at once.
        /// </summary>
        internal static async Task<string?> WaitForCompanionOnChain(string companionScUID, int maxSeconds, int pollSeconds, string? requester = null)
        {
            var controller = new VBTCController();
            var waited = 0;
            while (true)
            {
                try
                {
                    var obj = JObject.Parse(await controller.GetMPCDepositAddress(companionScUID, requester));
                    var address = obj["DepositAddress"]?.ToObject<string>();
                    if (obj["Success"]?.ToObject<bool>() == true && !string.IsNullOrEmpty(address))
                        return address;
                    if (obj["NotTheExpectedVault"]?.ToObject<bool>() == true)
                    {
                        var local = VBTCContractV2.GetContract(companionScUID);
                        // Judged by the record as it is now: a vault transferred meanwhile is its new owner's, in the record too.
                        if (local != null) { if (StateOf(local, TimeUtil.GetTime()) == CompanionState.Taken) MarkTaken(local); }
                        else ErrorLogUtility.LogError($"[S3C AutoBridge] The vault on chain under companion {companionScUID} is not owned by {requester}; no Bitcoin is sent to it.", "S3CAutoBridgeService.WaitForCompanionOnChain");
                        return null;
                    }
                }
                catch { }
                if (waited >= maxSeconds) return null;
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds));
                waited += pollSeconds;
            }
        }

        // §12.4: turn §0's per-contract reject into a local wait-and-retry, bounded by a timeout.
        // From VbtcWithdrawalConcurrencyHeight other holders' requests no longer lock the contract: no wait.
        private static async Task<bool> WaitForContractFree(string s3cUID)
        {
            if (VBTCService.WithdrawalConcurrencyActive(VBTCService.NextBlockHeight))
                return true;
            var waited = 0;
            while (waited < ContractFreeMaxSeconds)
            {
                var height = Globals.LastBlock?.Height ?? 0;
                if (!VBTCWithdrawalRequest.HasActiveContractRequest(s3cUID, height))
                    return true;
                await Task.Delay(TimeSpan.FromSeconds(ContractFreePollSeconds));
                waited += ContractFreePollSeconds;
            }
            // Final check after the loop.
            return !VBTCWithdrawalRequest.HasActiveContractRequest(s3cUID, Globals.LastBlock?.Height ?? 0);
        }

        /// <summary>
        /// The completion answer for the withdrawal request, asked again every <paramref name="poll"/> while it says the
        /// request is not mined yet, until <paramref name="deadline"/>: the last moment the request can still be mined. A
        /// request that waits in the pool longer than a few blocks is still pending, not failed.
        /// </summary>
        internal static async Task<(bool Success, string ErrorMessage)> WaitUntilMined(string s3cUID, string requestHash, long deadline, TimeSpan poll)
        {
            while (true)
            {
                var comp = await VBTCService.CompleteWithdrawal(s3cUID, requestHash);
                if (comp.Success || !Attestation.BtcVaultView.IsNotMinedYet(comp.ErrorMessage) || RequestClock() > deadline)
                    return (comp.Success, comp.ErrorMessage);
                await Task.Delay(poll);
            }
        }

        // §12.4: dedicated poll of the companion deposit address for the confirmed arrival delta.
        /// <summary>
        /// What arrived at the companion from the withdrawal itself, in BTC: once the companion holds a spendable coin paid
        /// by the Bitcoin transaction that settled the request, that coin's value, and never more than the companion's
        /// balance rose since <paramref name="before"/>. Anything else paid to the companion's public deposit address is
        /// not the withdrawal's arrival. 0 if it has not arrived within <paramref name="windowSeconds"/>. If the withdrawal
        /// is closed without being paid, the wait ends at once and <c>ClosedUnpaid</c> names how it was closed.
        /// </summary>
        internal static async Task<(decimal Arrived, string? ClosedUnpaid)> WaitForBtcArrival(string companionScUID, string requester, decimal before,
            string s3cUID, string requestHash, int windowSeconds, int pollSeconds)
        {
            // A companion the chain watches is credited when consensus counts the deposit: after the withdrawal's
            // transaction is signed by the vault's signers, mined, and buried under the confirmation depth (six blocks
            // on mainnet, about an hour on its own). The window that suited a one-confirmation Electrum balance is too
            // short for that, so the caller gives such a companion a longer one.
            var waited = 0;
            while (true)
            {
                if (ClosedUnpaid(s3cUID, requestHash) is { } closed)
                    return (0M, closed);
                var own = WithdrawalPaidToCompanion(companionScUID, s3cUID, requestHash);
                if (own > 0M)
                {
                    var bal = await VBTCService.TryGetAvailableTransparentVbtcBalance(companionScUID, requester);
                    if (bal.success && bal.availableBalance > before)
                        return (Math.Min(own, bal.availableBalance - before), null);
                }
                if (waited >= windowSeconds) return (0M, null);
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds));
                waited += pollSeconds;
            }
        }

        /// <summary>
        /// How the withdrawal request on the S3C vault was closed without being paid (voided, expired, cancelled or
        /// released: its vBTC is returned to its requester), or null while it is open or once it is settled.
        /// </summary>
        internal static string? ClosedUnpaid(string s3cUID, string requestHash)
        {
            var state = Attestation.BtcVaultView.Row(s3cUID, requestHash)?.State;
            return state is Attestation.VaultWithdrawalState.Void or Attestation.VaultWithdrawalState.Expired
                or Attestation.VaultWithdrawalState.Cancelled or Attestation.VaultWithdrawalState.Released
                ? state.ToString() : null;
        }

        /// <summary>
        /// The companion's held coins, credited and buried deep enough to spend, that the Bitcoin transaction which settled
        /// the withdrawal request on the S3C vault paid, in BTC; 0 while the request is not settled.
        /// </summary>
        internal static decimal WithdrawalPaidToCompanion(string companionScUID, string s3cUID, string requestHash)
        {
            var row = Attestation.BtcVaultView.Row(s3cUID, requestHash);
            if (row == null || row.State != Attestation.VaultWithdrawalState.Settled || string.IsNullOrEmpty(row.SettledTxid))
                return 0M;
            var paidBy = row.SettledTxid.ToLowerInvariant() + ":";
            var meta = Attestation.BtcAttestStore.GetMeta();
            var waits = new Attestation.BtcDepositMaturity.Reading(null); // what the companion spent of late, read once for all of that transaction's outputs
            // Only that transaction's outputs are read: a range of the outpoint index, not the companion's whole history.
            var sats = Attestation.BtcAttestStore.Db.GetCollection<Attestation.VaultCoinRow>(Attestation.BtcAttestStore.Coins)
                .Find(DbQuery.StartsWith("_id", paidBy))
                .Where(c => c.SmartContractUID == companionScUID
                    && c.Outpoint.StartsWith(paidBy, StringComparison.Ordinal)
                    && (c.Status == Attestation.VaultCoinStatus.Unspent || c.Status == Attestation.VaultCoinStatus.Pinned)
                    && !c.BacksNothing
                    && waits.Mature(c, meta))
                .Sum(c => c.ValueSats);
            return sats / Attestation.BtcAttestBalance.SatsPerBtc;
        }

        // §12.4: poll ETH gas on the derived Base address for up to 1h.
        private static async Task<bool> WaitForGas(S3CAutoBridgeState s)
        {
            if (string.IsNullOrEmpty(s.BaseGasAddress)) return false;
            var waited = 0;
            while (waited < GasMaxSeconds)
            {
                var eth = await BaseBridgeService.GetEthBalanceAsync(s.BaseGasAddress);
                if (eth.Success) s.BaseGasEthBalance = eth.BalanceEth;
                if (eth.Success && eth.BalanceEth > 0M) return true;
                await Task.Delay(TimeSpan.FromSeconds(GasPollSeconds));
                waited += GasPollSeconds;
            }
            return false;
        }
    }
}
