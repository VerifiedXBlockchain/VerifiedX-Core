using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VbtcBaseBridge = VerifiedXCore.Bitcoin.Services.BaseBridgeService;
using VbtcBaseBridgeExit = VerifiedXCore.Bitcoin.Services.BaseBridgeExitWatchService;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using FrostBlacklist = VerifiedXCore.Bitcoin.Services.FrostContractBlacklist;
using System.Collections.Concurrent;
using System.Text;

namespace VerifiedXCore.Bitcoin.Controllers
{
    /// <summary>
    /// vBTC V2 Controller - MPC-based Tokenized Bitcoin
    /// </summary>
    [ActionFilterController]
    [Route("vbtcapi/[controller]")]
    [Route("vbtcapi/[controller]/{somePassword?}")]
    [ApiController]
    public class VBTCController : ControllerBase
    {
        #region In-Memory Ceremony Storage

        /// <summary>
        /// In-memory storage for MPC ceremony states
        /// Key: CeremonyId, Value: MPCCeremonyState
        /// </summary>
        private static readonly ConcurrentDictionary<string, MPCCeremonyState> _ceremonies = new();

        /// <summary>
        /// Maximum number of concurrent active (non-terminal) ceremonies allowed across all requestors.
        /// </summary>
        private const int MaxConcurrentCeremonies = 100;

        /// <summary>
        /// Check if a ceremony status is terminal (completed, failed, or timed out)
        /// </summary>
        private static bool IsCeremonyTerminal(CeremonyStatus status) =>
            status == CeremonyStatus.Completed || status == CeremonyStatus.Failed || status == CeremonyStatus.TimedOut;

        /// <summary>
        /// Public accessor for the cleanup service to prune stale ceremonies.
        /// Removes all ceremonies older than the given TTL, and any terminal ceremonies older than terminalTTL.
        /// Returns the number of ceremonies removed.
        /// </summary>
        public static int CleanupStaleCeremonies(long activeTtlSeconds = 3600, long terminalTtlSeconds = 3600)
        {
            var now = TimeUtil.GetTime();
            var removedCount = 0;

            foreach (var kvp in _ceremonies)
            {
                var ceremony = kvp.Value;

                if (IsCeremonyTerminal(ceremony.Status))
                {
                    // Terminal ceremonies: remove terminalTtlSeconds after they ended, so a result that came late is kept as
                    // long as one that came early.
                    if (now - (ceremony.CompletedTimestamp ?? ceremony.LastActiveAt()) > terminalTtlSeconds)
                    {
                        if (_ceremonies.TryRemove(kvp.Key, out _))
                            removedCount++;
                    }
                }
                else
                {
                    // Active ceremonies: force-expire after activeTtlSeconds without progress (one still running its
                    // attempts goes on, however long it has run)
                    if (now - ceremony.LastActiveAt() > activeTtlSeconds)
                    {
                        ceremony.Status = CeremonyStatus.TimedOut;
                        ceremony.ErrorMessage = "Ceremony expired due to inactivity (no progress for the TTL).";
                        ceremony.CompletedTimestamp = now;
                        removedCount++;
                    }
                }
            }

            return removedCount;
        }

        /// <summary>
        /// Remove a specific ceremony from memory (used after contract creation consumes the result, and when its owner cancels it). It sends no
        /// priority fee from here (DkgPriorityFee.SendOrCancel).
        /// </summary>
        public static bool RemoveCeremony(string ceremonyId)
        {
            lock (DkgPriorityFee.SendOrCancel) return _ceremonies.TryRemove(ceremonyId, out _);
        }

        /// <summary>The ceremony held here under <paramref name="ceremonyId"/>, or null.</summary>
        internal static MPCCeremonyState? HeldCeremony(string ceremonyId) => _ceremonies.TryGetValue(ceremonyId, out var held) ? held : null;

        /// <summary>Whether a ceremony is still held here: a cancelled one is not, and its run pays no fee and ends with the attempt under way.</summary>
        internal static bool StillHeld(string ceremonyId, MPCCeremonyState ceremony) =>
            _ceremonies.TryGetValue(ceremonyId, out var held) && ReferenceEquals(held, ceremony);

        /// <summary>The longest that a creation waits for its turn: as long as a ceremony without progress is held.</summary>
        private static readonly TimeSpan LongestWaitForATurn = TimeSpan.FromHours(1);

        /// <summary>
        /// Waits until a creation may run beside the others this node runs (FrostMPCService.TurnToCreate). Each creation takes its turn before it
        /// looks for its validators, and holds it to its end. Null when it was cancelled meanwhile, or, ended here, when its turn did not
        /// come in time. <paramref name="signedUntil"/>: until when the starts its owner signed beforehand are good.
        /// </summary>
        private static async Task<IDisposable?> ItsTurn(MPCCeremonyState ceremony, long? signedUntil = null)
        {
            bool Wanted() => StillHeld(ceremony.CeremonyId, ceremony) && !IsCeremonyTerminal(ceremony.Status);
            var usable = signedUntil is { } until ? TimeSpan.FromSeconds(until - Services.FrostMPCService.StartsLeftToRunSeconds - TimeUtil.GetTime()) : TimeSpan.MaxValue;
            var turn = await Services.FrostMPCService.TurnToCreate(ceremony.OwnerAddress, ceremony.IsS3C, usable < LongestWaitForATurn ? usable : LongestWaitForATurn, Wanted,
                stillWaiting: () => (ceremony.WaitsItsTurn, ceremony.LastProgressTimestamp) = (true, TimeUtil.GetTime()));
            ceremony.WaitsItsTurn = false;
            // By the height it runs at: a rule may have begun while it waited.
            ceremony.RequiredThreshold = FrostDkgAttestation.CreationThresholdPercent(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight, ceremony.IsS3C);
            if (turn == null && Wanted())
            {
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = $"This node runs {VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE} vault creations at once, as many as a validator takes from one network, " +
                    (usable < LongestWaitForATurn ? "and this one's turn did not come while its owner's signatures were good. Prepare and sign it again." : "and this one's turn did not come within the hour. Begin it again.");
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
            }
            return turn;
        }

        /// <summary>
        /// Static method to initiate a ceremony — called by both the local VBTCController endpoint
        /// and the public FrostStartup endpoint. Returns a JSON string result.
        /// </summary>
        public static async Task<string> InitiateMPCCeremonyStatic(string ownerAddress)
        {
            try
            {
                if (string.IsNullOrEmpty(ownerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner address cannot be null" });

                // Anti-spam: Check if this owner already has an active (non-terminal) ceremony
                var existingActive = _ceremonies.Values.FirstOrDefault(c =>
                    c.OwnerAddress == ownerAddress && !IsCeremonyTerminal(c.Status));
                if (existingActive != null)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "You already have an active MPC ceremony in progress. Complete or cancel it before starting a new one.",
                        ExistingCeremonyId = existingActive.CeremonyId,
                        Status = existingActive.Status.ToString(),
                        ProgressPercentage = existingActive.ProgressPercentage
                    });
                }

                // Anti-spam: Check global concurrent ceremony cap
                var activeCeremonyCount = _ceremonies.Values.Count(c => !IsCeremonyTerminal(c.Status));
                if (activeCeremonyCount >= MaxConcurrentCeremonies)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = $"Maximum concurrent ceremony limit reached ({MaxConcurrentCeremonies}). Please try again later.",
                        ActiveCeremonies = activeCeremonyCount
                    });
                }

                // Generate unique ceremony ID. NEW-26: it is the contract UID (the validators attest the DKG for it).
                var ceremonyId = FrostDkgAttestation.NewContractUid(ownerAddress);
                var currentTime = TimeUtil.GetTime();

                // Create initial ceremony state
                var ceremony = new MPCCeremonyState
                {
                    CeremonyId = ceremonyId,
                    OwnerAddress = ownerAddress,
                    Status = CeremonyStatus.Initiated,
                    InitiatedTimestamp = currentTime,
                    RequiredThreshold = FrostDkgAttestation.CreationThresholdPercent(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight, isS3C: false),
                    ProgressPercentage = 0,
                    CurrentRound = 0
                };

                // Store in memory
                if (!_ceremonies.TryAdd(ceremonyId, ceremony))
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to create ceremony" });
                }

                // Start background ceremony process (validator-only local execution)
                _ = Task.Run(async () => await ExecuteMPCCeremonyLocallyStatic(ceremonyId));

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "MPC ceremony initiated successfully. Use GetCeremonyStatus to check progress.",
                    CeremonyId = ceremonyId,
                    Status = ceremony.Status.ToString(),
                    InitiatedTimestamp = currentTime
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Static method to get ceremony status — called by both the local VBTCController endpoint
        /// and the public FrostStartup endpoint. Returns a JSON string result.
        /// </summary>
        public static string GetCeremonyStatusStatic(string ceremonyId)
        {
            try
            {
                if (string.IsNullOrEmpty(ceremonyId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony ID cannot be null" });

                if (!_ceremonies.TryGetValue(ceremonyId, out var ceremony))
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony not found" });
                }

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Ceremony status retrieved",
                    CeremonyId = ceremony.CeremonyId,
                    Status = ceremony.Status.ToString(),
                    OwnerAddress = ceremony.OwnerAddress,
                    ProgressPercentage = ceremony.ProgressPercentage,
                    CurrentRound = ceremony.CurrentRound,
                    InitiatedTimestamp = ceremony.InitiatedTimestamp,
                    CompletedTimestamp = ceremony.CompletedTimestamp,
                    ErrorMessage = ceremony.ErrorMessage,
                    // It failed for want of places: the priority fee that would have won them, for its owner to decide on. Null otherwise.
                    PriorityFeeThatWins = ceremony.PriorityFeeThatWins,
                    // NEW-26 (follow-up): the deposit address is served by GetMPCDepositAddress once the contract is on chain;
                    // BTC sent to it before then has no contract (and no withdrawal path) if the contract is refused.
                    DepositAddress = (string?)null,
                    FrostGroupPublicKey = ceremony.Status == CeremonyStatus.Completed ? ceremony.FrostGroupPublicKey : null,
                    DKGProof = ceremony.Status == CeremonyStatus.Completed ? ceremony.DKGProof : null,
                    ValidatorCount = ceremony.ValidatorSnapshot?.Count ?? 0,
                    RequiredThreshold = ceremony.RequiredThreshold,
                    ProofBlockHeight = ceremony.ProofBlockHeight,
                    // The contract UID to create the contract with: the ceremony id unless the ceremony was rerun after
                    // dropping validators that failed it (each run is attested under its own UID).
                    ContractUID = ceremony.Status == CeremonyStatus.Completed ? ceremony.EffectiveContractUID : null,
                    DroppedValidators = ceremony.ExcludedValidators
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Static version of ExecuteMPCCeremonyLocally for use by the FrostStartup public endpoint.
        /// This only runs the validator-local path (no remote delegation).
        /// </summary>
        private static async Task ExecuteMPCCeremonyLocallyStatic(string ceremonyId)
        {
            try
            {
                if (!_ceremonies.TryGetValue(ceremonyId, out var ceremony))
                    return;

                using var turn = await ItsTurn(ceremony);
                if (turn == null) return;

                // This runs on a validator node — coordinate locally
                ceremony.Status = CeremonyStatus.ValidatingValidators;
                ceremony.ProgressPercentage = 5;

                // Get candidate validators — these are all known active validators.
                // Some may be offline. We probe reachability to filter to only online ones.
                var allValidators = VerifiedXCore.Services.ValidatorBond.CeremonyEligible(Services.VBTCValidatorRegistry.GetPublicValidators(), (Globals.LastBlock?.Height ?? 0) + 1);   // S3C §7.1: exclusion-only (public mints never use S3C validators); NEW-26 (follow-up): funded only

                if (allValidators == null || !allValidators.Any())
                {
                    ceremony.Status = CeremonyStatus.Failed;
                    ceremony.ErrorMessage = "No active validators available for vBTC V2 contract creation.";
                    ceremony.CompletedTimestamp = TimeUtil.GetTime();
                    return;
                }

                LogUtility.Log($"[MPC Ceremony] Found {allValidators.Count} registered validators. Probing FROST port reachability...", 
                    "VBTCController.ExecuteMPCCeremonyLocallyStatic");

                // Probe which validators are actually reachable on the FROST port
                var activeValidators = await Services.FrostMPCService.ProbeValidatorReachability(allValidators);

                if (activeValidators.Count < 3) // FROST minimum: need at least 3 for threshold signing
                {
                    ceremony.Status = CeremonyStatus.Failed;
                    ceremony.ErrorMessage = $"Insufficient reachable validators for DKG ceremony. " +
                        $"Only {activeValidators.Count} of {allValidators.Count} registered validators are online on FROST port " +
                        $"(minimum 3 required).";
                    ceremony.CompletedTimestamp = TimeUtil.GetTime();
                    LogUtility.Log($"[MPC Ceremony] {ceremony.ErrorMessage}", "VBTCController.ExecuteMPCCeremonyLocallyStatic");
                    return;
                }

                // NEW-26 (follow-up): refuse up front when too few validators are reachable to attest the contract.
                var staticShortfall = FrostDkgAttestation.PreCeremonyShortfall(activeValidators.Count, ceremony.IsS3C, allValidators.Count);
                if (staticShortfall != null)
                {
                    ceremony.Status = CeremonyStatus.Failed;
                    ceremony.ErrorMessage = staticShortfall;
                    ceremony.CompletedTimestamp = TimeUtil.GetTime();
                    return;
                }

                LogUtility.Log($"[MPC Ceremony] Starting DKG with {activeValidators.Count} reachable validators " +
                    $"(out of {allValidators.Count} registered).", "VBTCController.ExecuteMPCCeremonyLocallyStatic");

                ceremony.ProgressPercentage = 15;
                ceremony.Status = CeremonyStatus.Round1InProgress;

                // Failing participants are dropped and the ceremony rerun while the rest still meet the NEW-26 participation rule.
                var dkgRun = await Services.FrostMPCService.CoordinateDKGCeremony(
                    ceremonyId,
                    ceremony.OwnerAddress,
                    activeValidators,
                    ceremony.RequiredThreshold,
                    (round, percentage) =>
                    {
                        ceremony.CurrentRound = round;
                        ceremony.LastProgressTimestamp = TimeUtil.GetTime();
                        ceremony.ProgressPercentage = percentage;
                        if (round == 1 && ceremony.Status != CeremonyStatus.Round1InProgress)
                            ceremony.Status = CeremonyStatus.Round1InProgress;
                        else if (round == 2 && ceremony.Status != CeremonyStatus.Round2InProgress)
                            ceremony.Status = CeremonyStatus.Round2InProgress;
                        else if (round == 3 && ceremony.Status != CeremonyStatus.Round3InProgress)
                            ceremony.Status = CeremonyStatus.Round3InProgress;
                    },
                    participantShortfall: n => FrostDkgAttestation.PreCeremonyShortfall(n, ceremony.IsS3C, allValidators.Count),
                    stillWanted: () => StillHeld(ceremonyId, ceremony)
                );
                ceremony.ExcludedValidators = dkgRun.Excluded.Count > 0 ? dkgRun.Excluded : null;
                ceremony.PriorityFeeThatWins = dkgRun.PriorityFeeThatWins;

                var dkgResult = dkgRun.Result;
                if (dkgResult == null)
                {
                    ceremony.Status = CeremonyStatus.Failed;
                    ceremony.ErrorMessage = "FROST DKG ceremony failed: " + (dkgRun.Error ?? "unable to generate Taproot address");
                    ceremony.CompletedTimestamp = TimeUtil.GetTime();
                    return;
                }

                // Snapshot only the validators that actually participated (responded with shares)
                ceremony.ValidatorSnapshot = dkgResult.ParticipantAddresses;
                LogUtility.Log($"[MPC Ceremony] Validator snapshot built from {dkgResult.ParticipantAddresses.Count} actual respondents " +
                    $"(out of {activeValidators.Count} candidates).", "VBTCController.ExecuteMPCCeremonyLocallyStatic");

                // NEW-26 (follow-up): a finished ceremony whose contract consensus would refuse must not expose a deposit address.
                var staticResultError = FrostDkgAttestation.CeremonyResultError(dkgRun.ContractUID!, dkgResult.GroupPublicKey, dkgResult.TaprootAddress, dkgResult.DKGProof, dkgResult.ParticipantAddresses, ceremony.IsS3C, ceremony.OwnerAddress);
                if (staticResultError != null)
                {
                    ceremony.Status = CeremonyStatus.Failed;
                    ceremony.ErrorMessage = "The key ceremony finished, but its contract would be refused: " + staticResultError;
                    ceremony.CompletedTimestamp = TimeUtil.GetTime();
                    return;
                }

                ceremony.ContractUID = dkgRun.ContractUID;
                ceremony.DepositAddress = dkgResult.TaprootAddress;
                ceremony.FrostGroupPublicKey = dkgResult.GroupPublicKey;
                ceremony.DKGProof = dkgResult.DKGProof;
                ceremony.ProofBlockHeight = Globals.LastBlock.Height;
                ceremony.Status = CeremonyStatus.Completed;
                ceremony.ProgressPercentage = 100;
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
            }
            catch (Exception ex)
            {
                if (_ceremonies.TryGetValue(ceremonyId, out var ceremony))
                {
                    ceremony.Status = CeremonyStatus.Failed;
                    ceremony.ErrorMessage = ex.Message;
                    ceremony.CompletedTimestamp = TimeUtil.GetTime();
                }
            }
        }

        #endregion

        #region API Status

        /// <summary>
        /// Check Status of vBTC V2 API
        /// </summary>
        /// <returns>API name and version</returns>
        [HttpGet]
        public IEnumerable<string> Get()
        {
            return new string[] { "VFX/vBTC-V2", "vBTC API V2 - MPC Based" };
        }

        #endregion

        #region Validator Management

        // RegisterValidator removed — on-chain registration goes through
        // ValidatorService.SendVBTCV2RegistrationTx() called by StartupValidatorProcess().
        // Use GetValidatorList / GetValidatorStatus to query validators.

        /// <summary>
        /// Get list of all registered vBTC V2 validators
        /// </summary>
        /// <param name="activeOnly">Filter for active validators only</param>
        /// <returns>List of validators</returns>
        [HttpGet("GetValidatorList/{activeOnly?}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetValidatorList(bool activeOnly = false)
        {
            try
            {
                var validators = activeOnly
                    ? Services.VBTCValidatorRegistry.GetActiveValidators()
                    : Services.VBTCValidatorRegistry.GetActiveValidators();

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Validators retrieved",
                    Validators = validators
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Validator sends heartbeat to maintain active status
        /// </summary>
        /// <param name="validatorAddress">Validator VFX address</param>
        /// <returns>Heartbeat confirmation</returns>
        [HttpPost("ValidatorHeartbeat/{validatorAddress}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> ValidatorHeartbeat(string validatorAddress)
        {
            try
            {
                // Update validator's last heartbeat block
                var validator = Services.VBTCValidatorRegistry.GetValidator(validatorAddress);
                if (validator == null)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Validator not found" });
                }
                // No DB update needed — VBTCValidatorRegistry derives state from block scanning

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Heartbeat recorded",
                    ValidatorAddress = validatorAddress,
                    CurrentBlock = Globals.LastBlock.Height
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get validator status and details
        /// </summary>
        /// <param name="validatorAddress">Validator VFX address</param>
        /// <returns>Validator details</returns>
        [HttpGet("GetValidatorStatus/{validatorAddress}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetValidatorStatus(string validatorAddress)
        {
            try
            {
                var validator = Services.VBTCValidatorRegistry.GetValidator(validatorAddress);
                if (validator == null)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Validator not found" });
                }

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Validator found",
                    Validator = validator,
                    Bond = VerifiedXCore.Services.ValidatorBond.Describe(validatorAddress)
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        /// <summary>
        /// The validator bond of an address: whether its stake is locked, how much it can send, when it unlocks after
        /// an exit, and from which block it counts for a vault's key ceremony. Answers for any address, registered or not.
        /// </summary>
        [HttpGet("GetValidatorBond/{address}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetValidatorBond(string address)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(address))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Address is required" });
                return JsonConvert.SerializeObject(new { Success = true, Bond = VerifiedXCore.Services.ValidatorBond.Describe(address.Trim()) });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// The slashing gate's readout, as of this node's tip: every committee member, elector (of an emergency election at the
        /// tip, and of the open term's rotation) and hard-coded seed that would hold no role from SlashBurnHeight, because it
        /// was slashed, its exit was recorded, or no bond holds its stake, with why. Clear is true when there are none and
        /// everything was read: run it before the height is set and again before the gate is reached. Read-only; answers
        /// whether or not the gate is set.
        /// </summary>
        [HttpGet("GetSlashGateReadout")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetSlashGateReadout()
        {
            try
            {
                var report = VerifiedXCore.Services.SlashBurnGateReadout.Compute();
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, Message = VerifiedXCore.Services.SlashBurnGateReadout.Line(report), Readout = report }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// Send the validator exit transaction for an address this wallet holds: the graceful way out. The validator
        /// stops counting on chain at once, and its bonded 5,000 VFX unlocks 1,200 blocks after the exit is mined.
        /// Works for a validator that is no longer running too (it is still bonded until it exits). If this node is
        /// validating with that address it also stops validating: left validating, the node would announce the
        /// validator again after a restart and so undo the exit. A validator that holds key shares of vaults is still
        /// needed to sign their withdrawals after it exits: keep its node and its key shares.
        /// </summary>
        [HttpPost("ExitValidator/{address}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> ExitValidator(string address)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(address))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Address is required" });
                var (ok, message) = await VerifiedXCore.Services.ValidatorService.SendValidatorExit(address.Trim());
                var stopped = false;
                if (ok && AccountData.GetSingleAccount(address.Trim())?.IsValidating == true)
                {
                    await VerifiedXCore.Services.ValidatorService.DoMasterNodeStop();
                    stopped = true;
                }
                return JsonConvert.SerializeObject(new
                {
                    Success = ok,
                    Message = ok ? $"Exit transaction sent{(stopped ? ", and this node has stopped validating" : "")}. The stake unlocks {VerifiedXCore.Services.ValidatorBond.WaitForAnExitNowWords} after it is mined; follow it with GetValidatorBond. If this validator holds key shares of vaults that hold coins, keep its node running with its key shares: it keeps signing for them, and their withdrawals still need its signature." : message,
                    ExitTxHash = ok ? message : null,
                    Bond = VerifiedXCore.Services.ValidatorBond.Describe(address.Trim()),
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #region MPC Ceremony Management

        /// <summary>
        /// Initiate an MPC (FROST DKG) ceremony to generate a deposit address
        /// This runs asynchronously in the background - use GetCeremonyStatus to check progress.
        /// Free, but for one case: when so many validators have every ceremony place taken that the ceremony cannot do without
        /// them, the owner's address pays the priority fee they ask for (1 VFX), once.
        /// When owners that paid or hold more keep those places, GetCeremonyStatus names the fee that would win one
        /// (PriorityFeeThatWins): all its fees over the last 50 blocks. It is paid only if the owner begins again with it as
        /// <paramref name="priorityFee"/>, less what it paid already.
        /// </summary>
        /// <param name="ownerAddress">Address requesting the ceremony</param>
        /// <param name="forcePublic"></param>
        /// <param name="priorityFee">Optional: the priority fee in VFX the owner agrees to pay if it is needed, 1 at least and 20 at most, with what it paid in fees over the last blocks; 1 when not given</param>
        /// <returns>Ceremony ID for tracking progress</returns>
        [HttpPost("InitiateMPCCeremony/{ownerAddress}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> InitiateMPCCeremony(string ownerAddress, bool forcePublic = false, decimal? priorityFee = null)
        {
            try
            {
                if (string.IsNullOrEmpty(ownerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner address cannot be null" });
                if (priorityFee is { } chosen && VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.ChoiceRefusal(chosen) is { } feeRefusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = feeRefusal });

                // S3C §2.1: if S3C= is configured but invalid, refuse to mint rather than silently
                // falling back to the public pool. forcePublic companions (§5) are exempt.
                if (!forcePublic && Globals.S3CConfigInvalid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "S3C configuration is present but invalid; refusing to mint. Fix the S3C= config and restart." });

                // Anti-spam: Check if this owner already has an active (non-terminal) ceremony
                var existingActive = _ceremonies.Values.FirstOrDefault(c =>
                    c.OwnerAddress == ownerAddress && !IsCeremonyTerminal(c.Status));
                if (existingActive != null)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "You already have an active MPC ceremony in progress. Complete or cancel it before starting a new one.",
                        ExistingCeremonyId = existingActive.CeremonyId,
                        Status = existingActive.Status.ToString(),
                        ProgressPercentage = existingActive.ProgressPercentage
                    });
                }

                // Anti-spam: Check global concurrent ceremony cap
                var activeCeremonyCount = _ceremonies.Values.Count(c => !IsCeremonyTerminal(c.Status));
                if (activeCeremonyCount >= MaxConcurrentCeremonies)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = $"Maximum concurrent ceremony limit reached ({MaxConcurrentCeremonies}). Please try again later.",
                        ActiveCeremonies = activeCeremonyCount
                    });
                }

                // Generate unique ceremony ID. NEW-26: it is the contract UID (the validators attest the DKG for it).
                var ceremonyId = FrostDkgAttestation.NewContractUid(ownerAddress);
                var currentTime = TimeUtil.GetTime();

                // Create initial ceremony state
                var ceremony = new MPCCeremonyState
                {
                    CeremonyId = ceremonyId,
                    OwnerAddress = ownerAddress,
                    Status = CeremonyStatus.Initiated,
                    InitiatedTimestamp = currentTime,
                    RequiredThreshold = FrostDkgAttestation.CreationThresholdPercent(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight, isS3C: forcePublic ? false : Globals.UseS3C),
                    ProgressPercentage = 0,
                    CurrentRound = 0,
                    // S3C §7.1: global config sets the default; companion creation forces public.
                    IsS3C = forcePublic ? false : Globals.UseS3C,
                    PriorityFee = priorityFee
                };

                // Store in memory
                if (!_ceremonies.TryAdd(ceremonyId, ceremony))
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to create ceremony" });
                }

                // Start background ceremony process
                _ = Task.Run(async () => await ExecuteMPCCeremony(ceremonyId));

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "MPC ceremony initiated successfully. Use GetCeremonyStatus to check progress.",
                    CeremonyId = ceremonyId,
                    Status = ceremony.Status.ToString(),
                    InitiatedTimestamp = currentTime
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get the status of an ongoing or completed MPC ceremony
        /// </summary>
        /// <param name="ceremonyId">Ceremony ID from InitiateMPCCeremony</param>
        /// <returns>Ceremony status and results if completed</returns>
        [HttpGet("GetCeremonyStatus/{ceremonyId}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetCeremonyStatus(string ceremonyId)
        {
            try
            {
                if (string.IsNullOrEmpty(ceremonyId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony ID cannot be null" });

                if (!_ceremonies.TryGetValue(ceremonyId, out var ceremony))
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony not found" });
                }

                var response = new
                {
                    Success = true,
                    Message = "Ceremony status retrieved",
                    CeremonyId = ceremony.CeremonyId,
                    Status = ceremony.Status.ToString(),
                    OwnerAddress = ceremony.OwnerAddress,
                    ProgressPercentage = ceremony.ProgressPercentage,
                    CurrentRound = ceremony.CurrentRound,
                    InitiatedTimestamp = ceremony.InitiatedTimestamp,
                    CompletedTimestamp = ceremony.CompletedTimestamp,
                    ErrorMessage = ceremony.ErrorMessage,
                    // It failed for want of places: the priority fee that would have won them, for its owner to decide on. Null otherwise.
                    PriorityFeeThatWins = ceremony.PriorityFeeThatWins,
                    // It has asked no validator yet: this node runs a few creations at once, and the others wait their turn.
                    WaitsItsTurn = ceremony.WaitsItsTurn,
                    // Only include results if completed
                    // NEW-26 (follow-up): the deposit address is served by GetMPCDepositAddress once the contract is on chain;
                    // BTC sent to it before then has no contract (and no withdrawal path) if the contract is refused.
                    DepositAddress = (string?)null,
                    FrostGroupPublicKey = ceremony.Status == CeremonyStatus.Completed ? ceremony.FrostGroupPublicKey : null,
                    DKGProof = ceremony.Status == CeremonyStatus.Completed ? ceremony.DKGProof : null,
                    ValidatorCount = ceremony.ValidatorSnapshot?.Count ?? 0,
                    RequiredThreshold = ceremony.RequiredThreshold,
                    ProofBlockHeight = ceremony.ProofBlockHeight,
                    // The contract UID to create the contract with: the ceremony id unless the ceremony was rerun after
                    // dropping validators that failed it (each run is attested under its own UID).
                    ContractUID = ceremony.Status == CeremonyStatus.Completed ? ceremony.EffectiveContractUID : null,
                    DroppedValidators = ceremony.ExcludedValidators
                };

                return JsonConvert.SerializeObject(response);
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Cancel an active MPC ceremony. Only the original owner can cancel.
        /// </summary>
        /// <param name="ceremonyId">Ceremony ID to cancel</param>
        /// <param name="ownerAddress">Owner address that initiated the ceremony</param>
        /// <returns>Cancellation result</returns>
        [HttpPost("CancelCeremony/{ceremonyId}/{ownerAddress}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> CancelCeremony(string ceremonyId, string ownerAddress)
        {
            try
            {
                if (string.IsNullOrEmpty(ceremonyId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony ID cannot be null" });

                if (string.IsNullOrEmpty(ownerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner address cannot be null" });

                if (!_ceremonies.TryGetValue(ceremonyId, out var ceremony))
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony not found" });
                }

                if (ceremony.OwnerAddress != ownerAddress)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Only the ceremony owner can cancel it" });
                }

                if (IsCeremonyTerminal(ceremony.Status))
                {
                    // Already terminal — just remove it
                    RemoveCeremony(ceremonyId);
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = $"Ceremony was already in terminal state ({ceremony.Status}). Removed from memory."
                    });
                }

                // Mark as failed (cancelled)
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = "Ceremony cancelled by owner";
                ceremony.CompletedTimestamp = TimeUtil.GetTime();

                // Remove immediately since owner explicitly cancelled
                RemoveCeremony(ceremonyId);

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Ceremony cancelled and removed successfully",
                    CeremonyId = ceremonyId,
                    PreviousStatus = ceremony.Status.ToString()
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Background task that executes the MPC (FROST DKG) ceremony.
        /// Unified MPC: Any VFX wallet owner can coordinate directly — no delegation needed.
        /// </summary>
        /// <summary>
        /// S3C §11: pre-flight status — per configured validator, whether it is registered+active+
        /// IsS3C on-chain, reachable on the FROST port, and whether its config IP differs from the
        /// on-chain IP (informational; config wins). Operators confirm all-green before minting.
        /// </summary>
        [HttpGet("GetS3CStatus")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetS3CStatus()
        {
            try
            {
                var validators = await Services.S3CService.ValidatePoolStatus();
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Enabled = Globals.UseS3C,
                    ConfigInvalid = Globals.S3CConfigInvalid,
                    IsS3CValidator = Globals.IsS3CValidator,
                    Validators = validators.Select(v => new
                    {
                        v.IPAddress,
                        v.ValidatorAddress,
                        v.RegisteredOnChain,
                        v.Reachable,
                        v.ConfigIPMismatch
                    })
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// S3C §12: one-click auto-bridge — S3C vBTC → public companion → Base. Returns immediately
        /// with the gas address + ETH balance so the user funds gas during the BTC-withdrawal window.
        /// In-memory/best-effort: must run on the node that owns (or will create) the companion.
        /// Creating the companion may cost the requester a vault creation's priority fee (InitiateMPCCeremony).
        /// </summary>
        [HttpPost("StartS3CAutoBridge")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> StartS3CAutoBridge([FromBody] S3CAutoBridgePayload payload)
        {
            try
            {
                if (payload == null || string.IsNullOrEmpty(payload.S3CContractUID) ||
                    string.IsNullOrEmpty(payload.RequesterAddress) || string.IsNullOrEmpty(payload.EvmDestination) ||
                    payload.Amount <= 0M)
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = "S3CContractUID, RequesterAddress, EvmDestination, and a positive Amount are required." }));
                if (payload.PriorityFee is { } chosenFee && VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.ChoiceRefusal(chosenFee) is { } feeRefusal)
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = feeRefusal }));

                var state = Services.S3CAutoBridgeService.StartAutoBridge(
                    payload.S3CContractUID, payload.RequesterAddress, payload.Amount, payload.EvmDestination, payload.PriorityFee);

                return Task.FromResult(JsonConvert.SerializeObject(new
                {
                    Success = true,
                    state.OrchestrationId,
                    state.PublicScUID,
                    state.PublicDepositAddress,
                    state.BaseGasAddress,
                    state.BaseGasEthBalance,
                    Status = state.Status.ToString()
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// S3C §12: status of an in-memory auto-bridge orchestration (nothing is persisted, so this
        /// is the only way to track progress). Returns the current state + amounts + lock id + error.
        /// </summary>
        [HttpGet("GetS3CAutoBridgeStatus/{orchestrationId}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public string GetS3CAutoBridgeStatus(string orchestrationId)
        {
            var s = Services.S3CAutoBridgeService.GetStatus(orchestrationId);
            if (s == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Orchestration not found (it may have been lost on restart — finish via the manual path)." });

            return JsonConvert.SerializeObject(new
            {
                Success = true,
                s.OrchestrationId,
                Status = s.Status.ToString(),
                s.PublicScUID,
                s.PublicDepositAddress,
                s.BaseGasAddress,
                s.BaseGasEthBalance,
                s.RequestedAmount,
                s.ArrivedAmount,
                s.LockId,
                s.Error
            });
        }

        private async Task ExecuteMPCCeremony(string ceremonyId)
        {
            try
            {
                if (!_ceremonies.TryGetValue(ceremonyId, out var ceremony))
                    return;

                // Unified path: always coordinate locally (owner signs with AddressSignature)
                await ExecuteMPCCeremonyLocally(ceremonyId, ceremony);
            }
            catch (Exception ex)
            {
                if (_ceremonies.TryGetValue(ceremonyId, out var ceremony))
                {
                    ceremony.Status = CeremonyStatus.Failed;
                    ceremony.ErrorMessage = ex.Message;
                    ceremony.CompletedTimestamp = TimeUtil.GetTime();
                }
            }
        }

        /// <summary>
        /// Execute MPC ceremony locally (validator node path)
        /// </summary>
        private async Task ExecuteMPCCeremonyLocally(string ceremonyId, MPCCeremonyState ceremony)
        {
            using var turn = await ItsTurn(ceremony);
            if (turn == null) return;

            // Update status: Validating validators
            ceremony.Status = CeremonyStatus.ValidatingValidators;
            ceremony.ProgressPercentage = 5;

            // Get candidate validators. S3C §7.1: route on the ceremony's pool, not global state.
            // S3C ceremony → the configured private pool (all-or-nothing); public → S3C-excluded.
            List<VerifiedXCore.Bitcoin.Models.VBTCValidator> allValidators;
            try
            {
                allValidators = ceremony.IsS3C
                    ? Services.S3CService.GetValidatorsForCeremony()
                    : VerifiedXCore.Services.ValidatorBond.CeremonyEligible(Services.VBTCValidatorRegistry.GetPublicValidators(), (Globals.LastBlock?.Height ?? 0) + 1); // NEW-26 (follow-up): funded only
            }
            catch (Exception s3cEx)
            {
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = s3cEx.Message;
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
                return;
            }

            if (allValidators == null || !allValidators.Any())
            {
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = "No active validators available for vBTC V2 contract creation.";
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
                return;
            }

            LogUtility.Log($"[MPC Ceremony] Found {allValidators.Count} registered validators. Probing FROST port reachability...",
                "VBTCController.ExecuteMPCCeremonyLocally");

            // Probe which validators are actually reachable on the FROST port
            var activeValidators = await Services.FrostMPCService.ProbeValidatorReachability(allValidators);

            if (activeValidators.Count < 3) // FROST minimum: need at least 3 for threshold signing
            {
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = $"Insufficient reachable validators for DKG ceremony. " +
                    $"Only {activeValidators.Count} of {allValidators.Count} registered validators are online on FROST port " +
                    $"(minimum 3 required).";
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
                LogUtility.Log($"[MPC Ceremony] {ceremony.ErrorMessage}", "VBTCController.ExecuteMPCCeremonyLocally");
                return;
            }

            // NEW-26 (follow-up): refuse up front when too few validators are reachable to attest the contract.
            var shortfall = FrostDkgAttestation.PreCeremonyShortfall(activeValidators.Count, ceremony.IsS3C, allValidators.Count);
            if (shortfall != null)
            {
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = shortfall;
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
                return;
            }

            LogUtility.Log($"[MPC Ceremony] Starting DKG with {activeValidators.Count} reachable validators " +
                $"(out of {allValidators.Count} registered).", "VBTCController.ExecuteMPCCeremonyLocally");

            ceremony.ProgressPercentage = 15;

            // Execute FROST DKG Ceremony via FrostMPCService with progress callback
            ceremony.Status = CeremonyStatus.Round1InProgress;

            // Failing participants are dropped and the ceremony rerun while the rest still meet the NEW-26 participation rule.
            var dkgRun = await Services.FrostMPCService.CoordinateDKGCeremony(
                ceremonyId,
                ceremony.OwnerAddress,
                activeValidators,
                ceremony.RequiredThreshold,
                (round, percentage) =>
                {
                    ceremony.CurrentRound = round;
                    ceremony.LastProgressTimestamp = TimeUtil.GetTime();
                    ceremony.ProgressPercentage = percentage;

                    if (round == 1 && ceremony.Status != CeremonyStatus.Round1InProgress)
                        ceremony.Status = CeremonyStatus.Round1InProgress;
                    else if (round == 2 && ceremony.Status != CeremonyStatus.Round2InProgress)
                        ceremony.Status = CeremonyStatus.Round2InProgress;
                    else if (round == 3 && ceremony.Status != CeremonyStatus.Round3InProgress)
                        ceremony.Status = CeremonyStatus.Round3InProgress;
                },
                participantShortfall: n => FrostDkgAttestation.PreCeremonyShortfall(n, ceremony.IsS3C, allValidators.Count),
                stillWanted: () => StillHeld(ceremonyId, ceremony),
                priorityFee: ceremony.PriorityFee
            );
            ceremony.ExcludedValidators = dkgRun.Excluded.Count > 0 ? dkgRun.Excluded : null;
            ceremony.PriorityFeeThatWins = dkgRun.PriorityFeeThatWins;

            var dkgResult = dkgRun.Result;
            if (dkgResult == null)
            {
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = "FROST DKG ceremony failed: " + (dkgRun.Error ?? "unable to generate Taproot address");
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
                return;
            }

            // Snapshot only the validators that actually participated (responded with shares)
            ceremony.ValidatorSnapshot = dkgResult.ParticipantAddresses;
            LogUtility.Log($"[MPC Ceremony] Validator snapshot built from {dkgResult.ParticipantAddresses.Count} actual respondents " +
                $"(out of {activeValidators.Count} candidates).", "VBTCController.ExecuteMPCCeremonyLocally");

            // NEW-26 (follow-up): a finished ceremony whose contract consensus would refuse must not expose a deposit address.
            var resultError = FrostDkgAttestation.CeremonyResultError(dkgRun.ContractUID!, dkgResult.GroupPublicKey, dkgResult.TaprootAddress, dkgResult.DKGProof, dkgResult.ParticipantAddresses, ceremony.IsS3C, ceremony.OwnerAddress);
            if (resultError != null)
            {
                ceremony.Status = CeremonyStatus.Failed;
                ceremony.ErrorMessage = "The key ceremony finished, but its contract would be refused: " + resultError;
                ceremony.CompletedTimestamp = TimeUtil.GetTime();
                return;
            }

            // DKG ceremony completed successfully
            ceremony.ContractUID = dkgRun.ContractUID;
            ceremony.DepositAddress = dkgResult.TaprootAddress;
            ceremony.FrostGroupPublicKey = dkgResult.GroupPublicKey;
            ceremony.DKGProof = dkgResult.DKGProof;
            ceremony.ProofBlockHeight = Globals.LastBlock.Height;

            ceremony.Status = CeremonyStatus.Completed;
            ceremony.ProgressPercentage = 100;
            ceremony.CompletedTimestamp = TimeUtil.GetTime();
        }

        #endregion

        #region Contract Creation

        /// <summary>
        /// Create a new vBTC V2 contract with MPC-generated deposit address
        /// IMPORTANT: You must first call InitiateMPCCeremony and wait for it to complete,
        /// then pass the CeremonyId to this method
        /// </summary>
        /// <param name="payload">Contract creation payload (must include CeremonyId)</param>
        /// <returns>Contract creation result with smart contract UID</returns>
        [HttpPost("CreateVBTCContract")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> CreateVBTCContract([FromBody] VBTCContractPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (LedgerIntegrityRules.LinkedContractRefusal(payload.LinkedContractUID) is { } linkRefusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = linkRefusal });

                // Check if CeremonyId is provided
                if (string.IsNullOrEmpty(payload.CeremonyId))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "CeremonyId is required. Please call InitiateMPCCeremony first and wait for it to complete, then pass the CeremonyId to this method."
                    });
                }

                // Retrieve ceremony from memory
                if (!_ceremonies.TryGetValue(payload.CeremonyId, out var ceremony))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "Ceremony not found. Please initiate a new ceremony with InitiateMPCCeremony."
                    });
                }

                // Validate ceremony is completed
                if (ceremony.Status != CeremonyStatus.Completed)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = $"Ceremony is not complete. Current status: {ceremony.Status}. Use GetCeremonyStatus to check progress.",
                        CeremonyId = payload.CeremonyId,
                        Status = ceremony.Status.ToString(),
                        ProgressPercentage = ceremony.ProgressPercentage
                    });
                }

                // Validate owner address matches ceremony
                if (ceremony.OwnerAddress != payload.OwnerAddress)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "Owner address does not match the ceremony owner address."
                    });
                }

                // NEW-26: the contract UID is the one the validators attested (the ceremony id, unless the ceremony was rerun).
                var scUID = ceremony.EffectiveContractUID;

                // Use ceremony results
                string depositAddress = ceremony.DepositAddress!;
                string frostGroupPublicKey = ceremony.FrostGroupPublicKey!;
                string dkgProof = ceremony.DKGProof!;
                var validatorSnapshot = ceremony.ValidatorSnapshot;

                // CRITICAL FIX: When the ceremony was delegated to a remote validator,
                // the remote validator generated its own ceremony ID which was used for the
                // actual DKG ceremony. Validators stored their FROST key packages under that
                // remote ceremony ID. We must use it here so that signing can find the keys.
                var effectiveCeremonyId = ceremony.IsRemote && !string.IsNullOrEmpty(ceremony.RemoteCeremonyId)
                    ? ceremony.RemoteCeremonyId
                    : ceremony.EffectiveContractUID;

                if (effectiveCeremonyId != payload.CeremonyId)
                {
                    LogUtility.Log($"[FROST MPC] Contract UID differs from the ceremony id (remote or rerun ceremony). Ceremony: {payload.CeremonyId}, contract (validators use): {effectiveCeremonyId}",
                        "VBTCController.CreateVBTCContract");
                }

                // Create TokenizationV2Feature
                var tokenizationV2Feature = new TokenizationV2Feature
                {
                    AssetName = payload.Name,
                    AssetTicker = payload.Ticker ?? "vBTC",
                    DepositAddress = depositAddress,
                    Version = 2,
                    ValidatorAddressesSnapshot = validatorSnapshot,
                    FrostGroupPublicKey = frostGroupPublicKey,
                    RequiredThreshold = 51, // 51% initially
                    DKGProof = dkgProof,
                    ProofBlockHeight = Globals.LastBlock.Height,
                    CeremonyId = effectiveCeremonyId,
                    ImageBase = Globals.VBTCDefaultAssetOnly ? "default" : payload.ImageBase,
                    // S3C §5.4/§7.1: persist the ceremony's pool choice + optional companion link
                    // into the contract so it survives to every node via the state-trei seam.
                    IsS3C = ceremony.IsS3C,
                    LinkedContractUID = payload.LinkedContractUID
                };

                // Create smart contract
                var scMain = new SmartContractMain
                {
                    SmartContractUID = scUID,
                    Name = payload.Name,
                    Description = payload.Description ?? "vBTC V2 Token - MPC-based Tokenized Bitcoin",
                    MinterAddress = payload.OwnerAddress,
                    MinterName = payload.OwnerAddress,
                    IsPublic = true,
                    SCVersion = Globals.SCVersion,
                    IsMinter = true,
                    IsPublished = false,
                    IsToken = false,
                    Id = 0,
                    SmartContractAsset = new SmartContractAsset
                    {
                        Name = "vbtc_v2_token",
                        Location = "default",
                        AssetAuthorName = payload.OwnerAddress,
                        FileSize = 0
                    },
                    Features = new List<SmartContractFeatures>
                    {
                        new SmartContractFeatures
                        {
                            FeatureName = FeatureName.TokenizationV2,
                            FeatureFeatures = tokenizationV2Feature
                        }
                    }
                };

                // Write smart contract (uses TokenizationV2SourceGenerator)
                var result = await SmartContractWriterService.WriteSmartContract(scMain);
                if (string.IsNullOrWhiteSpace(result.Item1))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "Failed to generate smart contract code"
                    });
                }

                // Save smart contract to databases
                SmartContractMain.SmartContractData.SaveSmartContract(result.Item2, result.Item1);
                await VBTCContractV2.SaveSmartContract(result.Item2, result.Item1, payload.OwnerAddress);

                // Create and broadcast mint transaction
                string? notSent = null;
                var scTx = await SmartContractService.MintSmartContractTx(result.Item2, TransactionType.VBTC_V2_CONTRACT_CREATE, onNotSent: why => notSent = why);
                if (scTx == null)
                {
                    // NEW-26 (follow-up): the contract was refused; drop the local records saved above so no deposit
                    // address for a contract that does not exist is kept or served.
                    try { VBTCContractV2.DeleteContract(scUID); SmartContractMain.SmartContractData.DeleteSmartContract(scUID); } catch { }
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = notSent ?? "Failed to create or broadcast smart contract transaction"
                    });
                }

                // Mark contract as published in the tokenized bitcoin database
                await TokenizedBitcoin.SetTokenContractIsPublished(scUID);

                if (Globals.VBTCDefaultAssetOnly)
                    await NFTAssetFileUtility.AssociateDefaultVBTCLogo(scUID);

                RecordCreationTx(scUID, scTx.Hash, scTx.Timestamp); // NEW-26 (follow-up)

                // Ceremony results consumed — remove from memory immediately to free space
                RemoveCeremony(payload.CeremonyId);

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "vBTC V2 contract created and published to blockchain successfully",
                    SmartContractUID = scUID,
                    TransactionHash = scTx.Hash,
                    CeremonyId = payload.CeremonyId,
                    DepositAddress = depositAddress,
                    DepositAddressConfirmed = false, // NEW-26 (follow-up): do not deposit until GetMPCDepositAddress returns it (contract on chain)
                    FrostGroupPublicKey = frostGroupPublicKey,
                    DKGProof = dkgProof,
                    ValidatorCount = validatorSnapshot.Count,
                    ProofBlockHeight = ceremony.ProofBlockHeight,
                    RequiredThreshold = 51
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// NEW-26 (follow-up): stores the creation transaction on the local contract record (see VBTCContractV2.CreateTxTimestamp).
        /// </summary>
        private static void RecordCreationTx(string scUID, string txHash, long txTimestamp)
        {
            try
            {
                var rec = VBTCContractV2.GetContract(scUID);
                if (rec == null) return;
                rec.CreateTxHash = txHash;
                rec.CreateTxTimestamp = txTimestamp;
                VBTCContractV2.UpdateContract(rec);
            }
            catch { }
        }

        /// <summary>
        /// Get MPC-generated deposit address for a vBTC V2 contract
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="expectedOwner">Optional: the owner the vault must have; the address is refused if it has another.</param>
        /// <returns>Deposit address and MPC public key data</returns>
        [HttpGet("GetMPCDepositAddress/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetMPCDepositAddress(string scUID, string? expectedOwner = null)
        {
            try
            {
                if (string.IsNullOrEmpty(scUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract UID is required" });

                // The deposit address is read from the contract on chain, so any node can serve it (the local VBTCContractV2
                // record exists only on the owner's node). NEW-26 (follow-up): only a contract that is on chain has a usable
                // deposit address - until its creation is confirmed, BTC sent there would have no contract and no withdrawal path.
                var vault = Services.VBTCChainView.GetVault(scUID);
                if (vault == null)
                {
                    var pendingLocal = VBTCContractV2.GetContract(scUID);
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = pendingLocal != null
                            ? "The contract is not confirmed on chain yet. Do not deposit until it is; try again after its creation transaction is in a block."
                            : "vBTC V2 contract not found for the given scUID"
                    });
                }

                if (string.IsNullOrEmpty(vault.Feature.DepositAddress))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "Contract exists but deposit address has not been generated yet. DKG ceremony may not have completed."
                    });
                }

                // The vault on chain must be the one this node's record of the UID describes: the key it was created with,
                // and, for a vault this wallet created itself, its owner (a holder's record names the minter, and the vault
                // may have changed hands since). A caller may also name the owner it expects. Otherwise no address is given.
                var localRecord = VBTCContractV2.GetContract(scUID);
                var notThisWalletsVault = localRecord != null
                    && ((!string.IsNullOrEmpty(localRecord.FrostGroupPublicKey) && !string.Equals(vault.Feature.FrostGroupPublicKey, localRecord.FrostGroupPublicKey, StringComparison.OrdinalIgnoreCase))
                        || (localRecord.CreateTxHash != null && !Services.VBTCChainView.IsVaultOf(vault, localRecord)));
                var notExpectedOwner = !string.IsNullOrEmpty(expectedOwner) && !string.Equals(vault.OwnerAddress, expectedOwner, StringComparison.Ordinal);
                if (notThisWalletsVault || notExpectedOwner)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        NotTheExpectedVault = true,
                        Message = notThisWalletsVault
                            ? "DO NOT DEPOSIT: the vault on chain under this UID does not match this node's record of it (its owner or its key differs)."
                            : "DO NOT DEPOSIT: the vault on chain under this UID has a different owner than expected.",
                        SmartContractUID = scUID,
                        OwnerAddress = vault.OwnerAddress
                    });
                }

                // From Globals.UnsweptResponseHeight a vault whose current key a departed holder still has a share of, long after
                // its exit, is not offered for deposits: its key is being replaced first, and what still arrives is swept with the rest.
                if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.HeldPastExit((Globals.LastBlock?.Height ?? 0) + 1, onlyVault: scUID)
                        .FirstOrDefault(k => !k.Retired) is { } pastExit)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        KeyHeldPastExit = true,
                        Message = $"DO NOT DEPOSIT: a holder of this vault's key ({pastExit.Holder}) left at block {pastExit.HolderExitHeight} and the key is not replaced yet. Ask again once its new key is in place.",
                        SmartContractUID = scUID,
                    });
                }

                // Bitcoin sent to a frozen vault is never credited; a caller about to deposit must be told.
                var depositKind = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(scUID);
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = depositKind.Frozen == true
                        ? "Deposit address retrieved. DO NOT DEPOSIT: this vault is frozen and Bitcoin sent to it is not credited."
                        : depositKind.Legacy ? "Deposit address retrieved. This vault was created before Bitcoin attestation; see Note." : "Deposit address retrieved",
                    SmartContractUID = scUID,
                    Attested = depositKind.Attested,
                    Legacy = depositKind.Legacy,
                    Frozen = depositKind.Frozen,
                    depositKind.CustodyModel,
                    Note = depositKind.Note,
                    // A watched vault moved to a new key (plan 8.8) is deposited to at its current key's address.
                    DepositAddress = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(scUID)?.DepositAddress ?? vault.Feature.DepositAddress,
                    FrostGroupPublicKey = (VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(scUID) is { } currentKey
                        ? VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.GroupKey(currentKey) : vault.Feature.FrostGroupPublicKey) ?? string.Empty,
                    RequiredThreshold = vault.Feature.RequiredThreshold,
                    DKGProof = vault.Feature.DKGProof ?? string.Empty,
                    // Who the vault belongs to, and whether this answer compared it: true only when the caller named the
                    // owner it expects or this wallet created a vault under the UID (a holder's record checks only the key).
                    // A caller depositing for a given owner compares OwnerAddress when it is false.
                    OwnerAddress = vault.OwnerAddress,
                    OwnerChecked = !string.IsNullOrEmpty(expectedOwner) || localRecord?.CreateTxHash != null
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Create a new vBTC V2 contract with pre-signed external request (Raw format)
        /// SECURITY: Includes signature verification, timestamp validation, and replay attack prevention
        /// IMPORTANT: You must first call InitiateMPCCeremony and wait for it to complete
        /// </summary>
        /// <param name="payload">Raw contract creation request with signature and unique ID</param>
        /// <returns>Contract creation result with smart contract UID</returns>
        [HttpPost("CreateVBTCContractRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> CreateVBTCContractRaw([FromBody] VBTCContractRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (LedgerIntegrityRules.LinkedContractRefusal(payload.LinkedContractUID) is { } linkRefusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = linkRefusal });

                // 1. Validate required fields
                if (string.IsNullOrEmpty(payload.OwnerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner address cannot be null" });

                if (string.IsNullOrEmpty(payload.Name))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Contract name cannot be null" });

                if (string.IsNullOrEmpty(payload.CeremonyId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony ID cannot be null" });

                if (string.IsNullOrEmpty(payload.UniqueId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Unique ID cannot be null" });

                if (string.IsNullOrEmpty(payload.OwnerSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner signature cannot be null" });

                // 2. Timestamp validation (reject if older than 5 minutes)
                var currentTime = TimeUtil.GetTime();
                var timeDifference = Math.Abs(currentTime - payload.Timestamp);
                if (timeDifference > 300) // 5 minutes = 300 seconds
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Request timestamp is too old. Difference: {timeDifference} seconds (max 300)" });
                }

                // 3. Verify owner signature
                var signatureData = $"{payload.OwnerAddress}{payload.Name}{payload.Description}{payload.Ticker}{payload.CeremonyId}{payload.Timestamp}{payload.UniqueId}";
                var isValidSignature = SignatureService.VerifySignature(payload.OwnerAddress, signatureData, payload.OwnerSignature);
                if (!isValidSignature)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid owner signature" });
                }

                // 5. Retrieve ceremony from memory
                if (!_ceremonies.TryGetValue(payload.CeremonyId, out var ceremony))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "Ceremony not found. Please initiate a new ceremony with InitiateMPCCeremony."
                    });
                }

                // 6. Validate ceremony is completed
                if (ceremony.Status != CeremonyStatus.Completed)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = $"Ceremony is not complete. Current status: {ceremony.Status}. Use GetCeremonyStatus to check progress.",
                        CeremonyId = payload.CeremonyId,
                        Status = ceremony.Status.ToString(),
                        ProgressPercentage = ceremony.ProgressPercentage
                    });
                }

                // 7. Validate owner address matches ceremony
                if (ceremony.OwnerAddress != payload.OwnerAddress)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "Owner address does not match the ceremony owner address."
                    });
                }

                // NEW-26: the contract UID is the one the validators attested (the ceremony id, unless the ceremony was rerun).
                var scUID = ceremony.EffectiveContractUID;

                // Use ceremony results
                string depositAddress = ceremony.DepositAddress!;
                string frostGroupPublicKey = ceremony.FrostGroupPublicKey!;
                string dkgProof = ceremony.DKGProof!;
                var validatorSnapshot = ceremony.ValidatorSnapshot;

                // CRITICAL FIX: Same as CreateVBTCContract — use the remote ceremony ID
                // when the ceremony was delegated, so validators can find their FROST keys.
                var effectiveCeremonyId = ceremony.IsRemote && !string.IsNullOrEmpty(ceremony.RemoteCeremonyId)
                    ? ceremony.RemoteCeremonyId
                    : ceremony.EffectiveContractUID;

                if (effectiveCeremonyId != payload.CeremonyId)
                {
                    LogUtility.Log($"[FROST MPC] Raw contract UID differs from the ceremony id (remote or rerun ceremony). Ceremony: {payload.CeremonyId}, contract (validators use): {effectiveCeremonyId}",
                        "VBTCController.CreateVBTCContractRaw");
                }

                // Create TokenizationV2Feature
                var tokenizationV2Feature = new TokenizationV2Feature
                {
                    AssetName = payload.Name,
                    AssetTicker = payload.Ticker ?? "vBTC",
                    DepositAddress = depositAddress,
                    Version = 2,
                    ValidatorAddressesSnapshot = validatorSnapshot,
                    FrostGroupPublicKey = frostGroupPublicKey,
                    RequiredThreshold = 51, // 51% initially
                    DKGProof = dkgProof,
                    ProofBlockHeight = Globals.LastBlock.Height,
                    CeremonyId = effectiveCeremonyId,
                    ImageBase = Globals.VBTCDefaultAssetOnly ? "default" : payload.ImageBase,
                    // S3C §5.4/§7.1: persist the ceremony's pool choice + optional companion link
                    // into the contract so it survives to every node via the state-trei seam.
                    IsS3C = ceremony.IsS3C,
                    LinkedContractUID = payload.LinkedContractUID
                };

                // Create smart contract
                var scMain = new SmartContractMain
                {
                    SmartContractUID = scUID,
                    Name = payload.Name,
                    Description = payload.Description,
                    MinterAddress = payload.OwnerAddress,
                    MinterName = payload.OwnerAddress, // Can be customized
                    SmartContractAsset = new SmartContractAsset
                    {
                        Name = "vbtc_v2_token",
                        Location = "default",
                        AssetAuthorName = payload.OwnerAddress,
                        FileSize = 0
                    },
                    Features = new List<SmartContractFeatures>
                    {
                        new SmartContractFeatures
                        {
                            FeatureName = FeatureName.TokenizationV2,
                            FeatureFeatures = tokenizationV2Feature
                        }
                    }
                };

                // Write smart contract (uses TokenizationV2SourceGenerator)
                var result = await SmartContractWriterService.WriteSmartContract(scMain);
                if (string.IsNullOrWhiteSpace(result.Item1))
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to generate smart contract code" });
                }

                // Save smart contract to databases
                SmartContractMain.SmartContractData.SaveSmartContract(result.Item2, result.Item1);
                await VBTCContractV2.SaveSmartContract(result.Item2, result.Item1, payload.OwnerAddress);

                // Create and broadcast mint transaction
                string? notSent = null;
                var scTx = await SmartContractService.MintSmartContractTx(result.Item2, TransactionType.VBTC_V2_CONTRACT_CREATE, onNotSent: why => notSent = why);
                if (scTx == null)
                {
                    // NEW-26 (follow-up): the contract was refused; drop the local records saved above so no deposit
                    // address for a contract that does not exist is kept or served.
                    try { VBTCContractV2.DeleteContract(scUID); SmartContractMain.SmartContractData.DeleteSmartContract(scUID); } catch { }
                    return JsonConvert.SerializeObject(new { Success = false, Message = notSent ?? "Failed to create or broadcast smart contract transaction" });
                }

                if (Globals.VBTCDefaultAssetOnly)
                    await NFTAssetFileUtility.AssociateDefaultVBTCLogo(scUID);

                RecordCreationTx(scUID, scTx.Hash, scTx.Timestamp); // NEW-26 (follow-up)

                // Ceremony results consumed — remove from memory immediately to free space
                RemoveCeremony(payload.CeremonyId);

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "vBTC V2 contract created and published to blockchain successfully via raw request",
                    SmartContractUID = scUID,
                    TransactionHash = scTx.Hash,
                    CeremonyId = payload.CeremonyId,
                    DepositAddress = depositAddress,
                    DepositAddressConfirmed = false, // NEW-26 (follow-up): do not deposit until GetMPCDepositAddress returns it (contract on chain)
                    DKGProof = dkgProof,
                    ValidatorCount = validatorSnapshot.Count,
                    ProofBlockHeight = ceremony.ProofBlockHeight,
                    UniqueId = payload.UniqueId,
                    Timestamp = currentTime
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Transfer Operations

        /// <summary>
        /// Transfer vBTC V2 tokens from one address to another
        /// </summary>
        /// <param name="payload">Transfer details</param>
        /// <returns>Transaction hash if successful</returns>
        [HttpPost("TransferVBTC")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> TransferVBTC([FromBody] VBTCTransferPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.FromAddress) || 
                    string.IsNullOrEmpty(payload.ToAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                if (payload.Amount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                // Call service to create and broadcast transaction
                var result = await Services.VBTCService.TransferVBTC(
                    payload.SmartContractUID,
                    payload.FromAddress,
                    payload.ToAddress,
                    payload.Amount
                );

                if (result.Item1)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = "vBTC V2 transfer transaction created and broadcast successfully",
                        TransactionHash = result.Item2,
                        From = payload.FromAddress,
                        To = payload.ToAddress,
                        Amount = payload.Amount,
                        SmartContractUID = payload.SmartContractUID
                    });
                }
                else
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = result.Item2 });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Send a total vBTC V2 amount to one recipient, auto-allocated across every contract the
        /// sender holds spendable balance on, as a single transaction (one nonce, one fee).
        /// Reserve (xRBX) senders are not supported — send per-contract instead.
        /// </summary>
        /// <param name="payload">Multi-transfer details</param>
        /// <returns>Transaction hash and per-contract allocations if successful</returns>
        [HttpPost("TransferVBTCMulti")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> TransferVBTCMulti([FromBody] VBTCTransferMultiPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.FromAddress) || string.IsNullOrEmpty(payload.ToAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                if (payload.TotalAmount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                var result = await Services.VBTCService.TransferVBTCMulti(
                    payload.FromAddress,
                    payload.ToAddress,
                    payload.TotalAmount
                );

                if (result.Success)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = "vBTC V2 multi-contract transfer transaction created and broadcast successfully",
                        TransactionHash = result.Result,
                        From = payload.FromAddress,
                        To = payload.ToAddress,
                        TotalAmount = payload.TotalAmount,
                        Allocations = result.Allocations?.Select(a => new { SmartContractUID = a.SCUID, a.Amount })
                    });
                }

                return JsonConvert.SerializeObject(new { Success = false, Message = result.Result });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Transfer ownership of vBTC V2 contract to another address
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="toAddress">New owner address</param>
        /// <returns>Transaction hash if successful</returns>
        [HttpGet("TransferOwnership/{scUID}/{toAddress}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> TransferOwnership(string scUID, string toAddress)
        {
            return await Services.VBTCService.TransferOwnership(scUID, toAddress);
        }

        /// <summary>
        /// Get vBTC V2 ownership transfer TX data for raw transaction building (web wallet).
        /// This is the vBTC equivalent of TXV1Controller.GetNFTTransferData.
        /// 
        /// Web wallet flow:
        ///   Step 1: GET /txapi/txV1/CreateBeaconUploadRequest/{scUID}/{toAddress}/{signature} → { Locator }
        ///           (Skippable while Globals.VBTCDefaultAssetOnly is true — pass "NA" as the locator;
        ///            beacons are stepped over and the TX is emitted with Locators/MD5List = "NA".)
        ///   Step 2: GET /vbtcapi/vbtc/GetVBTCOwnershipTransferData/{scUID}/{toAddress}/{locator} → TX data (this endpoint)
        ///   Step 3: Build raw TX with Type=TKNZ_TX, Amount=0, Data=payload from Step 2
        ///           POST /txapi/txV1/GetRawTxFee → fee
        ///           POST /txapi/txV1/GetTxHash → hash
        ///           Client signs hash
        ///           POST /txapi/txV1/SendRawTransaction → broadcast
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="toAddress">New owner address</param>
        /// <param name="locator">Beacon locator from CreateBeaconUploadRequest</param>
        /// <returns>TX data JSON payload for raw transaction</returns>
        [HttpGet("GetVBTCOwnershipTransferData/{scUID}/{toAddress}/{**locator}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetVBTCOwnershipTransferData(string scUID, string toAddress, string locator)
        {
            try
            {
                toAddress = toAddress.ToAddressNormalize();

                // 1. Load smart contract state
                var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
                if (scStateTrei == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract state not found." });

                // 2. (No local VBTCContractV2 record needed: it exists only on the owner's own node, and everything below
                //    comes from chain state - a web wallet served by another node got "vBTC V2 contract not found".)

                // 3. Generate SC in memory from state data
                var sc = SmartContractMain.ReadStored(scStateTrei);
                if (sc == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to generate smart contract from state data." });

                // 4. Validate TokenizationV2 feature exists
                if (sc.Features == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Contract has no features: {scUID}" });

                var tknzFeature = sc.Features
                    .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                    .Select(x => x.FeatureFeatures)
                    .FirstOrDefault();

                if (tknzFeature == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Contract missing TokenizationV2 feature: {scUID}" });

                // 5. Balance check removed for Raw endpoint — butterfly's pre-activation
                // flow mints a token and immediately transfers ownership before any BTC
                // is deposited. The non-Raw TransferOwnership still has this check.

                // 6. Build TX data payload (same structure as NFT Transfer)
                var newSCInfo = new[]
                {
                    new
                    {
                        Function = "Transfer()",
                        ContractUID = sc.SmartContractUID,
                        ToAddress = toAddress,
                        Data = scStateTrei.ContractData,
                        Locators = Globals.VBTCDefaultAssetOnly ? "NA" : locator,
                        MD5List = Globals.VBTCDefaultAssetOnly ? "NA" : scStateTrei.MD5List
                    }
                };

                var txData = JsonConvert.SerializeObject(newSCInfo);
                return txData;
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Withdrawal Operations

        /// <summary>
        /// Request withdrawal of vBTC to Bitcoin address
        /// </summary>
        /// <param name="payload">Withdrawal request details</param>
        /// <returns>Withdrawal request confirmation</returns>
        [HttpPost("RequestWithdrawal")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> RequestWithdrawal([FromBody] VBTCWithdrawalPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.RequestorAddress) || 
                    string.IsNullOrEmpty(payload.BTCAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                if (payload.Amount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                if (payload.FeeRate <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Fee rate must be greater than zero" });

                // Call service to create and broadcast withdrawal request transaction
                var result = await Services.VBTCService.RequestWithdrawal(
                    payload.SmartContractUID,
                    payload.RequestorAddress,
                    payload.BTCAddress,
                    payload.Amount,
                    payload.FeeRate
                );

                if (result.Item1)
                {
                    var attested = VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(payload.SmartContractUID);
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = attested
                            ? "vBTC V2 withdrawal request created successfully. Nothing more is needed: when it is mined its Bitcoin transaction is fixed by the chain, the vault's signers sign and broadcast it, and it completes when Bitcoin confirms it. Follow it with GetWithdrawalPin."
                            : "vBTC V2 withdrawal request created successfully",
                        RequestHash = result.Item2,
                        SmartContractUID = payload.SmartContractUID,
                        Amount = payload.Amount,
                        Destination = payload.BTCAddress,
                        FeeRate = payload.FeeRate,
                        Status = "Requested",
                        Attested = attested,
                        CompleteWithdrawalNeeded = !attested
                    });
                }
                else
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = result.Item2 });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Request a withdrawal of a TOTAL vBTC amount to one Bitcoin address, auto-allocated
        /// across every contract the requestor holds a balance on. One VFX transaction opens the
        /// whole withdrawal; each allocated contract is then paid out by its own Bitcoin
        /// transaction (see CompleteWithdrawalMulti), so the requestor pays one miner fee per
        /// contract used and the payout can settle partially.
        /// </summary>
        /// <param name="payload">Withdrawal request details. SmartContractUID is not needed and is ignored if sent.</param>
        /// <returns>The request hash plus the per-contract allocation the request opened</returns>
        [HttpPost("RequestWithdrawalMulti")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> RequestWithdrawalMulti([FromBody] VBTCWithdrawalPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.RequestorAddress) || string.IsNullOrEmpty(payload.BTCAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                if (payload.Amount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                if (payload.FeeRate <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Fee rate must be greater than zero" });

                var (success, result, allocations) = await Services.VBTCService.RequestWithdrawalMulti(
                    payload.RequestorAddress,
                    payload.BTCAddress,
                    payload.Amount,
                    payload.FeeRate
                );

                if (!success)
                    return JsonConvert.SerializeObject(new { Success = false, Message = result });

                var attestedContracts = allocations?.Where(a => VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(a.SCUID)).Select(a => a.SCUID).ToList() ?? new List<string>();
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = MultiWithdrawalRequestMessage(allocations?.Count ?? 0, attestedContracts.Count, raw: false),
                    RequestHash = result,
                    TotalAmount = payload.Amount,
                    Destination = payload.BTCAddress,
                    FeeRate = payload.FeeRate,
                    Allocations = allocations,
                    BitcoinTransactions = allocations?.Count ?? 0,
                    Status = "Requested",
                    // Shares on vaults the chain watches are paid by those vaults' signers; CompleteWithdrawalMulti is
                    // needed only for the others (it reports where the watched ones stand).
                    AttestedContracts = attestedContracts
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// What a multi-contract withdrawal request's answer tells its caller: whether one contract covered the amount
        /// (the request then has the single shape) and what is left to do once it is mined. Shares on vaults the chain
        /// watches need nothing more; shares on older vaults are completed, by CompleteWithdrawalMulti on this node or the
        /// raw completion routes for a wallet that signs elsewhere.
        /// </summary>
        internal static string MultiWithdrawalRequestMessage(int contracts, int attested, bool raw)
        {
            var created = raw
                ? "Sign the Hash field and submit via SendRawRequestWithdrawalTx."
                : contracts == 1
                    ? "vBTC V2 withdrawal request created successfully (one contract covers the amount)."
                    : $"vBTC V2 multi-contract withdrawal request created successfully ({contracts} contracts).";
            var follow = "Follow it with GetWithdrawalRequestShares, or GetWithdrawalPin for each contract.";
            if (contracts > 0 && attested == contracts)
                return $"{created} Nothing more is needed once it is mined: each contract's Bitcoin transaction is fixed by the chain, signed by the vault's signers and completed when Bitcoin confirms it. {follow}";
            var complete = raw
                ? "complete them via PrepareCompleteWithdrawalRaw/ExecuteCompleteWithdrawalRaw"
                : "complete them with CompleteWithdrawalMulti";
            return attested == 0
                ? $"{created} Once mined, {complete}. {follow}"
                : $"{created} Once mined, the contracts in AttestedContracts need nothing more; for the others, {complete}. {follow}";
        }

        /// <summary>
        /// Complete every outstanding share of a withdrawal request, and say where each stands. A share on a vault the
        /// chain watches needs nothing: its Bitcoin transaction is fixed by the chain, signed by the vault's signers and
        /// completed when Bitcoin confirms it, so its result is Paid with BTCTxHash, or BeingPaid with the transaction it
        /// waits on in PinnedBTCTransactionHash. A share on an older vault gets one FROST ceremony, one Bitcoin
        /// transaction and one WITHDRAWAL_COMPLETE. Shares are independent: a share that fails leaves the others and can
        /// be retried by calling this again. Success means every share is paid; NothingToDo that none needs a retry.
        /// Works for single-contract requests too (one share).
        /// </summary>
        [HttpPost("CompleteWithdrawalMulti")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> CompleteWithdrawalMulti([FromBody] VBTCWithdrawalCompleteMultiPayload payload)
        {
            try
            {
                if (payload == null || string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "WithdrawalRequestHash is required" });

                var (allSucceeded, results) = await Services.VBTCService.CompleteWithdrawalMulti(payload.WithdrawalRequestHash);

                var paidCount = results.Count(r => r.Success);
                var beingPaid = results.Count(r => r.BeingPaid);
                var refunded = results.Count(r => r.Refunded);
                var failed = results.Count - paidCount - beingPaid - refunded;
                var parts = new List<string> { $"{paidCount}/{results.Count} withdrawal share(s) paid" };
                if (beingPaid > 0) parts.Add($"{beingPaid} being paid by the chain (nothing to do; ask again later)");
                if (refunded > 0) parts.Add($"{refunded} closed and refunded (no Bitcoin was or will be sent for them)");
                if (failed > 0) parts.Add($"{failed} failed; retry to finish them");
                return JsonConvert.SerializeObject(new
                {
                    Success = allSucceeded,
                    Message = allSucceeded ? "All withdrawal shares completed" : string.Join("; ", parts),
                    WithdrawalRequestHash = payload.WithdrawalRequestHash,
                    // Every share paid (as Success). NothingToDo: every share is paid, being paid or closed, so the
                    // caller only waits; false while a share failed and calling again would retry it.
                    AllPaid = allSucceeded,
                    NothingToDo = failed == 0 && results.Count > 0 && results.All(r => r.Success || r.BeingPaid || r.Refunded),
                    Paid = paidCount,
                    BeingPaid = beingPaid,
                    Refunded = refunded,
                    Failed = failed,
                    Results = results
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Complete withdrawal by coordinating FROST MPC signing and broadcasting Bitcoin transaction.
        /// Unified MPC: Any VFX wallet owner can coordinate directly — no delegation needed.
        /// </summary>
        /// <param name="payload">Withdrawal completion details</param>
        /// <returns>Both VFX and Bitcoin transaction hashes if successful</returns>
        [HttpPost("CompleteWithdrawal")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> CompleteWithdrawal([FromBody] VBTCWithdrawalCompletePayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                // A vault the chain watches: its signers pay the withdrawal and Bitcoin completes it. Nothing is signed
                // or recorded from here; the answer says where the withdrawal stands.
                var attestedAnswer = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.CompletionAnswer(payload.SmartContractUID, payload.WithdrawalRequestHash);
                if (attestedAnswer != null)
                    return JsonConvert.SerializeObject(attestedAnswer);

                // Unified path: execute FROST withdrawal locally (owner signs with AddressSignature)
                var result = await Services.VBTCService.CompleteWithdrawal(
                    payload.SmartContractUID,
                    payload.WithdrawalRequestHash
                );

                if (result.Success)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = "vBTC V2 withdrawal completed successfully with FROST signing",
                        VFXTransactionHash = result.VFXTxHash,
                        BTCTransactionHash = result.BTCTxHash,
                        Status = "Pending_BTC",
                        SmartContractUID = payload.SmartContractUID
                    });
                }
                else if (result.ErrorMessage?.StartsWith(Services.VBTCService.AwaitingConfirmationMarker) == true)
                {
                    // Reclaim: the BTC tx is out; the VFX completion follows its first confirmation.
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = result.ErrorMessage,
                        BTCTransactionHash = result.BTCTxHash,
                        Status = "Awaiting_BTC_Confirmation",
                        SmartContractUID = payload.SmartContractUID
                    });
                }
                else
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = result.ErrorMessage,
                        // Retrying cannot help: the wallet should offer cancellation instead of Complete.
                        Unpayable = result.ErrorMessage?.StartsWith(Services.VBTCService.UnpayableWithdrawalMarker) == true
                    });
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Cancel a withdrawal request that will not be paid (e.g. one that can never be paid at its fee rate), so the
        /// contract's validators can vote to refund its escrow. Submits the on-chain VBTC_V2_WITHDRAWAL_CANCEL signed by
        /// the requester's account on this node; OwnerAddress is the address that REQUESTED the withdrawal (the field
        /// name predates non-owner withdrawals). A web wallet, whose keys this node does not hold, builds the same
        /// transaction with GetRawCancelWithdrawalTxData and submits it with SendRawCancelWithdrawalTx.
        /// (This used to save a cancellation record on this node only: nothing reached the chain, and the leftover
        /// record made this node refuse the requester's real cancel transaction.)
        /// </summary>
        /// <param name="payload">SmartContractUID, OwnerAddress (the requester), WithdrawalRequestHash</param>
        /// <returns>The cancel transaction hash and the cancellation's on-chain UID</returns>
        [HttpPost("CancelWithdrawal")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> CancelWithdrawal([FromBody] VBTCCancellationPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                // Validate required fields
                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.OwnerAddress) ||
                    string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                var requester = payload.OwnerAddress;
                if (AccountData.GetSingleAccount(requester) == null)
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = $"This node does not hold the key for {requester}, so it cannot sign the cancel. Build it with GetRawCancelWithdrawalTxData, sign the hash, and submit it with SendRawCancelWithdrawalTx."
                    });

                var (ok, result) = await Services.VBTCService.CancelWithdrawal(payload.SmartContractUID, requester, payload.WithdrawalRequestHash);
                if (!ok)
                    return JsonConvert.SerializeObject(new { Success = false, Message = result });

                // A vault the chain watches: no vote. The cancel is accepted only while no Bitcoin transaction is fixed
                // for the withdrawal, and takes effect in the block that mines it.
                if (VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(payload.SmartContractUID))
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Attested = true,
                        Message = "Cancel transaction broadcast. When it is mined the withdrawal is closed and its vBTC returned at once; no vote is held.",
                        CancelTxHash = result
                    });

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Cancel transaction broadcast. Once it is mined, the contract's validators vote on it (75% required); an approved cancellation refunds the escrowed vBTC.",
                    CancelTxHash = result,
                    CancellationUID = $"{VBTCWithdrawalCancellation.OnChainUidPrefix}{result}",
                    RequiredVotes = "75%"
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Operator override: cast THIS node's validator vote on a withdrawal cancellation now, as an on-chain
        /// VBTC_V2_WITHDRAWAL_VOTE (validators vote on their own every few minutes; see VBTCCancellationVoteService).
        /// ValidatorAddress must be this node's validator. An approve is still refused when this validator holds
        /// signing records for the withdrawal; a reject names the transaction it signed when it knows one.
        /// (This used to edit the cancellation record in this node's database for any address given: nothing reached
        /// the chain, and the node's record then differed from every other node's.)
        /// </summary>
        /// <param name="payload">CancellationUID, ValidatorAddress (this node's validator), Approve</param>
        /// <returns>The vote transaction hash</returns>
        [HttpPost("VoteOnCancellation")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> VoteOnCancellation([FromBody] VBTCCancellationVotePayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                // Validate required fields
                if (string.IsNullOrEmpty(payload.CancellationUID) || string.IsNullOrEmpty(payload.ValidatorAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "CancellationUID and ValidatorAddress are required" });

                if (string.IsNullOrEmpty(Globals.ValidatorAddress) || payload.ValidatorAddress != Globals.ValidatorAddress)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "A vote is signed by the validator that casts it: ValidatorAddress must be this node's validator address." });

                // A node that is behind sees long-decided cancellations as open (its tip is low).
                var (atHeight, notReadyReason) = Services.VBTCCancellationVoteService.NodeIsAtNetworkHeight();
                if (!atHeight)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"This node is not at the network's height ({notReadyReason}); it cannot vote yet." });

                var cancellation = VBTCWithdrawalCancellation.GetCancellation(payload.CancellationUID);
                if (cancellation == null || !VBTCWithdrawalCancellation.IsOnChainRecord(cancellation))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Cancellation request not found" });

                if (cancellation.IsProcessed)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Cancellation has already been decided" });

                if (Services.VBTCCancellationVoteService.HasPendingVote(Globals.ValidatorAddress, cancellation.CancellationUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "This validator's vote on the cancellation is already in the mempool" });

                // SECURITY: never approve cancelling a withdrawal this validator signed a Bitcoin transaction for -
                // the requester could take the refund AND broadcast the BTC. The decision comes from this
                // validator's own signing records; the operator can only vote with it or reject.
                var (decision, reason, signedTxId) = await Services.VBTCCancellationVoteService.DecideForAsync(cancellation);
                if (payload.Approve && decision != Services.VBTCCancellationVoteService.VoteDecision.Approve)
                {
                    LogUtility.Log($"[VBTC V2] Cancellation approve vote REFUSED for {cancellation.WithdrawalRequestHash}: {reason}", "VBTCController.VoteOnCancellation");
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Approve refused: {reason}." });
                }

                var (ok, result) = await Services.VBTCCancellationVoteService.CastVote(cancellation, payload.Approve,
                    payload.Approve ? null : signedTxId,
                    payload.Approve ? reason : $"operator reject; {reason}", waitForAPeer: true);
                if (!ok)
                    return JsonConvert.SerializeObject(new { Success = false, Message = result });

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = TransactionData.NotRelayedNoteFor(result) is { } waits
                        ? $"Vote transaction accepted by this node. It counts once it is mined. {NotRelayedAnswer.Warning(waits)}"
                        : "Vote transaction broadcast. It counts once it is mined.",
                    VoteTxHash = result,
                    CancellationUID = payload.CancellationUID,
                    Approve = payload.Approve,
                    SignedBtcTxId = payload.Approve ? null : signedTxId
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// The cancellations of a withdrawal and where their votes stand: approvals, rejections, how many approvals are
        /// needed from the contract's active voters, when the vote window closes, and - when a validator reported a
        /// signed Bitcoin transaction - that transaction (the withdrawal is payable: complete it instead).
        /// </summary>
        [HttpGet("GetCancellationStatus/{scUID}/{withdrawalRequestHash}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetCancellationStatus(string scUID, string withdrawalRequestHash)
        {
            try
            {
                var tip = Globals.LastBlock?.Height ?? 0;
                var rulesActive = Services.VBTCCancellationVoting.RulesActive(tip + 1);
                var request = VBTCWithdrawalRequest.GetByTransactionHash(withdrawalRequestHash, scUID);
                var cancellations = VBTCWithdrawalCancellation.GetCancellationsFor(withdrawalRequestHash, scUID);

                var activeVoters = rulesActive
                    ? Services.VBTCCancellationVoting.ActiveVoters(scUID, tip).Count
                    : Services.VBTCService.ResolveCancellationVoterSet(scUID).Count;
                var required = rulesActive
                    ? Services.VBTCCancellationVoting.RequiredApprovals(activeVoters)
                    : (int)Math.Ceiling(activeVoters * 0.75);

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    SmartContractUID = scUID,
                    WithdrawalRequestHash = withdrawalRequestHash,
                    WithdrawalStatus = request?.Status.ToString(),
                    // A vault the chain watches holds no vote: a withdrawal there can be cancelled only before its
                    // Bitcoin transaction is fixed, and the cancel takes effect when mined.
                    Attested = VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUID),
                    Withdrawal = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Withdrawal(scUID, withdrawalRequestHash),
                    CurrentHeight = tip,
                    VotingRulesActive = rulesActive,
                    VotingRulesHeight = Globals.VbtcCancellationVoteRulesHeight,
                    ActiveVoters = activeVoters,
                    RequiredApprovals = required == int.MaxValue ? (int?)null : required,
                    CanCancelNow = VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUID)
                        ? VerifiedXCore.Bitcoin.Attestation.BtcVaultView.CanCancel(scUID, withdrawalRequestHash) // a watched vault: only while it waits for coins
                        : request != null && !request.IsCompleted
                        && (rulesActive
                            ? VBTCWithdrawalCancellation.GetOpenCancellation(withdrawalRequestHash, scUID, tip + 1) == null
                            : cancellations.Count == 0),
                    Cancellations = cancellations.Select(c => new
                    {
                        c.CancellationUID,
                        Status = c.IsProcessed ? (c.IsApproved ? "Approved" : "Rejected")
                            : VBTCWithdrawalCancellation.IsVoteWindowOpen(c, tip + 1) ? "Voting"
                            : c.RequestBlockHeight > 0 ? "Lapsed" : "FiledBeforeVotingRules",
                        c.ApproveCount,
                        c.RejectCount,
                        Votes = c.ValidatorVotes,
                        c.RequestBlockHeight,
                        VotesCloseAtHeight = c.RequestBlockHeight > 0 ? c.RequestBlockHeight + VBTCWithdrawalCancellation.VOTE_WINDOW_BLOCKS : (long?)null,
                        c.DecidedAtHeight,
                        c.DecidedByTxHash,
                        c.SignedBtcTxId,
                        c.SignedTxReportedBy
                    })
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Raw Withdrawal Operations

        /// <summary>
        /// Request withdrawal with pre-signed external request (Raw format)
        /// SECURITY: Includes signature verification, timestamp validation, and replay attack prevention
        ///
        /// DEPRECATED FOR WALLET WITHDRAWAL FLOWS — wallets should skip this endpoint entirely and
        /// use GetRawRequestWithdrawalTxData → SendRawRequestWithdrawalTx directly; that flow does
        /// its own balance/gate/replay checks and its tx hash is the canonical WithdrawalRequestHash.
        ///
        /// PRE-REGISTRATION ONLY: this endpoint saves a local DB record and creates NO blockchain
        /// transaction. The returned RequestHash is a synthetic local identifier — it is NOT a
        /// withdrawal handle and cannot be completed or cancelled on-chain. Kept for external API
        /// consumers; a client that does pre-register should pass the SAME UniqueId to
        /// GetRawRequestWithdrawalTxData so the mined record UPDATES this row (matched by UniqueId).
        /// An orphaned pre-registration row simply expires after the anti-grief window.
        /// </summary>
        /// <param name="payload">Raw withdrawal request with signature and unique ID</param>
        /// <returns>Withdrawal request confirmation</returns>
        [HttpPost("RequestWithdrawalRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> RequestWithdrawalRaw([FromBody] VBTCWithdrawalRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                // 1. Validate required fields
                if (string.IsNullOrEmpty(payload.VFXAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "VFX address cannot be null" });

                if (payload.VFXAddress.StartsWith("xRBX"))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Reserve accounts cannot request BTC withdrawals. Move the vBTC to a normal VFX address first." });

                if (string.IsNullOrEmpty(payload.BTCAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "BTC address cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract UID cannot be null" });

                if (string.IsNullOrEmpty(payload.UniqueId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Unique ID cannot be null" });

                if (string.IsNullOrEmpty(payload.VFXSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "VFX signature cannot be null" });

                // 2. Timestamp validation (reject if older than 5 minutes)
                var currentTime = TimeUtil.GetTime();
                var timeDifference = Math.Abs(currentTime - payload.Timestamp);
                if (timeDifference > 300) // 5 minutes = 300 seconds
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Request timestamp is too old. Difference: {timeDifference} seconds (max 300)" });
                }

                // 3. Replay attack prevention - check if UniqueId already exists
                var existingRequest = VBTCWithdrawalRequest.GetByUniqueId(payload.VFXAddress, payload.UniqueId, payload.SmartContractUID);
                if (existingRequest != null)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Duplicate request detected. This UniqueId has already been processed." });
                }

                // 4. S3C §0: per-CONTRACT active-withdrawal gate (was per-user). Reject if the
                // contract already has any active withdrawal (anti-grief expiry inside the check).
                // Retired at VbtcWithdrawalConcurrencyHeight, which also brings the fee floor.
                var preRegConcurrencyActive = Services.VBTCService.WithdrawalConcurrencyActive(Services.VBTCService.NextBlockHeight);
                if (preRegConcurrencyActive)
                {
                    var floorError = Services.VBTCService.WithdrawalRequestFloorError(payload.Amount, payload.FeeRate, "vBTC V2 withdrawal request", payload.SmartContractUID);
                    if (floorError != null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = floorError });
                }
                var hasActive = !preRegConcurrencyActive && VBTCWithdrawalRequest.HasActiveContractRequest(payload.SmartContractUID, Globals.LastBlock?.Height ?? 0);
                if (hasActive)
                {
                    // Local gate — free to be helpful: name the blocking request and when it releases.
                    var blocking = (VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb() is { } requests ? VBTCWithdrawalRequest.RowsOfContract(requests, payload.SmartContractUID) : new List<VBTCWithdrawalRequest>())
                        .Where(x => !x.IsCompleted)
                        .OrderByDescending(x => x.RequestBlockHeight)
                        .FirstOrDefault();
                    var releaseHeight = blocking != null && blocking.RequestBlockHeight > 0
                        ? blocking.RequestBlockHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS
                        : (long?)null;
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "A withdrawal is already in progress for this contract; try again once it completes." +
                            (blocking != null ? $" Blocking requestor: {blocking.RequestorAddress}." : "") +
                            (releaseHeight != null ? $" Gate releases at block {releaseHeight} (current: {Globals.LastBlock?.Height ?? 0})." : ""),
                        BlockingRequestor = blocking?.RequestorAddress,
                        BlockingRequestHash = blocking?.TransactionHash,
                        GateReleaseHeight = releaseHeight
                    });
                }

                // 5. Verify VFX signature
                var signatureData = $"{payload.VFXAddress}{payload.BTCAddress}{payload.SmartContractUID}{payload.Amount}{payload.FeeRate}{payload.Timestamp}{payload.UniqueId}";
                var isValidSignature = SignatureService.VerifySignature(payload.VFXAddress, signatureData, payload.VFXSignature);
                if (!isValidSignature)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid VFX signature" });
                }

                // 6. Validate balance from State Trei
                var scState = SmartContractStateTrei.GetSmartContractState(payload.SmartContractUID);
                // A vault the chain watches keeps nothing on this node for a withdrawal that has not been mined: its
                // requests, balances and statuses are chain state. This route is answered from that (an owner's balance
                // is its attested Bitcoin, not its ledger rows), and nothing is recorded here: the request is the
                // transaction built with GetRawRequestWithdrawalTxData.
                if (scState != null && VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scState.SmartContractUID))
                {
                    var spendable = await Services.VBTCService.TryGetAvailableTransparentVbtcBalance(scState.SmartContractUID, payload.VFXAddress);
                    if (payload.Amount > spendable.availableBalance)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Insufficient vBTC balance. Available: {spendable.availableBalance}, Requested: {payload.Amount}" });
                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Attested = true,
                        Message = "Nothing is recorded for this request on this node: build its transaction with GetRawRequestWithdrawalTxData, sign it and submit it with SendRawRequestWithdrawalTx. Follow it with GetWithdrawalPin.",
                        SmartContractUID = scState.SmartContractUID,
                        Amount = payload.Amount,
                        Destination = payload.BTCAddress,
                        UniqueId = payload.UniqueId,
                    });
                }
                if (scState != null && VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scState))
                {
                    var vbtcBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, payload.VFXAddress);
                    if (payload.Amount > vbtcBalance)
                    {
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Insufficient vBTC balance. Available: {vbtcBalance}, Requested: {payload.Amount}" });
                    }
                }
                else
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract state not found or no tokenization transactions exist." });
                }

                // 7. Create withdrawal request
                var withdrawalRequest = new VBTCWithdrawalRequest
                {
                    RequestorAddress = payload.VFXAddress,
                    OriginalRequestTime = payload.Timestamp,
                    OriginalSignature = payload.VFXSignature,
                    OriginalUniqueId = payload.UniqueId,
                    Timestamp = currentTime,
                    SmartContractUID = scState.SmartContractUID, // the contract's own spelling, not the caller's (round 35)
                    Amount = payload.Amount,
                    BTCDestination = payload.BTCAddress,
                    FeeRate = payload.FeeRate,
                    TransactionHash = "", // Will be set when completed
                    IsCompleted = false,
                    Status = VBTCWithdrawalStatus.Requested,
                    // S3C §0: local fast-feedback height; corrected to the true mined height by
                    // StateData when the request TX is processed into a block.
                    RequestBlockHeight = Globals.LastBlock?.Height ?? 0
                };

                // 8. Save to database
                var saved = VBTCWithdrawalRequest.Save(withdrawalRequest);
                if (!saved)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to save withdrawal request to database" });
                }

                var requestHash = $"{payload.VFXAddress.Substring(0, 8)}_{payload.UniqueId.Substring(0, 8)}_{currentTime}";

                // 9. Update contract withdrawal status to "Requested" with full details
                VBTCContractV2.UpdateWithdrawalStatus(payload.SmartContractUID, VBTCWithdrawalStatus.Requested,
                    btcDestination: payload.BTCAddress, amount: payload.Amount, requestHash: requestHash);

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Raw withdrawal request created successfully",
                    RequestHash = requestHash,
                    SmartContractUID = payload.SmartContractUID,
                    Amount = payload.Amount,
                    Destination = payload.BTCAddress,
                    Status = "Requested",
                    UniqueId = payload.UniqueId,
                    Timestamp = currentTime
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Prepare a complete-withdrawal FROST signing session for a web wallet.
        /// Returns the exact messages the wallet must sign (same "{sessionId}.{ownerAddress}.{timestamp}" format
        /// used by PrepareMPCCeremonyRaw). Call this first, sign client-side, then call ExecuteCompleteWithdrawalRaw.
        /// </summary>
        [HttpPost("PrepareCompleteWithdrawalRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> PrepareCompleteWithdrawalRaw([FromBody] PrepareCompleteWithdrawalRawPayload payload)
        {
            try
            {
                if (payload == null || string.IsNullOrEmpty(payload.OwnerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "OwnerAddress is required" });

                if (string.IsNullOrEmpty(payload.SmartContractUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID is required" });

                if (string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "WithdrawalRequestHash is required" });

                // A vault the chain watches: its signers pay the withdrawal and Bitcoin completes it. Nothing is signed
                // or recorded from here; the answer says where the withdrawal stands.
                var attestedAnswer = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.CompletionAnswer(payload.SmartContractUID, payload.WithdrawalRequestHash);
                if (attestedAnswer != null)
                    return JsonConvert.SerializeObject(attestedAnswer);

                // A vault the chain does not watch: its signers refuse every withdrawal of it, so nothing is built for one.
                if (FROST.FrostSigningAuthorization.UnwatchedVaultRefusal(payload.SmartContractUID) is { } unwatched)
                    return JsonConvert.SerializeObject(new { Success = false, Message = unwatched });

                // Look up withdrawal request to return details for confirmation. Contract-scoped:
                // a multi-contract request has one row per vault under this hash, and this prepares
                // the ceremony for one of them.
                var withdrawalRequest = VBTCWithdrawalRequest.GetByTransactionHash(payload.WithdrawalRequestHash, payload.SmartContractUID);
                decimal amount = 0;
                string btcDestination = "";
                int feeRate = 10;

                if (withdrawalRequest != null)
                {
                    if (withdrawalRequest.IsCompleted)
                        return JsonConvert.SerializeObject(new { Success = false, Message = "Withdrawal request already completed" });

                    // Before the wallet signs anything: a request that can never be paid should be cancelled.
                    var unpayable = Services.VBTCService.GetUnpayableWithdrawalMessage(withdrawalRequest);
                    if (unpayable != null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = unpayable, Unpayable = true });

                    amount = withdrawalRequest.Amount;
                    btcDestination = withdrawalRequest.BTCDestination ?? "";
                    feeRate = withdrawalRequest.FeeRate != 0 ? withdrawalRequest.FeeRate : 10;
                }

                // Generate session ID and timestamps for leader auth messages
                var sessionId = Guid.NewGuid().ToString();
                var startTimestamp = TimeUtil.GetTime();
                var shareDistTimestamp = startTimestamp + 1;

                // Construct the exact messages the web wallet needs to sign
                var startMessage = $"{sessionId}.{payload.OwnerAddress}.{startTimestamp}";
                var shareDistMessage = $"{sessionId}.{payload.OwnerAddress}.{shareDistTimestamp}";

                // Multi-input support: each transaction input runs its own FROST ceremony with its
                // own session id (input 0 = base sessionId — byte-identical to the legacy single-input
                // flow — input k = "{base}:i{k}"), and validators verify each start independently, so
                // the wallet must sign ONE start message per input. Build the unsigned tx now (same
                // deterministic largest-first selection Execute will use) to learn the input count.
                var startMessages = new List<object>
                {
                    new { InputIndex = 0, SessionId = sessionId, Message = startMessage, Timestamp = startTimestamp }
                };
                var selectedOutpoints = new List<object>();
                int inputCount = 1;

                // FIND-028: if a previous attempt already pinned this withdrawal's tx, derive the
                // input count/outpoints from the pinned coins — Execute will reuse that exact tx,
                // so a fresh probe build here could disagree with it (independent Electrum query).
                List<PinnedWithdrawalCoin>? prepPinnedCoins = null;
                if (!string.IsNullOrEmpty(withdrawalRequest?.PinnedCoinsJson))
                    prepPinnedCoins = JsonConvert.DeserializeObject<List<PinnedWithdrawalCoin>>(withdrawalRequest.PinnedCoinsJson);

                if (prepPinnedCoins is { Count: > 0 })
                {
                    inputCount = prepPinnedCoins.Count;
                    foreach (var coin in prepPinnedCoins)
                        selectedOutpoints.Add(new { coin.TxId, coin.Vout });

                    for (int k = 1; k < inputCount; k++)
                    {
                        var inputSessionId = $"{sessionId}:i{k}";
                        startMessages.Add(new
                        {
                            InputIndex = k,
                            SessionId = inputSessionId,
                            Message = $"{inputSessionId}.{payload.OwnerAddress}.{startTimestamp}",
                            Timestamp = startTimestamp
                        });
                    }
                }
                else if (amount > 0 && !string.IsNullOrEmpty(btcDestination))
                {
                    var depositAddress = Services.VBTCChainView.GetVault(payload.SmartContractUID)?.Feature.DepositAddress
                        ?? VBTCContractV2.GetContract(payload.SmartContractUID)?.DepositAddress; // chain first (any node), local fallback
                    if (!string.IsNullOrEmpty(depositAddress))
                    {
                        // Same coin policy Execute uses: skip coins other withdrawals' signed txs hold; take back a
                        // withheld tx's coins only when the free ones cannot cover this withdrawal.
                        var (liveHeld, reclaimableHeld) = await Services.VBTCService.GetHeldCoins(payload.SmartContractUID, payload.WithdrawalRequestHash);
                        var buildProbe = await Services.BitcoinTransactionService.BuildUnsignedTaprootTransaction(
                            depositAddress, btcDestination, amount, feeRate,
                            excludedOutpoints: liveHeld.Concat(reclaimableHeld).ToHashSet());
                        if (!buildProbe.Success && reclaimableHeld.Count > 0
                            && buildProbe.ErrorMessage.Contains(Services.BitcoinTransactionService.PinnedCoinsShortfallMarker))
                        {
                            buildProbe = await Services.BitcoinTransactionService.BuildUnsignedTaprootTransaction(
                                depositAddress, btcDestination, amount, feeRate,
                                preferredOutpoints: reclaimableHeld, excludedOutpoints: liveHeld);
                        }

                        if (buildProbe.Success && buildProbe.UnsignedTx != null)
                        {
                            inputCount = buildProbe.UnsignedTx.Inputs.Count;
                            foreach (var coin in buildProbe.SpentCoins)
                                selectedOutpoints.Add(new { TxId = coin.Outpoint.Hash.ToString(), Vout = coin.Outpoint.N });

                            for (int k = 1; k < inputCount; k++)
                            {
                                var inputSessionId = $"{sessionId}:i{k}";
                                startMessages.Add(new
                                {
                                    InputIndex = k,
                                    SessionId = inputSessionId,
                                    Message = $"{inputSessionId}.{payload.OwnerAddress}.{startTimestamp}",
                                    Timestamp = startTimestamp
                                });
                            }
                        }
                        // If the probe build fails (e.g. transient UTXO lookup) fall back to the
                        // single-input legacy response; Execute rebuilds and will surface a precise
                        // error (including InputCountMismatch) if the real tx needs more inputs.
                    }
                }

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = inputCount > 1
                        ? $"This withdrawal spans {inputCount} inputs. Sign EVERY message in StartMessages (plus ShareDistributionMessage) and submit all signatures via ExecuteCompleteWithdrawalRaw.StartSignatures."
                        : "Sign both LeaderAuthMessages with your private key (ECDSA secp256k1) and submit via ExecuteCompleteWithdrawalRaw.",
                    SessionId = sessionId,
                    OwnerAddress = payload.OwnerAddress,
                    SmartContractUID = payload.SmartContractUID,
                    WithdrawalRequestHash = payload.WithdrawalRequestHash,
                    // Withdrawal details for confirmation
                    Amount = amount,
                    BTCDestination = btcDestination,
                    FeeRate = feeRate,
                    // Messages to sign (legacy single-input fields preserved; StartMessages covers all inputs)
                    StartMessage = startMessage,
                    StartTimestamp = startTimestamp,
                    ShareDistributionMessage = shareDistMessage,
                    ShareDistributionTimestamp = shareDistTimestamp,
                    InputCount = inputCount,
                    StartMessages = startMessages,
                    SelectedOutpoints = selectedOutpoints
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Execute a complete-withdrawal using pre-signed leader authentication from a web wallet.
        /// The wallet must have called PrepareCompleteWithdrawalRaw first and signed the returned messages.
        /// Calls VBTCService.CompleteWithdrawal with signOnly=true and the pre-signed leader auth,
        /// returning the FROST-signed BTC transaction hex for the wallet to broadcast.
        /// </summary>
        [HttpPost("ExecuteCompleteWithdrawalRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> ExecuteCompleteWithdrawalRaw([FromBody] ExecuteCompleteWithdrawalRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.OwnerAddress) || string.IsNullOrEmpty(payload.SmartContractUID) ||
                    string.IsNullOrEmpty(payload.WithdrawalRequestHash) || string.IsNullOrEmpty(payload.SessionId) ||
                    string.IsNullOrEmpty(payload.StartSignature) || string.IsNullOrEmpty(payload.ShareDistributionSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "All fields are required: OwnerAddress, SmartContractUID, WithdrawalRequestHash, SessionId, StartSignature, ShareDistributionSignature" });

                // A vault the chain watches: its signers pay the withdrawal and Bitcoin completes it. Nothing is signed
                // or recorded from here; the answer says where the withdrawal stands.
                var attestedAnswer = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.CompletionAnswer(payload.SmartContractUID, payload.WithdrawalRequestHash);
                if (attestedAnswer != null)
                    return JsonConvert.SerializeObject(attestedAnswer);

                // Verify the start signature
                var startMessage = $"{payload.SessionId}.{payload.OwnerAddress}.{payload.StartTimestamp}";
                if (!SignatureService.VerifySignature(payload.OwnerAddress, startMessage, payload.StartSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid start signature" });

                // Verify the share distribution signature
                var shareDistMessage = $"{payload.SessionId}.{payload.OwnerAddress}.{payload.ShareDistributionTimestamp}";
                if (!SignatureService.VerifySignature(payload.OwnerAddress, shareDistMessage, payload.ShareDistributionSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid share distribution signature" });

                // Timestamp validation (reject if older than 5 minutes)
                var currentTime = TimeUtil.GetTime();
                var timeDifference = Math.Abs(currentTime - payload.StartTimestamp);
                if (timeDifference > 300)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Session timestamp is too old. Difference: {timeDifference}s (max 300)" });

                // Build pre-signed auth object (same pattern as ExecuteMPCCeremonyRaw)
                var preSignedAuth = new VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth
                {
                    SessionId = payload.SessionId,
                    StartSignature = payload.StartSignature,
                    StartTimestamp = payload.StartTimestamp,
                    ShareDistributionSignature = payload.ShareDistributionSignature,
                    ShareDistributionTimestamp = payload.ShareDistributionTimestamp
                };

                // Multi-input: verify and attach one pre-signed start per additional input. Session ids
                // are derived deterministically ("{base}:i{k}"), timestamps match the base start message.
                if (payload.StartSignatures != null && payload.StartSignatures.Any())
                {
                    preSignedAuth.InputAuths = new List<VerifiedXCore.Bitcoin.FROST.Models.PreSignedInputAuth>();
                    foreach (var entry in payload.StartSignatures.Where(e => e.InputIndex > 0))
                    {
                        var inputSessionId = $"{payload.SessionId}:i{entry.InputIndex}";
                        var inputStartMessage = $"{inputSessionId}.{payload.OwnerAddress}.{payload.StartTimestamp}";
                        if (!SignatureService.VerifySignature(payload.OwnerAddress, inputStartMessage, entry.Signature))
                            return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid start signature for input {entry.InputIndex}" });

                        preSignedAuth.InputAuths.Add(new VerifiedXCore.Bitcoin.FROST.Models.PreSignedInputAuth
                        {
                            InputIndex = entry.InputIndex,
                            SessionId = inputSessionId,
                            Signature = entry.Signature,
                            Timestamp = payload.StartTimestamp
                        });
                    }
                }

                // Call CompleteWithdrawal with signOnly=true + preSignedAuth + delegated params
                var withdrawalResult = await Services.VBTCService.CompleteWithdrawal(
                    payload.SmartContractUID,
                    payload.WithdrawalRequestHash,
                    delegatedAmount: payload.Amount > 0 ? payload.Amount : null,
                    delegatedBTCDestination: !string.IsNullOrEmpty(payload.BTCDestination) ? payload.BTCDestination : null,
                    delegatedFeeRate: payload.FeeRate > 0 ? payload.FeeRate : null,
                    signOnly: true,
                    preSignedAuth: preSignedAuth
                );

                if (!withdrawalResult.Success)
                {
                    // Legacy fields unchanged; the ceremony diagnostics are additive so the web
                    // wallet/explorer can show WHY the ceremony failed and whether a retry will help.
                    var ceremony = withdrawalResult.Ceremony;
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = withdrawalResult.ErrorMessage ?? "FROST signing ceremony failed",
                        Unpayable = withdrawalResult.ErrorMessage?.StartsWith(Services.VBTCService.UnpayableWithdrawalMarker) == true,
                        FailureCode = ceremony?.FailureCode.ToString(),
                        SessionId = ceremony?.SessionId,
                        InputIndex = ceremony?.InputIndex,
                        Retryable = ceremony?.IsRetryable,
                        ValidatorFailures = ceremony?.ValidatorFailures?.Select(f => new
                        {
                            f.ValidatorAddress,
                            f.HttpStatus,
                            f.Message
                        })
                    });
                }

                // Reclaim build (it takes back a withheld withdrawal's coins): the wallet must wait for the
                // tx's first confirmation before recording the completion; GetRawCompleteWithdrawalTxData enforces it.
                var signedRow = VBTCWithdrawalRequest.GetByTransactionHash(payload.WithdrawalRequestHash, payload.SmartContractUID);
                var completeAfterConfirmation = !string.IsNullOrEmpty(signedRow?.CompleteAfterBtcTxId);

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = completeAfterConfirmation
                        ? "FROST signing successful. Broadcast the SignedBTCTxHex, then wait for its FIRST CONFIRMATION before building the completion (it takes back coins a withheld withdrawal was holding)."
                        : "FROST signing successful. Broadcast the SignedBTCTxHex to the Bitcoin network.",
                    SignedBTCTxHex = withdrawalResult.BTCTxHash, // In signOnly mode, BTCTxHash contains the signed hex
                    SmartContractUID = payload.SmartContractUID,
                    WithdrawalRequestHash = payload.WithdrawalRequestHash,
                    CompleteAfterConfirmation = completeAfterConfirmation,
                    BTCTransactionId = signedRow?.CompleteAfterBtcTxId
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Cancel withdrawal with pre-signed owner authorization (Raw format)
        /// SECURITY: Verifies owner signature and creates cancellation request for validator voting
        /// </summary>
        /// <param name="payload">Raw cancellation request with owner signature</param>
        /// <returns>Cancellation request ID</returns>
        [HttpPost("CancelWithdrawalRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> CancelWithdrawalRaw([FromBody] VBTCCancellationRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                // 1. Validate required fields
                if (string.IsNullOrEmpty(payload.SmartContractUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract UID cannot be null" });

                if (string.IsNullOrEmpty(payload.OwnerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner address cannot be null" });

                if (string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Withdrawal request hash cannot be null" });

                if (string.IsNullOrEmpty(payload.UniqueId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Unique ID cannot be null" });

                if (string.IsNullOrEmpty(payload.OwnerSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner signature cannot be null" });

                // 2. Timestamp validation
                var currentTime = TimeUtil.GetTime();
                var timeDifference = Math.Abs(currentTime - payload.Timestamp);
                if (timeDifference > 300)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Request timestamp is too old. Difference: {timeDifference} seconds (max 300)" });
                }

                // 3. Verify owner signature
                var signatureData = $"{payload.SmartContractUID}{payload.OwnerAddress}{payload.WithdrawalRequestHash}{payload.BTCTxHash}{payload.FailureProof}{payload.Timestamp}{payload.UniqueId}";
                var isValidSignature = SignatureService.VerifySignature(payload.OwnerAddress, signatureData, payload.OwnerSignature);
                if (!isValidSignature)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid owner signature" });
                }

                // 4. Verify owner is the contract owner - from chain state (the local record exists only on the owner's node)
                var ownerState = SmartContractStateTrei.GetSmartContractState(payload.SmartContractUID);
                if (ownerState == null || ownerState.OwnerAddress != payload.OwnerAddress)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "This route cancels a withdrawal for the contract's owner. Anyone who requested a withdrawal cancels it with GetRawCancelWithdrawalTxData and SendRawCancelWithdrawalTx." });
                }

                // 5. No record is saved here. A cancellation exists only once the requester's signed
                // VBTC_V2_WITHDRAWAL_CANCEL is mined (every node then creates it). The record this used to save
                // lived on this node only, reached no validator, and made this node refuse the real cancel.
                return JsonConvert.SerializeObject(new
                {
                    Success = false,
                    Message = "A withdrawal is cancelled on chain by the address that requested it: build the transaction with GetRawCancelWithdrawalTxData (RequestorAddress = the requester), sign the hash, and submit it with SendRawCancelWithdrawalTx.",
                    SmartContractUID = payload.SmartContractUID,
                    WithdrawalRequestHash = payload.WithdrawalRequestHash
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Raw Transaction Endpoints (Web Wallet / External Signer)

        /// <summary>
        /// In-memory store for unsigned vBTC transactions waiting to be signed externally.
        /// Keyed by tx Hash. Web wallet signs the Hash offline and submits via SendRaw* endpoints.
        /// </summary>
        private static readonly PendingRawTxs _pendingRawVbtcTxs = new();

        /// <summary>
        /// The transactions built for a caller to sign, kept until they are submitted. Bounded: an entry lasts as long
        /// as its transaction could still be mined (a little over an hour), and the oldest go first when there are too
        /// many or they hold too much (any caller can build without limit, and a vault creation is up to 256 KB). What
        /// a submit route is handed is a copy: setting the signature on it changes nothing for another caller
        /// submitting the same hash at the same moment.
        /// </summary>
        internal sealed class PendingRawTxs
        {
            public const int MaxEntries = 2_000;
            public const long MaxBytes = 32L * 1024 * 1024;
            public const int LifetimeSeconds = 3_900;
            private readonly ConcurrentDictionary<string, (Transaction Tx, long At, long Bytes)> _items = new();
            private readonly object _sweep = new();

            public int Count => _items.Count;

            public Transaction this[string hash]
            {
                set
                {
                    _items[hash] = (value, TimeUtil.GetTime(), (value.Data?.Length ?? 0) + 512);
                    Sweep();
                }
            }

            public bool TryGetValue(string hash, out Transaction tx)
            {
                tx = null!;
                if (string.IsNullOrEmpty(hash) || !_items.TryGetValue(hash, out var entry)) return false;
                if (TimeUtil.GetTime() - entry.At > LifetimeSeconds)
                {
                    _items.TryRemove(hash, out _);
                    return false;
                }
                tx = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(entry.Tx))!;
                return tx != null;
            }

            public bool TryRemove(string hash, out Transaction? tx)
            {
                var removed = _items.TryRemove(hash, out var entry);
                tx = removed ? entry.Tx : null;
                return removed;
            }

            private void Sweep()
            {
                lock (_sweep)
                {
                    var now = TimeUtil.GetTime();
                    foreach (var old in _items.Where(i => now - i.Value.At > LifetimeSeconds).Select(i => i.Key).ToList())
                        _items.TryRemove(old, out _);
                    var bytes = _items.Values.Sum(v => v.Bytes);
                    if (_items.Count <= MaxEntries && bytes <= MaxBytes) return;
                    foreach (var oldest in _items.OrderBy(i => i.Value.At).ThenBy(i => i.Key, StringComparer.Ordinal).ToList())
                    {
                        if (_items.Count <= MaxEntries && bytes <= MaxBytes) break;
                        if (_items.TryRemove(oldest.Key, out var gone)) bytes -= gone.Bytes;
                    }
                }
            }
        }

        #region Transfer Raw

        /// <summary>
        /// Build an unsigned VBTC_V2_TRANSFER transaction for offline signing.
        /// Web wallet signs the returned Hash, then submits via SendRawTransferVBTCTx.
        /// </summary>
        [HttpPost("GetRawTransferVBTCData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetRawTransferVBTCData([FromBody] VBTCTransferPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.FromAddress) ||
                    string.IsNullOrEmpty(payload.ToAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                if (payload.Amount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                // Validate balance
                var balResult = await Services.VBTCService.TryGetAvailableTransparentVbtcBalance(payload.SmartContractUID, payload.FromAddress);
                if (!balResult.success)
                    return JsonConvert.SerializeObject(new { Success = false, Message = balResult.error ?? "Balance lookup failed" });

                // Reserve sends defer the ledger debit until unlock — subtract in-flight
                // amounts so we don't hand back a signable TX consensus will reject.
                var rawAvailable = balResult.availableBalance;
                if (payload.FromAddress.StartsWith("xRBX"))
                    rawAvailable -= ReserveTransactions.GetPendingVBTCTransferTotal(payload.FromAddress, payload.SmartContractUID);

                if (rawAvailable < payload.Amount)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Insufficient balance. Available: {rawAvailable}, Requested: {payload.Amount}" });

                var toAddress = payload.ToAddress.ToAddressNormalize();

                // Reserve (xRBX) senders: only exit is a normal VFX address, and consensus
                // requires an UnlockTime (24h reserve lifecycle) — stamp it here or the signed
                // raw TX would always be rejected. Consensus remains the authoritative gate.
                long? unlockTime = null;
                if (payload.FromAddress.StartsWith("xRBX"))
                {
                    if (toAddress.StartsWith("xRBX"))
                        return JsonConvert.SerializeObject(new { Success = false, Message = "Reserve accounts cannot send vBTC to another Reserve Account." });

                    unlockTime = TimeUtil.GetReserveTime();
                }

                // Build unsigned transaction
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "TransferVBTCV2()",
                    ContractUID = payload.SmartContractUID,
                    FromAddress = payload.FromAddress,
                    ToAddress = toAddress,
                    Amount = payload.Amount
                });

                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = payload.FromAddress,
                    ToAddress = toAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(payload.FromAddress),
                    TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = txData,
                    UnlockTime = unlockTime
                };

                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();

                // Store pending
                _pendingRawVbtcTxs[tx.Hash] = tx;

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = tx.Hash,
                    Timestamp = tx.Timestamp,
                    FromAddress = tx.FromAddress,
                    ToAddress = tx.ToAddress,
                    Amount = tx.Amount,
                    Fee = tx.Fee,
                    Nonce = tx.Nonce,
                    TransactionType = tx.TransactionType.ToString(),
                    // What is being signed: a wallet rebuilds the hash from these fields and shows the user the Data.
                    Data = tx.Data,
                    // Reserve sends: UnlockTime is part of the hash preimage — clients
                    // reconstructing the TX need it, and UIs should show the 24h hold.
                    UnlockTime = tx.UnlockTime,
                    IsReserveSend = unlockTime != null,
                    Message = unlockTime != null
                        ? "Sign the Hash field with your private key and submit via SendRawTransferVBTCTx. RESERVE SEND: funds are held until UnlockTime (unix seconds) and the TX hash is callback-able until then."
                        : "Sign the Hash field with your private key (ECDSA secp256k1, UTF-8 encoded hash string) and submit via SendRawTransferVBTCTx."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Build an unsigned MULTI-CONTRACT VBTC_V2_TRANSFER
        /// (Data.Function "TransferVBTCMultiV2()") for offline signing — the raw counterpart of
        /// TransferVBTCMulti, for wallets that hold their own keys. No local account or private key
        /// is needed: the wallet signs the returned Hash and submits it through the existing
        /// SendRawTransferVBTCTx.
        ///
        /// Supply Inputs explicitly (recommended: the wallet knows its own holdings, and the
        /// per-contract preflight here reads the STATE TREI, so it works for contracts this node
        /// holds no local record of). Omit Inputs to let the node auto-allocate, which can only see
        /// contracts in its LOCAL table.
        /// Reserve (xRBX) senders are not supported — the reserve deferred-apply lifecycle is keyed
        /// on the single-contract shape, and consensus rejects reserve multi senders.
        /// </summary>
        [HttpPost("GetRawTransferVBTCMultiData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetRawTransferVBTCMultiData([FromBody] VBTCTransferMultiRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.FromAddress) || string.IsNullOrEmpty(payload.ToAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "FromAddress and ToAddress are required" });

                if (payload.FromAddress.StartsWith("xRBX"))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Reserve accounts cannot use multi-contract vBTC transfers. Send from a single contract instead." });

                if (payload.TotalAmount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "TotalAmount must be greater than zero" });

                if (payload.TotalAmount != Math.Round(payload.TotalAmount, 8))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "TotalAmount cannot have more than 8 decimal places" });

                var toAddress = payload.ToAddress.ToAddressNormalize();

                if (toAddress.StartsWith(VerifiedXCore.Privacy.ShieldedAddressConstants.Prefix, StringComparison.Ordinal))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Multi-contract vBTC transfers cannot send to a shielded address." });

                // Caller-supplied allocation (preflighted against the state trei) or node-side plan.
                List<VBTCV2MultiTransferInput> allocations;
                if (payload.Inputs != null && payload.Inputs.Any())
                {
                    var (allocOk, allocError) = await Services.VBTCService.ValidateTransferAllocations(
                        payload.FromAddress, payload.Inputs, payload.TotalAmount);
                    if (!allocOk)
                        return JsonConvert.SerializeObject(new { Success = false, Message = allocError });

                    allocations = payload.Inputs;
                }
                else
                {
                    var (planOk, planError, planned) = await Services.VBTCService.BuildTransferAllocationPlan(
                        payload.FromAddress, payload.TotalAmount);
                    if (!planOk)
                        return JsonConvert.SerializeObject(new { Success = false, Message = planError });

                    allocations = planned;
                }

                var nextHeight = (Globals.LastBlock?.Height ?? 0) + 1;

                // One contract covers it — emit the SINGLE shape. Identical on-chain result, and it
                // stays valid below the multi activation height.
                string txData;
                bool isMultiShape;
                if (allocations.Count == 1)
                {
                    isMultiShape = false;
                    txData = JsonConvert.SerializeObject(new
                    {
                        Function = "TransferVBTCV2()",
                        ContractUID = allocations[0].SCUID,
                        FromAddress = payload.FromAddress,
                        ToAddress = toAddress,
                        Amount = allocations[0].Amount
                    });
                }
                else
                {
                    if (nextHeight < Globals.V2TransferMultiHeight)
                        return JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Multi-contract vBTC transfers are not active on this network yet (activates at block {Globals.V2TransferMultiHeight}, current {Globals.LastBlock?.Height ?? 0}). Send from a single contract instead.",
                            ActivationHeight = Globals.V2TransferMultiHeight,
                            CurrentHeight = Globals.LastBlock?.Height ?? 0
                        });

                    if (allocations.Count > Services.VBTCService.MaxMultiTransferInputs)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Transfer would require {allocations.Count} contract inputs (max {Services.VBTCService.MaxMultiTransferInputs}). Send a smaller amount or split it across several transactions." });

                    isMultiShape = true;
                    txData = Services.VBTCService.BuildMultiTransferTxData(
                        payload.FromAddress, toAddress, payload.TotalAmount, allocations);
                }

                var serverNextNonce = AccountStateTrei.GetNextNonce(payload.FromAddress);
                var (nonceOk, nonce, nonceError) = Services.VBTCService.ResolveRawNonce(serverNextNonce, payload.Nonce);
                if (!nonceOk)
                    return JsonConvert.SerializeObject(new { Success = false, Message = nonceError, ServerNextNonce = serverNextNonce });

                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = payload.FromAddress,
                    ToAddress = toAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = nonce,
                    TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = txData
                };

                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();

                _pendingRawVbtcTxs[tx.Hash] = tx;

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = tx.Hash,
                    Timestamp = tx.Timestamp,
                    FromAddress = tx.FromAddress,
                    ToAddress = tx.ToAddress,
                    Amount = tx.Amount,
                    Fee = tx.Fee,
                    Nonce = tx.Nonce,
                    ServerNextNonce = serverNextNonce,
                    TransactionType = tx.TransactionType.ToString(),
                    // Verbatim signed content so an HSM can recompute Hash (double SHA-256, second
                    // pass over the hex text) and refuse to sign on mismatch, instead of signing blind.
                    Data = tx.Data,
                    HashPreimage = tx.GetHashPreimage(),
                    Function = isMultiShape ? Services.VBTCService.MultiTransferFunction : "TransferVBTCV2()",
                    IsMultiContract = isMultiShape,
                    Allocations = allocations,
                    TotalAmount = payload.TotalAmount,
                    Message = "Sign the Hash field with your private key (ECDSA secp256k1, UTF-8 encoded hash string) and submit via SendRawTransferVBTCTx."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Submit a pre-signed VBTC_V2_TRANSFER transaction.
        /// </summary>
        [HttpPost("SendRawTransferVBTCTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SendRawTransferVBTCTx([FromBody] RawVBTCTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash) || string.IsNullOrWhiteSpace(body.Signature) || string.IsNullOrWhiteSpace(body.PublicKey))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Hash, Signature, and PublicKey are required" });

                if (!_pendingRawVbtcTxs.TryGetValue(body.Hash, out var pendingTx))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"No pending transaction found for hash {body.Hash}. Call GetRawTransferVBTCData first." });

                pendingTx.Signature = body.Signature;

                var (valid, reason) = await TransactionValidatorService.VerifyTX(pendingTx);
                if (!valid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction verification failed: {reason}" });

                // Claim the build only now that it is known-good. Removing it BEFORE verification
                // (the old order) meant a bad signature or fee shortfall destroyed the build, and the
                // corrected retry got a misleading "No pending transaction found". The atomic remove
                // also stops a concurrent duplicate submit of the same hash from broadcasting twice.
                // What every peer checks on receipt: with this sender's transactions already waiting it must not overspend.
                var waitingOverspend = TransactionData.PendingOverspendReason(pendingTx);
                if (waitingOverspend != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({waitingOverspend}). Submit it again once they are mined." });
                if (!_pendingRawVbtcTxs.TryRemove(body.Hash, out _))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction {body.Hash} was already submitted." });

                // Reserve (xRBX) senders have no AccountData row — dispatch through the reserve
                // path so local fee bookkeeping hits the ReserveAccount balance instead.
                var rawReserveAccount = pendingTx.FromAddress.StartsWith("xRBX")
                    ? ReserveAccount.GetReserveAccountSingle(pendingTx.FromAddress)
                    : null;
                string? notSent;
                if (rawReserveAccount != null)
                {
                    notSent = await WalletService.SendReserveTransaction(pendingTx, rawReserveAccount, true);
                }
                else
                {
                    // Recorded in the wallet and charged only once this node's mempool has it: one it refuses is not relayed.
                    var pooled = await TransactionData.AddToPool(pendingTx);
                    if (pooled)
                    {
                        await TransactionData.AddTxToWallet(pendingTx, true);
                        // Externally-keyed xRBX senders have neither an Account nor a local
                        // ReserveAccount row — skip local balance bookkeeping entirely.
                        if (!pendingTx.FromAddress.StartsWith("xRBX"))
                            await AccountData.UpdateLocalBalance(pendingTx.FromAddress, pendingTx.Fee + pendingTx.Amount);
                    }
                    notSent = await TransactionData.RelayOwn(pendingTx, pooled);
                }
                if (notSent != null)
                    return JsonConvert.SerializeObject(new { Success = false, Hash = pendingTx.Hash, Message = TransactionData.NotSentMessage(pendingTx, notSent) });

                return JsonConvert.SerializeObject(new { Success = true, Hash = pendingTx.Hash, Message = "vBTC transfer transaction broadcast successfully." });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Request Withdrawal Raw TX

        /// <summary>
        /// Build an unsigned VBTC_V2_WITHDRAWAL_REQUEST blockchain transaction for offline signing.
        /// This creates a real blockchain TX (unlike RequestWithdrawalRaw which only saves to local DB).
        /// </summary>
        [HttpPost("GetRawRequestWithdrawalTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetRawRequestWithdrawalTxData([FromBody] VBTCWithdrawalPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.RequestorAddress) ||
                    string.IsNullOrEmpty(payload.BTCAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                if (payload.Amount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                if (payload.FeeRate <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Fee rate must be greater than zero" });

                var rawConcurrencyActive = Services.VBTCService.WithdrawalConcurrencyActive(Services.VBTCService.NextBlockHeight);
                if (rawConcurrencyActive)
                {
                    var floorError = Services.VBTCService.WithdrawalRequestFloorError(payload.Amount, payload.FeeRate, "vBTC V2 withdrawal request", payload.SmartContractUID);
                    if (floorError != null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = floorError });
                }

                // Check for existing active withdrawal — but ignore the caller's own LOCAL-ONLY
                // pre-registration rows (TransactionHash == "", created by RequestWithdrawalRaw).
                // Such a row represents THIS withdrawal being built, not a competing one; counting
                // it here made the pre-register → build-TX sequence self-blocking for ~360 blocks.
                // From VbtcWithdrawalConcurrencyHeight a holder may have several open (each escrowed).
                var existingRequest = rawConcurrencyActive ? null : VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()?.Query()
                    .Where(x => x.RequestorAddress == payload.RequestorAddress &&
                                x.SmartContractUID == payload.SmartContractUID &&
                                !x.IsCompleted)
                    .ToList()
                    .OrderBy(x => x.Id)
                    .Where(x => !string.IsNullOrEmpty(x.TransactionHash))
                    .FirstOrDefault(x => VBTCWithdrawalRequest.IsStillBlocking(x, Globals.LastBlock?.Height ?? 0, TimeUtil.GetTime()));
                if (existingRequest != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Active withdrawal already exists. Request Hash: {existingRequest.TransactionHash}" });

                // Validate balance
                var balResult = await Services.VBTCService.TryGetAvailableTransparentVbtcBalance(payload.SmartContractUID, payload.RequestorAddress);
                if (!balResult.success)
                    return JsonConvert.SerializeObject(new { Success = false, Message = balResult.error ?? "Balance lookup failed" });

                if (balResult.availableBalance < payload.Amount)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Insufficient balance. Available: {balResult.availableBalance}, Requested: {payload.Amount}" });

                var btcAddress = payload.BTCAddress.ToBTCAddressNormalize();
                // The chain's address rules for the request (on every vault), checked before anything is handed out to sign.
                var destinationError = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.DestinationRefusal(btcAddress, new[] { payload.SmartContractUID });
                if (destinationError != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = destinationError });

                // Build unsigned transaction. UniqueId is carried in tx.Data so the mined record's
                // OriginalUniqueId matches any RequestWithdrawalRaw pre-registration row and the
                // Save dedup updates that row instead of duplicating it. Consensus-safe: tx.Data is
                // free-form signed content and validators parse only the fields they know — old
                // nodes ignore the extra field.
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCWithdrawalRequest()",
                    ContractUID = payload.SmartContractUID,
                    RequestorAddress = payload.RequestorAddress,
                    BTCAddress = btcAddress,
                    Amount = payload.Amount,
                    FeeRate = payload.FeeRate,
                    UniqueId = !string.IsNullOrEmpty(payload.UniqueId) ? payload.UniqueId : null
                });

                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = payload.RequestorAddress,
                    ToAddress = payload.RequestorAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(payload.RequestorAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = txData
                };

                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();

                _pendingRawVbtcTxs[tx.Hash] = tx;

                var requestedSats = (long)(payload.Amount * VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.SatsPerBtc);
                var expectedPayoutSats = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExpectedPayoutSats(payload.SmartContractUID, requestedSats, Services.VBTCService.NextBlockHeight);
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = tx.Hash,
                    Timestamp = tx.Timestamp,
                    FromAddress = tx.FromAddress,
                    Fee = tx.Fee,
                    Nonce = tx.Nonce,
                    TransactionType = tx.TransactionType.ToString(),
                    // What is being signed: a wallet rebuilds the hash from these fields and shows the user the Data.
                    Data = tx.Data,
                    // What the vault would pay this request as it stands now, before the Bitcoin fee: less than the
                    // amount while the vault holds less Bitcoin than its holders are owed. The request is debited in
                    // full. The rest is recorded as owed to the requester and comes back as vBTC only if the vault
                    // later holds more than it owes, no sooner than the payment is buried on Bitcoin.
                    AmountSats = requestedSats,
                    ExpectedPayoutSats = expectedPayoutSats,
                    OwedBackSats = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExpectedReturnSats(requestedSats, expectedPayoutSats, Services.VBTCService.NextBlockHeight),
                    OwedBackPaidOnlyFromSurplus = true,
                    OwedBackNoSoonerThanBitcoinBlocks = VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.ShareReturnBlocks,
                    Message = "Sign the Hash field and submit via SendRawRequestWithdrawalTx."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Build an unsigned MULTI-CONTRACT VBTC_V2_WITHDRAWAL_REQUEST
        /// (Data.Function "VBTCWithdrawalRequestMultiV2()") for offline signing — the raw
        /// counterpart of RequestWithdrawalMulti, for wallets that hold their own keys.
        /// No local account or private key is needed: the wallet signs the returned Hash and
        /// submits it through the existing SendRawRequestWithdrawalTx.
        ///
        /// Supply Inputs explicitly (recommended: the wallet knows its own holdings, and the
        /// per-contract preflight here reads the STATE TREI, so it works for contracts this node
        /// holds no local record of). Omit Inputs to let the node auto-allocate, which can only
        /// see contracts in its LOCAL table.
        /// </summary>
        [HttpPost("GetRawRequestWithdrawalMultiTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetRawRequestWithdrawalMultiTxData([FromBody] VBTCWithdrawalMultiRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.RequestorAddress) || string.IsNullOrEmpty(payload.BTCAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "RequestorAddress and BTCAddress are required" });

                if (payload.RequestorAddress.StartsWith("xRBX"))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Reserve accounts cannot request BTC withdrawals. Move the vBTC to a normal VFX address first." });

                if (payload.TotalAmount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "TotalAmount must be greater than zero" });

                if (payload.TotalAmount != Math.Round(payload.TotalAmount, 8))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "TotalAmount cannot have more than 8 decimal places" });

                if (payload.FeeRate <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "FeeRate must be greater than zero" });

                // Caller-supplied allocation (preflighted against the state trei) or node-side plan.
                List<VBTCV2MultiWithdrawalInput> allocations;
                if (payload.Inputs != null && payload.Inputs.Any())
                {
                    var (allocOk, allocError) = await Services.VBTCService.ValidateWithdrawalAllocations(
                        payload.RequestorAddress, payload.Inputs, payload.TotalAmount, payload.FeeRate);
                    if (!allocOk)
                        return JsonConvert.SerializeObject(new { Success = false, Message = allocError });

                    allocations = payload.Inputs;
                }
                else
                {
                    var (planOk, planError, planned) = await Services.VBTCService.BuildWithdrawalAllocationPlan(
                        payload.RequestorAddress, payload.TotalAmount);
                    if (!planOk)
                        return JsonConvert.SerializeObject(new { Success = false, Message = planError });

                    allocations = planned;
                }

                // Each allocation pays its own Bitcoin fee (VbtcWithdrawalConcurrencyHeight fee floor).
                if (Services.VBTCService.WithdrawalConcurrencyActive(Services.VBTCService.NextBlockHeight))
                {
                    foreach (var allocation in allocations)
                    {
                        var floorError = Services.VBTCService.WithdrawalRequestFloorError(allocation.Amount, payload.FeeRate, $"Withdrawal share from contract {allocation.SCUID}", allocation.SCUID);
                        if (floorError != null)
                            return JsonConvert.SerializeObject(new { Success = false, Message = floorError });
                    }
                }

                var btcAddress = payload.BTCAddress.ToBTCAddressNormalize();
                // The chain's address rules for the request (on every vault), checked before anything is handed out to sign.
                var destinationError = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.DestinationRefusal(btcAddress, allocations.Select(a => (string?)a.SCUID));
                if (destinationError != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = destinationError });

                // One vault covers it — emit the SINGLE shape; identical on-chain result for one
                // contract.
                string txData;
                bool isMultiShape;
                if (allocations.Count == 1)
                {
                    isMultiShape = false;
                    txData = JsonConvert.SerializeObject(new
                    {
                        Function = "VBTCWithdrawalRequest()",
                        ContractUID = allocations[0].SCUID,
                        RequestorAddress = payload.RequestorAddress,
                        BTCAddress = btcAddress,
                        Amount = allocations[0].Amount,
                        FeeRate = payload.FeeRate,
                        UniqueId = !string.IsNullOrEmpty(payload.UniqueId) ? payload.UniqueId : null
                    });
                }
                else
                {
                    if (allocations.Count > Services.VBTCService.MaxMultiWithdrawalInputs)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Withdrawal would require {allocations.Count} contract inputs (max {Services.VBTCService.MaxMultiWithdrawalInputs}). Withdraw a smaller amount or split it across several requests." });

                    isMultiShape = true;
                    txData = Services.VBTCService.BuildMultiWithdrawalTxData(
                        payload.RequestorAddress, btcAddress, payload.TotalAmount, payload.FeeRate, allocations, payload.UniqueId);
                }

                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = payload.RequestorAddress,
                    ToAddress = payload.RequestorAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(payload.RequestorAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = txData
                };

                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();

                _pendingRawVbtcTxs[tx.Hash] = tx;

                var attestedContracts = allocations.Where(a => VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(a.SCUID)).Select(a => a.SCUID).ToList();
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = tx.Hash,
                    Timestamp = tx.Timestamp,
                    FromAddress = tx.FromAddress,
                    Fee = tx.Fee,
                    Nonce = tx.Nonce,
                    TransactionType = tx.TransactionType.ToString(),
                    // Verbatim signed content so an HSM can recompute Hash before signing (see the
                    // multi-transfer builder).
                    Data = tx.Data,
                    HashPreimage = tx.GetHashPreimage(),
                    Function = isMultiShape ? Services.VBTCService.MultiWithdrawalFunction : "VBTCWithdrawalRequest()",
                    IsMultiContract = isMultiShape,
                    Allocations = allocations,
                    // What each vault would pay its part as it stands now, before the Bitcoin fee: less than the part
                    // while that vault holds less Bitcoin than its holders are owed. Each part is debited in full. The
                    // rest is recorded as owed to the requester and comes back as vBTC only if that vault later holds
                    // more than it owes, no sooner than the payment is buried on Bitcoin.
                    ExpectedPayouts = allocations.Select(a =>
                    {
                        var partSats = (long)(a.Amount * VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.SatsPerBtc);
                        var payoutSats = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExpectedPayoutSats(a.SCUID, partSats, Services.VBTCService.NextBlockHeight);
                        return new { a.SCUID, AmountSats = partSats, ExpectedPayoutSats = payoutSats, OwedBackSats = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExpectedReturnSats(partSats, payoutSats, Services.VBTCService.NextBlockHeight) };
                    }).ToList(),
                    OwedBackPaidOnlyFromSurplus = true,
                    OwedBackNoSoonerThanBitcoinBlocks = VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.ShareReturnBlocks,
                    // Each allocated vault is paid out by its OWN Bitcoin transaction, so FeeRate is
                    // charged once per entry here — surfaced so the wallet can show the real cost.
                    BitcoinTransactions = allocations.Count,
                    TotalAmount = payload.TotalAmount,
                    Destination = btcAddress,
                    AttestedContracts = attestedContracts,
                    Message = MultiWithdrawalRequestMessage(allocations.Count, attestedContracts.Count, raw: true)
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// The per-contract shares a (possibly multi-contract) withdrawal REQUEST opened, with each
        /// share's completion state. A multi request mints one row per vault under a single REQUEST
        /// tx hash, and each is signed and paid out separately — this is how an offline wallet
        /// discovers which SmartContractUIDs to drive through
        /// PrepareCompleteWithdrawalRaw/ExecuteCompleteWithdrawalRaw, and which still remain.
        /// Rows appear once the REQUEST is MINED.
        /// </summary>
        [HttpGet("GetWithdrawalRequestShares/{withdrawalRequestHash}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public string GetWithdrawalRequestShares(string withdrawalRequestHash)
        {
            try
            {
                if (string.IsNullOrEmpty(withdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "WithdrawalRequestHash is required" });

                var rows = VBTCWithdrawalRequest.GetAllByTransactionHash(withdrawalRequestHash);
                if (!rows.Any())
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = $"No withdrawal shares found for {withdrawalRequestHash}. The REQUEST transaction may not be mined yet.",
                        WithdrawalRequestHash = withdrawalRequestHash,
                        Shares = Array.Empty<object>()
                    });

                var shares = rows.Select(r => new
                {
                    r.SmartContractUID,
                    r.Amount,
                    r.BTCDestination,
                    r.FeeRate,
                    r.IsCompleted,
                    // IsCompleted says the share is closed. Paid says Bitcoin was sent; Refunded that it was closed
                    // without payment and its vBTC returned (cancelled, expired, void, released).
                    Paid = r.IsCompleted && r.Status == VBTCWithdrawalStatus.Completed,
                    Refunded = r.IsCompleted && r.Status != VBTCWithdrawalStatus.Completed,
                    Status = r.Status.ToString(),
                    r.BTCTxHash,
                    r.RequestBlockHeight,
                    r.LastSigningFailureCode,
                    HasPinnedBuild = !string.IsNullOrEmpty(r.PinnedCoinsJson)
                }).ToList();

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    WithdrawalRequestHash = withdrawalRequestHash,
                    RequestorAddress = rows[0].RequestorAddress,
                    IsMultiContract = rows.Count > 1,
                    TotalAmount = rows.Sum(r => r.Amount),
                    ShareCount = rows.Count,
                    CompletedCount = rows.Count(r => r.IsCompleted),
                    AllComplete = rows.All(r => r.IsCompleted),
                    // "Complete" above means closed, whichever way. These say which way.
                    PaidCount = rows.Count(r => r.IsCompleted && r.Status == VBTCWithdrawalStatus.Completed),
                    RefundedCount = rows.Count(r => r.IsCompleted && r.Status != VBTCWithdrawalStatus.Completed),
                    AllPaid = rows.All(r => r.IsCompleted && r.Status == VBTCWithdrawalStatus.Completed),
                    Shares = shares
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Submit a pre-signed VBTC_V2_WITHDRAWAL_REQUEST transaction.
        /// </summary>
        [HttpPost("SendRawRequestWithdrawalTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SendRawRequestWithdrawalTx([FromBody] RawVBTCTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash) || string.IsNullOrWhiteSpace(body.Signature) || string.IsNullOrWhiteSpace(body.PublicKey))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Hash, Signature, and PublicKey are required" });

                if (!_pendingRawVbtcTxs.TryGetValue(body.Hash, out var pendingTx))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"No pending transaction found for hash {body.Hash}. Call GetRawRequestWithdrawalTxData first." });

                if (pendingTx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid TX type: {pendingTx.TransactionType}" });

                pendingTx.Signature = body.Signature;

                var (valid, reason) = await TransactionValidatorService.VerifyTX(pendingTx);
                if (!valid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction verification failed: {reason}" });

                // Claim the build only now that it is known-good. Removing it BEFORE verification
                // (the old order) meant a bad signature or fee shortfall destroyed the build, and the
                // corrected retry got a misleading "No pending transaction found". The atomic remove
                // also stops a concurrent duplicate submit of the same hash from broadcasting twice.
                // What every peer checks on receipt: with this sender's transactions already waiting it must not overspend.
                var waitingOverspend = TransactionData.PendingOverspendReason(pendingTx);
                if (waitingOverspend != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({waitingOverspend}). Submit it again once they are mined." });
                if (!_pendingRawVbtcTxs.TryRemove(body.Hash, out _))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction {body.Hash} was already submitted." });

                // Recorded in the wallet and charged only once this node's mempool has it: one it refuses is not relayed.
                var pooled = await TransactionData.AddToPool(pendingTx);
                if (pooled)
                {
                    await TransactionData.AddTxToWallet(pendingTx, true);
                    await AccountData.UpdateLocalBalance(pendingTx.FromAddress, pendingTx.Fee + pendingTx.Amount);
                }
                if (await TransactionData.RelayOwn(pendingTx, pooled) is { } notSent)
                    return JsonConvert.SerializeObject(new { Success = false, Hash = pendingTx.Hash, Message = TransactionData.NotSentMessage(pendingTx, notSent) });

                return JsonConvert.SerializeObject(new { Success = true, Hash = pendingTx.Hash, Message = "Withdrawal request transaction broadcast successfully." });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Complete Withdrawal Raw TX

        /// <summary>
        /// Build an unsigned VBTC_V2_WITHDRAWAL_COMPLETE blockchain transaction for offline signing.
        /// This is the final step in the web wallet withdrawal flow — after the wallet has broadcast
        /// the FROST-signed BTC transaction, it calls this to record the completion on the VFX chain.
        /// No local account lookup is performed; the wallet signs the TX offline.
        /// </summary>
        [HttpPost("GetRawCompleteWithdrawalTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetRawCompleteWithdrawalTxData([FromBody] RawCompleteWithdrawalTxPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID is required" });

                if (string.IsNullOrEmpty(payload.FromAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "FromAddress is required" });

                if (string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "WithdrawalRequestHash is required" });

                if (string.IsNullOrEmpty(payload.BTCTransactionHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "BTCTransactionHash is required" });

                if (payload.Amount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                if (string.IsNullOrEmpty(payload.BTCDestination))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "BTCDestination is required" });

                // A vault the chain watches: its signers pay the withdrawal and Bitcoin completes it. Nothing is signed
                // or recorded from here; the answer says where the withdrawal stands.
                var attestedAnswer = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.CompletionAnswer(payload.SmartContractUID, payload.WithdrawalRequestHash);
                if (attestedAnswer != null)
                    return JsonConvert.SerializeObject(attestedAnswer);

                // A vault the chain does not watch: its signers refuse every withdrawal of it, so nothing is built for one.
                if (FROST.FrostSigningAuthorization.UnwatchedVaultRefusal(payload.SmartContractUID) is { } unwatched)
                    return JsonConvert.SerializeObject(new { Success = false, Message = unwatched });

                // Reclaim: a tx that took back a withheld withdrawal's coins is completed only once it confirms —
                // until then the withheld tx can still replace it, and a mined completion would stand unpaid.
                var completingRow = VBTCWithdrawalRequest.GetByTransactionHash(payload.WithdrawalRequestHash, payload.SmartContractUID);
                if (!string.IsNullOrEmpty(completingRow?.CompleteAfterBtcTxId)
                    && string.Equals(completingRow.CompleteAfterBtcTxId, payload.BTCTransactionHash, StringComparison.OrdinalIgnoreCase))
                {
                    // The same two-host agreement as the node's own deferred completion.
                    var confirmations = await Services.BitcoinTransactionService.GetAgreedConfirmations(payload.BTCTransactionHash);
                    if (!(confirmations >= 1))
                        return JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"{Services.VBTCService.AwaitingConfirmationMarker} Bitcoin transaction {payload.BTCTransactionHash} has not confirmed yet ({(confirmations == 0 ? "in the mempool" : "not seen in a block by two servers")}). This withdrawal takes back coins a withheld withdrawal was holding, so complete it after the first confirmation.",
                            CompleteAfterConfirmation = true
                        });
                }

                // Build transaction data (same format as VBTCService.CompleteWithdrawal uses)
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCWithdrawalComplete()",
                    ContractUID = payload.SmartContractUID,
                    WithdrawalRequestHash = payload.WithdrawalRequestHash,
                    BTCTransactionHash = payload.BTCTransactionHash,
                    Amount = payload.Amount,
                    Destination = payload.BTCDestination
                });

                // Build unsigned transaction — self-transaction recording the withdrawal completion
                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = payload.FromAddress,
                    ToAddress = payload.FromAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(payload.FromAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE,
                    Data = txData
                };

                // Withdrawal-complete transactions are fee-free (matches VBTCService.CompleteWithdrawal)
                tx.Fee = 0M.ToNormalizeDecimal();
                tx.Build();

                _pendingRawVbtcTxs[tx.Hash] = tx;

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = tx.Hash,
                    Timestamp = tx.Timestamp,
                    FromAddress = tx.FromAddress,
                    Fee = tx.Fee,
                    Nonce = tx.Nonce,
                    TransactionType = tx.TransactionType.ToString(),
                    // What is being signed: a wallet rebuilds the hash from these fields and shows the user the Data.
                    Data = tx.Data,
                    Message = "Sign the Hash field with your private key (ECDSA secp256k1) and submit via SendRawCompleteWithdrawalTx."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Submit a pre-signed VBTC_V2_WITHDRAWAL_COMPLETE transaction.
        /// This records the withdrawal completion on the VFX chain after the BTC transaction has been broadcast.
        /// </summary>
        [HttpPost("SendRawCompleteWithdrawalTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SendRawCompleteWithdrawalTx([FromBody] RawVBTCTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash) || string.IsNullOrWhiteSpace(body.Signature) || string.IsNullOrWhiteSpace(body.PublicKey))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Hash, Signature, and PublicKey are required" });

                if (!_pendingRawVbtcTxs.TryGetValue(body.Hash, out var pendingTx))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"No pending transaction found for hash {body.Hash}. Call GetRawCompleteWithdrawalTxData first." });

                if (pendingTx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid TX type: {pendingTx.TransactionType}" });

                pendingTx.Signature = body.Signature;

                var (valid, reason) = await TransactionValidatorService.VerifyTX(pendingTx);
                if (!valid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction verification failed: {reason}" });

                // Claim the build only now that it is known-good. Removing it BEFORE verification
                // (the old order) meant a bad signature or fee shortfall destroyed the build, and the
                // corrected retry got a misleading "No pending transaction found". The atomic remove
                // also stops a concurrent duplicate submit of the same hash from broadcasting twice.
                // What every peer checks on receipt: with this sender's transactions already waiting it must not overspend.
                var waitingOverspend = TransactionData.PendingOverspendReason(pendingTx);
                if (waitingOverspend != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({waitingOverspend}). Submit it again once they are mined." });
                if (!_pendingRawVbtcTxs.TryRemove(body.Hash, out _))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction {body.Hash} was already submitted." });

                // Recorded in the wallet and charged only once this node's mempool has it: one it refuses is not relayed.
                var pooled = await TransactionData.AddToPool(pendingTx);
                if (pooled)
                {
                    await TransactionData.AddTxToWallet(pendingTx, true);
                    await AccountData.UpdateLocalBalance(pendingTx.FromAddress, pendingTx.Fee + pendingTx.Amount);
                }
                if (await TransactionData.RelayOwn(pendingTx, pooled) is { } notSent)
                    return JsonConvert.SerializeObject(new { Success = false, Hash = pendingTx.Hash, Message = TransactionData.NotSentMessage(pendingTx, notSent) });

                return JsonConvert.SerializeObject(new { Success = true, Hash = pendingTx.Hash, Message = "Withdrawal completion transaction broadcast successfully." });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Cancel Withdrawal Raw TX

        /// <summary>
        /// Build an unsigned VBTC_V2_WITHDRAWAL_CANCEL blockchain transaction for offline signing.
        /// </summary>
        [HttpPost("GetRawCancelWithdrawalTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetRawCancelWithdrawalTxData([FromBody] VBTCWithdrawalCancelTxPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.RequestorAddress) ||
                    string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });

                // Verify the withdrawal request exists and belongs to this user (contract-scoped:
                // each vault's share of a multi-contract withdrawal cancels independently)
                var existingRequest = VBTCWithdrawalRequest.GetByTransactionHash(payload.WithdrawalRequestHash, payload.SmartContractUID);
                if (existingRequest == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Withdrawal request not found: {payload.WithdrawalRequestHash}" });

                if (existingRequest.RequestorAddress != payload.RequestorAddress)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Only the original requestor can cancel." });

                if (existingRequest.IsCompleted)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Cannot cancel an already completed withdrawal." });

                // Build unsigned transaction
                var txData = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCWithdrawalCancel()",
                    ContractUID = payload.SmartContractUID,
                    WithdrawalRequestHash = payload.WithdrawalRequestHash
                });

                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = payload.RequestorAddress,
                    ToAddress = payload.RequestorAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(payload.RequestorAddress),
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                    Data = txData
                };

                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();

                // A vault the chain watches: say now, before the wallet signs, when this cancel cannot be accepted
                // (its Bitcoin transaction is already fixed and may be signed).
                var attestedCancel = VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(payload.SmartContractUID);
                if (attestedCancel)
                {
                    var refusal = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.Refusal(tx);
                    if (refusal != null)
                        return JsonConvert.SerializeObject(new { Success = false, Attested = true, Message = refusal, Withdrawal = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Withdrawal(payload.SmartContractUID, payload.WithdrawalRequestHash) });
                }

                _pendingRawVbtcTxs[tx.Hash] = tx;

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = tx.Hash,
                    Timestamp = tx.Timestamp,
                    FromAddress = tx.FromAddress,
                    Fee = tx.Fee,
                    Nonce = tx.Nonce,
                    TransactionType = tx.TransactionType.ToString(),
                    // What is being signed: a wallet rebuilds the hash from these fields and shows the user the Data.
                    Data = tx.Data,
                    Attested = attestedCancel,
                    Message = attestedCancel
                        ? "Sign the Hash field and submit via SendRawCancelWithdrawalTx. When it is mined the withdrawal is closed and its vBTC returned at once; no vote is held."
                        : "Sign the Hash field and submit via SendRawCancelWithdrawalTx."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Submit a pre-signed VBTC_V2_WITHDRAWAL_CANCEL transaction.
        /// </summary>
        [HttpPost("SendRawCancelWithdrawalTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SendRawCancelWithdrawalTx([FromBody] RawVBTCTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash) || string.IsNullOrWhiteSpace(body.Signature) || string.IsNullOrWhiteSpace(body.PublicKey))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Hash, Signature, and PublicKey are required" });

                if (!_pendingRawVbtcTxs.TryGetValue(body.Hash, out var pendingTx))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"No pending transaction found for hash {body.Hash}. Call GetRawCancelWithdrawalTxData first." });

                if (pendingTx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_CANCEL)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid TX type: {pendingTx.TransactionType}" });

                pendingTx.Signature = body.Signature;

                var (valid, reason) = await TransactionValidatorService.VerifyTX(pendingTx);
                if (!valid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction verification failed: {reason}" });

                // Claim the build only now that it is known-good. Removing it BEFORE verification
                // (the old order) meant a bad signature or fee shortfall destroyed the build, and the
                // corrected retry got a misleading "No pending transaction found". The atomic remove
                // also stops a concurrent duplicate submit of the same hash from broadcasting twice.
                // What every peer checks on receipt: with this sender's transactions already waiting it must not overspend.
                var waitingOverspend = TransactionData.PendingOverspendReason(pendingTx);
                if (waitingOverspend != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({waitingOverspend}). Submit it again once they are mined." });
                if (!_pendingRawVbtcTxs.TryRemove(body.Hash, out _))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction {body.Hash} was already submitted." });

                // Recorded in the wallet and charged only once this node's mempool has it: one it refuses is not relayed.
                var pooled = await TransactionData.AddToPool(pendingTx);
                if (pooled)
                {
                    await TransactionData.AddTxToWallet(pendingTx, true);
                    await AccountData.UpdateLocalBalance(pendingTx.FromAddress, pendingTx.Fee + pendingTx.Amount);
                }
                if (await TransactionData.RelayOwn(pendingTx, pooled) is { } notSent)
                    return JsonConvert.SerializeObject(new { Success = false, Hash = pendingTx.Hash, Message = TransactionData.NotSentMessage(pendingTx, notSent) });

                return JsonConvert.SerializeObject(new { Success = true, Hash = pendingTx.Hash, Message = "Withdrawal cancel transaction broadcast successfully." });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region S3C vault move (Attestation.BtcVaultKeys.S3CMove)

        /// <summary>
        /// Open the move of an S3C vault's key, signed by its owner's account on this node: the key is due from the block the
        /// request is mined in. Refused while a withdrawal of the vault is pinned. Then call LeadS3CVaultMove. A web wallet
        /// uses GetRawS3CVaultMoveTxData / SendRawS3CVaultMoveTx.
        /// </summary>
        [HttpPost("RequestS3CVaultMove")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> RequestS3CVaultMove([FromBody] VBTCS3CVaultMovePayload payload)
        {
            if (payload == null || string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.OwnerAddress))
                return JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID and OwnerAddress are required" });
            var (ok, result) = await Services.VBTCService.RequestS3CVaultMove(payload.SmartContractUID, payload.OwnerAddress, MoveTargets(payload));
            return JsonConvert.SerializeObject(ok ? new { Success = true, Message = "Move request broadcast. Once it is mined, call LeadS3CVaultMove.", Hash = result } : new { Success = false, Message = result, Hash = (string?)null });
        }

        /// <summary>
        /// Lead the key ceremony that moves an S3C vault whose move is open, as its owner on this node, among the S3C
        /// validators this node is configured with, and submit the re-key. Once the chain records the new key, the old key's
        /// holders sweep its coins to it; if too few of them remain to sign, no sweep can be signed and the coins stay.
        /// </summary>
        [HttpPost("LeadS3CVaultMove")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> LeadS3CVaultMove([FromBody] VBTCS3CVaultMovePayload payload)
        {
            if (payload == null || string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.OwnerAddress))
                return JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID and OwnerAddress are required" });
            var (ok, result) = await Services.VBTCService.LeadS3CVaultMove(payload.SmartContractUID, payload.OwnerAddress);
            return JsonConvert.SerializeObject(ok ? new { Success = true, Message = "Re-key submitted: the vault's new key is recorded when it is mined.", Hash = result } : new { Success = false, Message = result, Hash = (string?)null });
        }

        /// <summary>The S3C validators a move names: the payload's, or this node's configured S3C pool.</summary>
        private static List<string> MoveTargets(VBTCS3CVaultMovePayload payload) =>
            payload.To is { Count: > 0 } to ? to : Services.S3CService.GetValidatorsForCeremony().Select(v => v.ValidatorAddress).ToList();

        /// <summary>
        /// For an owner whose wallet signs elsewhere: what to sign so that this node leads the key ceremony of an open move of
        /// its S3C vault. The ceremony runs under the UID the chain reserved for the vault's next key (CeremonyId), once, among
        /// exactly the S3C validators the move names. Sign StartMessage, ShareDistributionMessage and DelegationMessage (which
        /// lets this node's single-use coordinator key sign the ceremony's starts and round messages for that UID only) and
        /// submit them with ExecuteS3CVaultMoveRaw.
        /// </summary>
        [HttpPost("PrepareS3CVaultMoveRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public string PrepareS3CVaultMoveRaw([FromBody] VBTCS3CVaultMovePayload payload)
        {
            try
            {
                if (payload == null || string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.OwnerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID and OwnerAddress are required" });
                var vault = Services.VBTCChainView.GetVault(payload.SmartContractUID);
                if (vault == null || !vault.Feature.IsS3C || !string.Equals(vault.OwnerAddress, payload.OwnerAddress, StringComparison.Ordinal))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Only the owner of an S3C vault in state moves its key." });
                var key = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(payload.SmartContractUID);
                if (key == null || !(key.MoveRequestedAtVfxHeight > 0) || key.RekeyDueSinceVfxHeight <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "No move of this vault is open: send its move request first and wait until it is mined." });
                if (!string.Equals(key.MoveRequestedBy, payload.OwnerAddress, StringComparison.Ordinal))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "This move was opened by an earlier owner of the vault: send a move request of your own first." });
                var next = Services.VBTCService.NextBlockHeight;
                var keyUid = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.NewKeyUid(key, payload.OwnerAddress);
                var startTimestamp = TimeUtil.GetTime();
                var signedStarts = VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.StartSignedActive(next);
                var coordinator = signedStarts ? VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.NewFor(keyUid)?.Address : null;
                if (signedStarts && coordinator == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = CoordinatorKeysFull });
                var sessionId = RawCeremonySessionId(payload.OwnerAddress, next, coordinator);
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Sign StartMessage, ShareDistributionMessage and DelegationMessage with the owner's key and submit them via ExecuteS3CVaultMoveRaw.",
                    CeremonyId = keyUid, SessionId = sessionId, OwnerAddress = payload.OwnerAddress, CoordinatorAddress = coordinator,
                    StartMessage = $"{sessionId}.{payload.OwnerAddress}.{startTimestamp}", StartTimestamp = startTimestamp,
                    ShareDistributionMessage = $"{sessionId}.{payload.OwnerAddress}.{startTimestamp + 1}", ShareDistributionTimestamp = startTimestamp + 1,
                    DelegationMessage = coordinator == null ? null
                        : VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, keyUid, coordinator),
                });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }); }
        }

        /// <summary>
        /// Runs the key ceremony of an open S3C vault move with what the owner signed for PrepareS3CVaultMoveRaw, and submits
        /// the re-key. Answered when the ceremony ends.
        /// </summary>
        [HttpPost("ExecuteS3CVaultMoveRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> ExecuteS3CVaultMoveRaw([FromBody] ExecuteS3CVaultMoveRawPayload payload)
        {
            try
            {
                if (payload == null || string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.OwnerAddress) || string.IsNullOrEmpty(payload.CeremonyId)
                    || string.IsNullOrEmpty(payload.SessionId) || string.IsNullOrEmpty(payload.StartSignature) || string.IsNullOrEmpty(payload.ShareDistributionSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "All fields are required" });
                if (!SignatureService.VerifySignature(payload.OwnerAddress, $"{payload.SessionId}.{payload.OwnerAddress}.{payload.StartTimestamp}", payload.StartSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid start signature" });
                if (!SignatureService.VerifySignature(payload.OwnerAddress, $"{payload.SessionId}.{payload.OwnerAddress}.{payload.ShareDistributionTimestamp}", payload.ShareDistributionSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid share distribution signature" });
                VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKey? coordinator = null;
                if (VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.StartSignedActive(Services.VBTCService.NextBlockHeight))
                {
                    coordinator = VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.Peek(payload.CeremonyId);
                    if (coordinator == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = "No coordinator key is waiting for this ceremony: call PrepareS3CVaultMoveRaw again (a key is kept for an hour)." });
                    if (string.IsNullOrEmpty(payload.DelegationSignature) || !SignatureService.VerifySignature(payload.OwnerAddress,
                            VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, payload.CeremonyId, coordinator.Address),
                            payload.DelegationSignature))
                        return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid delegation signature" });
                    if (!VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.Claim(payload.CeremonyId, coordinator))
                        return JsonConvert.SerializeObject(new { Success = false, Message = "This ceremony's coordinator key was taken by another request." });
                }
                var (ok, result) = await Services.VBTCService.LeadS3CVaultMove(payload.SmartContractUID, payload.OwnerAddress, new VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth
                {
                    SessionId = payload.SessionId, StartSignature = payload.StartSignature, StartTimestamp = payload.StartTimestamp,
                    ShareDistributionSignature = payload.ShareDistributionSignature, ShareDistributionTimestamp = payload.ShareDistributionTimestamp,
                    DelegationSignature = coordinator == null ? null : payload.DelegationSignature, Coordinator = coordinator,
                }, payload.CeremonyId);
                return JsonConvert.SerializeObject(ok ? new { Success = true, Message = "Re-key submitted: the vault's new key is recorded when it is mined.", Hash = result } : new { Success = false, Message = result, Hash = (string?)null });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }); }
        }

        /// <summary>Build an unsigned move request of an S3C vault for offline signing by its owner. Submit with SendRawS3CVaultMoveTx.</summary>
        [HttpPost("GetRawS3CVaultMoveTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public string GetRawS3CVaultMoveTxData([FromBody] VBTCS3CVaultMovePayload payload)
        {
            try
            {
                if (payload == null || string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.OwnerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID and OwnerAddress are required" });
                var tx = Services.VBTCService.BuildS3CVaultMoveTx(payload.SmartContractUID, payload.OwnerAddress, MoveTargets(payload));
                // Before the wallet signs: the same rule block validation applies.
                if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MoveRequestRefusal(tx, (Globals.LastBlock?.Height ?? 0) + 1) is { } refusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = refusal });
                _pendingRawVbtcTxs[tx.Hash] = tx;
                return JsonConvert.SerializeObject(new
                {
                    Success = true, Hash = tx.Hash, Timestamp = tx.Timestamp, FromAddress = tx.FromAddress, ToAddress = tx.ToAddress, Amount = tx.Amount,
                    Fee = tx.Fee, Nonce = tx.Nonce, TransactionType = tx.TransactionType.ToString(), TransactionTypeId = (int)tx.TransactionType, Data = tx.Data,
                    Message = "Sign the Hash field and submit via SendRawS3CVaultMoveTx."
                });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }); }
        }

        /// <summary>Submit a move request built by GetRawS3CVaultMoveTxData and signed by the vault's owner.</summary>
        [HttpPost("SendRawS3CVaultMoveTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SendRawS3CVaultMoveTx([FromBody] RawVBTCTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash) || string.IsNullOrWhiteSpace(body.Signature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Hash and Signature are required" });
                if (!_pendingRawVbtcTxs.TryGetValue(body.Hash, out var pendingTx))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"No pending transaction found for hash {body.Hash}. Call GetRawS3CVaultMoveTxData first." });
                if (pendingTx.TransactionType != TransactionType.VBTC_V2_S3C_VAULT_MOVE)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid TX type: {pendingTx.TransactionType}" });
                pendingTx.Signature = body.Signature;
                var (valid, reason) = await TransactionValidatorService.VerifyTX(pendingTx);
                if (!valid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction verification failed: {reason}" });
                var waitingOverspend = TransactionData.PendingOverspendReason(pendingTx);
                if (waitingOverspend != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({waitingOverspend}). Submit it again once they are mined." });
                if (!_pendingRawVbtcTxs.TryRemove(body.Hash, out _))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction {body.Hash} was already submitted." });
                if (await TransactionData.SubmitOwnTransaction(pendingTx, pendingTx.FromAddress, pendingTx.Fee + pendingTx.Amount, waitForAPeer: true) is { } notTaken)
                    return JsonConvert.SerializeObject(new { Success = false, Message = notTaken });
                return JsonConvert.SerializeObject(new { Success = true, Hash = pendingTx.Hash, Message = "Move request broadcast. Once it is mined, the owner leads the key ceremony (LeadS3CVaultMove on a node holding its key)." });
            }
            catch (Exception ex) { return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }); }
        }

        #endregion

        #region Withdrawal Fee Bump Raw TX (vaults the chain watches)

        /// <summary>
        /// Build an unsigned VBTC_V2_COIN_PIN transaction for offline signing: the requester of a pinned withdrawal
        /// that is not confirming asks for a higher Bitcoin fee rate. The chain then fixes a replacement that spends
        /// the same coins, with the higher fee taken out of the withdrawal's own amount; whichever of the
        /// withdrawal's transactions Bitcoin confirms completes it. Only for vaults the chain watches.
        /// </summary>
        [HttpPost("GetRawBumpWithdrawalFeeTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetRawBumpWithdrawalFeeTxData([FromBody] VBTCWithdrawalFeeBumpPayload payload) => RawFeeBumpTxData(payload, release: false);

        /// <summary>
        /// Build an unsigned VBTC_V2_COIN_PIN transaction for offline signing that gives a pinned withdrawal up (a
        /// release): the chain fixes a Bitcoin transaction that returns the withdrawal's coins to the vault. When
        /// Bitcoin shows it the withdrawal is closed and the vBTC refunded to its requester, less that transaction's
        /// Bitcoin fee; the requester can then withdraw again. If a payment of the withdrawal confirms first, it is
        /// paid as usual. FeeRate must be above the rate the withdrawal's newest transaction pays. Submit the signed
        /// hash with SendRawReleaseWithdrawalTx. Only for vaults the chain watches.
        /// </summary>
        [HttpPost("GetRawReleaseWithdrawalTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetRawReleaseWithdrawalTxData([FromBody] VBTCWithdrawalFeeBumpPayload payload) => RawFeeBumpTxData(payload, release: true);

        private async Task<string> RawFeeBumpTxData(VBTCWithdrawalFeeBumpPayload payload, bool release)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });
                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.RequestorAddress) ||
                    string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });
                if (payload.FeeRate <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Fee rate must be greater than zero" });

                var tx = Services.VBTCService.BuildWithdrawalFeeBumpTx(payload.SmartContractUID, payload.RequestorAddress, payload.WithdrawalRequestHash, payload.FeeRate, release);
                // Before the wallet signs: the same rule block validation applies.
                var refusal = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.Refusal(tx);
                if (refusal != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = refusal, Withdrawal = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Withdrawal(payload.SmartContractUID, payload.WithdrawalRequestHash) });

                _pendingRawVbtcTxs[tx.Hash] = tx;

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = tx.Hash,
                    Timestamp = tx.Timestamp,
                    FromAddress = tx.FromAddress,
                    ToAddress = tx.ToAddress,
                    Amount = tx.Amount,
                    Fee = tx.Fee,
                    Nonce = tx.Nonce,
                    TransactionType = tx.TransactionType.ToString(),
                    TransactionTypeId = (int)tx.TransactionType,
                    Data = tx.Data,
                    Message = release ? "Sign the Hash field and submit via SendRawReleaseWithdrawalTx." : "Sign the Hash field and submit via SendRawBumpWithdrawalFeeTx."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Submit a pre-signed VBTC_V2_COIN_PIN (withdrawal fee bump) transaction.
        /// </summary>
        [HttpPost("SendRawBumpWithdrawalFeeTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> SendRawBumpWithdrawalFeeTx([FromBody] RawVBTCTxSubmission body) => SendRawFeeBumpTx(body, release: false);

        /// <summary>
        /// Submit a pre-signed VBTC_V2_COIN_PIN transaction that gives a withdrawal up (built by GetRawReleaseWithdrawalTxData).
        /// </summary>
        [HttpPost("SendRawReleaseWithdrawalTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> SendRawReleaseWithdrawalTx([FromBody] RawVBTCTxSubmission body) => SendRawFeeBumpTx(body, release: true);

        private async Task<string> SendRawFeeBumpTx(RawVBTCTxSubmission body, bool release)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash) || string.IsNullOrWhiteSpace(body.Signature) || string.IsNullOrWhiteSpace(body.PublicKey))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Hash, Signature, and PublicKey are required" });

                if (!_pendingRawVbtcTxs.TryGetValue(body.Hash, out var pendingTx))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"No pending transaction found for hash {body.Hash}. Call {(release ? "GetRawReleaseWithdrawalTxData" : "GetRawBumpWithdrawalFeeTxData")} first." });

                if (pendingTx.TransactionType != TransactionType.VBTC_V2_COIN_PIN)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid TX type: {pendingTx.TransactionType}" });
                // Each route submits what its own build route made: a wallet that asked for a fee bump does not send a release by mistake, or the reverse.
                var builtAsRelease = pendingTx.Data != null && pendingTx.Data.Contains(VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ReleaseFunction);
                if (builtAsRelease != release)
                    return JsonConvert.SerializeObject(new { Success = false, Message = builtAsRelease ? "This transaction is a release; submit it with SendRawReleaseWithdrawalTx." : "This transaction is a fee bump; submit it with SendRawBumpWithdrawalFeeTx." });

                pendingTx.Signature = body.Signature;

                var (valid, reason) = await TransactionValidatorService.VerifyTX(pendingTx);
                if (!valid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction verification failed: {reason}" });

                // Claimed only once it is known-good, so a bad signature does not destroy the build (as for the other raw routes).
                // What every peer checks on receipt: with this sender's transactions already waiting it must not overspend.
                var waitingOverspend = TransactionData.PendingOverspendReason(pendingTx);
                if (waitingOverspend != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({waitingOverspend}). Submit it again once they are mined." });
                if (!_pendingRawVbtcTxs.TryRemove(body.Hash, out _))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction {body.Hash} was already submitted." });

                // Recorded in the wallet and charged only once this node's mempool has it: one it refuses is not relayed.
                var pooled = await TransactionData.AddToPool(pendingTx);
                if (pooled)
                {
                    await TransactionData.AddTxToWallet(pendingTx, true);
                    await AccountData.UpdateLocalBalance(pendingTx.FromAddress, pendingTx.Fee + pendingTx.Amount);
                }
                if (await TransactionData.RelayOwn(pendingTx, pooled) is { } notSent)
                    return JsonConvert.SerializeObject(new { Success = false, Hash = pendingTx.Hash, Message = TransactionData.NotSentMessage(pendingTx, notSent) });

                return JsonConvert.SerializeObject(new
                {
                    Success = true, Hash = pendingTx.Hash,
                    Message = release
                        ? "Release transaction broadcast. When it is mined the Bitcoin transaction that returns the withdrawal's coins to the vault is fixed and the vault's signers sign it; the vBTC is refunded, less its Bitcoin fee, when Bitcoin has confirmed it."
                        : "Fee bump transaction broadcast. When it is mined the replacement Bitcoin transaction is fixed and the vault's signers sign it."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region MPC Ceremony Raw (DKG with Pre-Signed Auth)

        /// <summary>
        /// A session id for a web wallet's ceremony, whose starts name its owner as their leader. From the signed-start height
        /// it is tagged with the owner (<see cref="VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.NewSessionId"/>): a
        /// participant then takes it only from a start of that leader signed in full by the owner or its coordinator, so
        /// another leader's start under the id cannot take it first. Below the height an untagged id, which starts without
        /// a full signature may still use.
        /// </summary>
        /// <param name="coordinatorAddress">The coordinator key the owner delegates to, when there is one: its tag is in the id.</param>
        internal static string RawCeremonySessionId(string ownerAddress, long height, string? coordinatorAddress = null) =>
            VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.StartSignedActive(height)
                ? VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.NewSessionId(ownerAddress, coordinatorAddress)
                : Guid.NewGuid().ToString();

        /// <summary>
        /// Prepare an MPC ceremony for web wallet use. Probes validators, generates session IDs,
        /// and returns the exact messages the web wallet must sign for leader authentication.
        /// Call this first, sign the messages client-side, then call ExecuteMPCCeremonyRaw.
        /// </summary>
        internal const string CoordinatorKeysFull = "This node has as many vault preparations waiting as it keeps; try again later (each waits an hour at most).";

        [HttpPost("PrepareMPCCeremonyRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> PrepareMPCCeremonyRaw([FromBody] PrepareMPCCeremonyRawPayload payload)
        {
            try
            {
                if (payload == null || string.IsNullOrEmpty(payload.OwnerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "OwnerAddress is required" });
                if (payload.PriorityFee is { } chosenFee && VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.ChoiceRefusal(chosenFee) is { } chosenRefusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = chosenRefusal });

                // Anti-spam: check for existing active ceremony
                var existingActive = _ceremonies.Values.FirstOrDefault(c =>
                    c.OwnerAddress == payload.OwnerAddress && !IsCeremonyTerminal(c.Status));
                if (existingActive != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Active ceremony already in progress.", ExistingCeremonyId = existingActive.CeremonyId });

                // A full store of waiting coordinator keys refuses a new preparation before any validator is probed: no
                // waiting key is dropped to make room (a user who signed for it could no longer execute).
                if (VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.StartSignedActive(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight)
                    && !VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.HasRoom())
                    return JsonConvert.SerializeObject(new { Success = false, Message = CoordinatorKeysFull });

                // Probe validators
                var allValidators = VerifiedXCore.Services.ValidatorBond.CeremonyEligible(Services.VBTCValidatorRegistry.GetPublicValidators(), (Globals.LastBlock?.Height ?? 0) + 1);   // S3C §7.1: exclusion-only (public mints never use S3C validators); NEW-26 (follow-up): funded only
                if (allValidators == null || !allValidators.Any())
                    return JsonConvert.SerializeObject(new { Success = false, Message = "No active validators available" });

                var activeValidators = await Services.FrostMPCService.ProbeValidatorReachability(allValidators);
                if (activeValidators.Count < 3)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Insufficient reachable validators ({activeValidators.Count}/{allValidators.Count})" });
                var rawShortfall = FrostDkgAttestation.PreCeremonyShortfall(activeValidators.Count, false, 0); // NEW-26 (follow-up)
                if (rawShortfall != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = rawShortfall });

                var threshold = FrostDkgAttestation.CreationThresholdPercent(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight, isS3C: false); // the percentage the ceremony is asked for

                // Generate ceremony ID (the contract UID); the session ID follows the coordinator key, whose tag it carries
                var ceremonyId = FrostDkgAttestation.NewContractUid(payload.OwnerAddress); // NEW-26: the contract UID


                // Sessions for reruns: a ceremony drops participants that fail it and runs again, and each run needs its
                // own session signed by the owner. Signing these is optional; without them the ceremony runs once.
                // From the signed-start height (TM-K1) every start is signed in full: the owner signs once more for each attempt,
                // delegating its starts and round messages to a single-use key this node makes for the ceremony. Each rerun
                // runs under its own vault UID, given here so the owner's delegation for it can name it. Below the height the
                // delegation is offered too, while half the store is free (FrostCoordinatorKeys.OptionalKeepFree): an owner that
                // signs it has its starts signed in full (where every participant takes such a start), so they rank for a
                // place in a full room; one that does not runs its ceremony signed by the owner alone, as before.
                var signedStarts = VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.StartSignedActive(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight);
                var coordinatorAddress = VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.NewFor(ceremonyId,
                    signedStarts ? 0 : VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.OptionalKeepFree)?.Address;
                if (signedStarts && coordinatorAddress == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = CoordinatorKeysFull });
                var sessionId = RawCeremonySessionId(payload.OwnerAddress, VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight, coordinatorAddress);

                // Generate timestamps for the leader auth messages
                var startTimestamp = TimeUtil.GetTime();
                var shareDistTimestamp = startTimestamp + 1; // Slightly different to avoid collision

                // Construct the exact messages the web wallet needs to sign
                var startMessage = $"{sessionId}.{payload.OwnerAddress}.{startTimestamp}";
                var shareDistMessage = $"{sessionId}.{payload.OwnerAddress}.{shareDistTimestamp}";
                string? DelegationFor(string uid) => coordinatorAddress == null ? null
                    : VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, uid, coordinatorAddress);
                var delegationMessage = DelegationFor(ceremonyId);
                var retrySessions = Enumerable.Range(1, Services.FrostMPCService.PreSignedAttemptsFor(signedStarts, allValidators.Count) - 1).Select(i =>
                {
                    var retrySessionId = RawCeremonySessionId(payload.OwnerAddress, VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight, coordinatorAddress);
                    var retryStart = startTimestamp + 2 * i;
                    var retryUid = coordinatorAddress != null ? FrostDkgAttestation.NewContractUid(payload.OwnerAddress) : null;
                    return new
                    {
                        SessionId = retrySessionId,
                        StartMessage = $"{retrySessionId}.{payload.OwnerAddress}.{retryStart}",
                        StartTimestamp = retryStart,
                        ShareDistributionMessage = $"{retrySessionId}.{payload.OwnerAddress}.{retryStart + 1}",
                        ShareDistributionTimestamp = retryStart + 1,
                        ContractUid = retryUid,
                        DelegationMessage = retryUid == null ? null : DelegationFor(retryUid),
                    };
                }).ToList();

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Sign both LeaderAuthMessages with your private key (ECDSA secp256k1) and submit via ExecuteMPCCeremonyRaw. " +
                        "Also sign the messages in RetrySessions and submit them, so the ceremony can rerun without validators that fail it." +
                        (delegationMessage == null ? "" : " Sign DelegationMessage too and submit it as DelegationSignature: it lets this node's single-use coordinator key sign this vault's ceremony starts and round messages.") +
                        " Optionally sign the Hash of each of PriorityFeeTransactions and submit all of them, in this order and each with its Signature, as PriorityFeeTransactions: if every validator's key ceremony places are taken, this node sends them (a fee of " +
                        $"{payload.PriorityFee ?? VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgPriorityFeePerPlace} VFX together, nothing sent) so the ceremony gets places; with free places they are never sent.",
                    DelegationMessage = delegationMessage,
                    // Sent only if validators' places are full (DkgPriorityFee); they lapse unsent once the owner sends anything else.
                    PriorityFeeTransactions = VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.Templates(payload.OwnerAddress, payload.PriorityFee),
                    CoordinatorAddress = coordinatorAddress,
                    CeremonyId = ceremonyId,
                    SessionId = sessionId,
                    OwnerAddress = payload.OwnerAddress,
                    ValidatorCount = activeValidators.Count,
                    Threshold = threshold,
                    // Messages to sign
                    StartMessage = startMessage,
                    StartTimestamp = startTimestamp,
                    ShareDistributionMessage = shareDistMessage,
                    ShareDistributionTimestamp = shareDistTimestamp,
                    RetrySessions = retrySessions
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Execute an MPC ceremony using pre-signed leader authentication.
        /// The web wallet must have called PrepareMPCCeremonyRaw first and signed the returned messages.
        /// </summary>
        [HttpPost("ExecuteMPCCeremonyRaw")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> ExecuteMPCCeremonyRaw([FromBody] ExecuteMPCCeremonyRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.OwnerAddress) || string.IsNullOrEmpty(payload.CeremonyId) ||
                    string.IsNullOrEmpty(payload.SessionId) || string.IsNullOrEmpty(payload.StartSignature) ||
                    string.IsNullOrEmpty(payload.ShareDistributionSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "All fields are required" });

                // Verify the start signature is valid for the owner address
                var startMessage = $"{payload.SessionId}.{payload.OwnerAddress}.{payload.StartTimestamp}";
                if (!SignatureService.VerifySignature(payload.OwnerAddress, startMessage, payload.StartSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid start signature" });

                // Verify the share distribution signature
                var shareDistMessage = $"{payload.SessionId}.{payload.OwnerAddress}.{payload.ShareDistributionTimestamp}";
                if (!SignatureService.VerifySignature(payload.OwnerAddress, shareDistMessage, payload.ShareDistributionSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid share distribution signature" });

                // Optional priority fee (see PrepareMPCCeremonyRaw): held, and sent only if validators' places are full.
                var signedFee = payload.PriorityFeeTransactions is { Count: > 0 } ? payload.PriorityFeeTransactions : null;
                foreach (var feeTx in signedFee?.Take(VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.MostTransactions) ?? Enumerable.Empty<Transaction>())
                    if (feeTx != null) VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.Normalize(feeTx);
                if (signedFee != null && VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.Refusal(signedFee, payload.OwnerAddress) is { } feeRefusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = feeRefusal });

                // Optional pre-signed sessions for reruns (see PrepareMPCCeremonyRaw).
                // No more of them than Prepare gives among the validators there are: each is three signatures to check here.
                var retries = (payload.RetrySessions ?? new List<RawCeremonySession>()).Take(Services.FrostMPCService.PreSignedAttemptsFor(
                    VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.StartSignedActive(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight),
                    VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.CeremonyValidatorsNow()) - 1).ToList();
                var retryAuths = new List<VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth>();
                foreach (var retry in retries)
                {
                    if (string.IsNullOrEmpty(retry.SessionId) || retry.SessionId == payload.SessionId
                        || !SignatureService.VerifySignature(payload.OwnerAddress, $"{retry.SessionId}.{payload.OwnerAddress}.{retry.StartTimestamp}", retry.StartSignature)
                        || !SignatureService.VerifySignature(payload.OwnerAddress, $"{retry.SessionId}.{payload.OwnerAddress}.{retry.ShareDistributionTimestamp}", retry.ShareDistributionSignature))
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid retry session signature ({retry.SessionId})" });
                    retryAuths.Add(new VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth
                    {
                        SessionId = retry.SessionId,
                        StartSignature = retry.StartSignature,
                        StartTimestamp = retry.StartTimestamp,
                        ShareDistributionSignature = retry.ShareDistributionSignature,
                        ShareDistributionTimestamp = retry.ShareDistributionTimestamp
                    });
                }

                // From the signed-start height (TM-K1): the owner's delegation to the coordinator key made at Prepare. Below it,
                // when the owner gave one: its starts are then signed in full where every participant takes such a start.
                (VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKey Key, string Signature)? delegation = null;
                var startsSigned = VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.StartSignedActive(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight);
                var coordinator = startsSigned || !string.IsNullOrEmpty(payload.DelegationSignature)
                    ? VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.Peek(payload.CeremonyId) : null;
                if (startsSigned && string.IsNullOrEmpty(payload.DelegationSignature))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "DelegationSignature is required: sign the DelegationMessage PrepareMPCCeremonyRaw returned." });
                if (startsSigned && coordinator == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "No coordinator key is waiting for this ceremony: call PrepareMPCCeremonyRaw again (a key is kept for an hour)." });
                // Below the height, a delegation with no key waiting for it runs the ceremony signed by the owner alone.
                if (coordinator != null && !string.IsNullOrEmpty(payload.DelegationSignature))
                {
                    if (!SignatureService.VerifySignature(payload.OwnerAddress,
                            VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, payload.CeremonyId, coordinator.Address),
                            payload.DelegationSignature))
                        return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid delegation signature" });
                    // Each rerun under the UID Prepare gave it, with the owner's delegation naming that UID.
                    foreach (var retry in retries)
                        if (string.IsNullOrEmpty(retry.ContractUid) || string.IsNullOrEmpty(retry.DelegationSignature)
                            || !SignatureService.VerifySignature(payload.OwnerAddress,
                                VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, retry.ContractUid, coordinator.Address),
                                retry.DelegationSignature))
                            return JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid delegation for retry session {retry.SessionId}" });
                    delegation = (coordinator, payload.DelegationSignature);
                }

                // Anti-spam checks
                var existingActive = _ceremonies.Values.FirstOrDefault(c =>
                    c.OwnerAddress == payload.OwnerAddress && !IsCeremonyTerminal(c.Status));
                if (existingActive != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Active ceremony already in progress.", ExistingCeremonyId = existingActive.CeremonyId });

                var activeCeremonyCount = _ceremonies.Values.Count(c => !IsCeremonyTerminal(c.Status));
                if (activeCeremonyCount >= MaxConcurrentCeremonies)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Maximum concurrent ceremony limit reached." });

                // Create ceremony state
                var ceremony = new MPCCeremonyState
                {
                    CeremonyId = payload.CeremonyId,
                    OwnerAddress = payload.OwnerAddress,
                    Status = CeremonyStatus.Initiated,
                    InitiatedTimestamp = TimeUtil.GetTime(),
                    RequiredThreshold = FrostDkgAttestation.CreationThresholdPercent(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight, isS3C: false),
                    ProgressPercentage = 0,
                    CurrentRound = 0
                };

                if (!_ceremonies.TryAdd(payload.CeremonyId, ceremony))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to create ceremony" });
                // The coordinator key is taken only now the ceremony is admitted: a request refused before this leaves it waiting.
                if (delegation is { } claimed && !VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.Claim(payload.CeremonyId, claimed.Key))
                {
                    _ceremonies.TryRemove(payload.CeremonyId, out _);
                    return JsonConvert.SerializeObject(new { Success = false, Message = "This ceremony's coordinator key was taken by another request." });
                }

                // Build pre-signed auth object
                var preSignedAuth = new VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth
                {
                    SessionId = payload.SessionId,
                    StartSignature = payload.StartSignature,
                    StartTimestamp = payload.StartTimestamp,
                    ShareDistributionSignature = payload.ShareDistributionSignature,
                    ShareDistributionTimestamp = payload.ShareDistributionTimestamp,
                    DelegationSignature = delegation?.Signature,
                    Coordinator = delegation?.Key,
                };
                foreach (var (retryAuth, retry) in retryAuths.Zip(retries))
                {
                    retryAuth.Coordinator = delegation?.Key;
                    retryAuth.DelegationSignature = delegation == null ? null : retry.DelegationSignature;
                    retryAuth.ContractUid = delegation == null ? null : retry.ContractUid;
                }

                // Start background DKG with pre-signed auth
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Not for as long as its signed fee is good: few need one, and the ceremony goes on without one that has lapsed.
                        using var turn = await ItsTurn(ceremony, Services.FrostMPCService.StartsGoodUntil(new[] { preSignedAuth }.Concat(retryAuths)));
                        if (turn == null) return;

                        ceremony.Status = CeremonyStatus.ValidatingValidators;
                        ceremony.ProgressPercentage = 5;

                        var allValidators = VerifiedXCore.Services.ValidatorBond.CeremonyEligible(Services.VBTCValidatorRegistry.GetPublicValidators(), (Globals.LastBlock?.Height ?? 0) + 1);   // S3C §7.1: exclusion-only (public mints never use S3C validators); NEW-26 (follow-up): funded only
                        if (allValidators == null || !allValidators.Any())
                        {
                            ceremony.Status = CeremonyStatus.Failed;
                            ceremony.ErrorMessage = "No active validators available.";
                            ceremony.CompletedTimestamp = TimeUtil.GetTime();
                            return;
                        }

                        var takesDelegatedStarts = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
                        var activeValidators = await Services.FrostMPCService.ProbeValidatorReachability(allValidators, takesDelegatedStarts);
                        Services.FrostMPCService.DelegateOnlyWhereTaken(new[] { preSignedAuth }.Concat(retryAuths), activeValidators, takesDelegatedStarts, startsSigned);
                        if (activeValidators.Count < 3)
                        {
                            ceremony.Status = CeremonyStatus.Failed;
                            ceremony.ErrorMessage = $"Insufficient reachable validators ({activeValidators.Count}).";
                            ceremony.CompletedTimestamp = TimeUtil.GetTime();
                            return;
                        }
                        var rawRunShortfall = FrostDkgAttestation.PreCeremonyShortfall(activeValidators.Count, ceremony.IsS3C, allValidators.Count); // NEW-26 (follow-up)
                        if (rawRunShortfall != null)
                        {
                            ceremony.Status = CeremonyStatus.Failed;
                            ceremony.ErrorMessage = rawRunShortfall;
                            ceremony.CompletedTimestamp = TimeUtil.GetTime();
                            return;
                        }

                        ceremony.ProgressPercentage = 15;
                        ceremony.Status = CeremonyStatus.Round1InProgress;

                        // One attempt per signed session; failing participants are dropped between attempts.
                        var begunAt = Globals.LastBlock?.Height ?? 0;
                        var dkgRun = await Services.FrostMPCService.CoordinateDKGCeremony(
                            payload.CeremonyId,
                            payload.OwnerAddress,
                            activeValidators,
                            ceremony.RequiredThreshold,
                            (round, percentage) =>
                            {
                                ceremony.CurrentRound = round;
                                ceremony.LastProgressTimestamp = TimeUtil.GetTime();
                                ceremony.ProgressPercentage = percentage;
                                if (round == 1) ceremony.Status = CeremonyStatus.Round1InProgress;
                                else if (round == 2) ceremony.Status = CeremonyStatus.Round2InProgress;
                                else if (round == 3) ceremony.Status = CeremonyStatus.Round3InProgress;
                            },
                            new[] { preSignedAuth }.Concat(retryAuths).ToList(),
                            n => FrostDkgAttestation.PreCeremonyShortfall(n, ceremony.IsS3C, allValidators.Count),
                            payPriorityFee: signedFee == null ? null
                                : () => VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.SendAndWaitAsync(signedFee, begunAt, () => StillHeld(payload.CeremonyId, ceremony)),
                            stillWanted: () => StillHeld(payload.CeremonyId, ceremony),
                            priorityFee: signedFee?.Sum(tx => tx.Fee));
                        ceremony.ExcludedValidators = dkgRun.Excluded.Count > 0 ? dkgRun.Excluded : null;
                        ceremony.PriorityFeeThatWins = dkgRun.PriorityFeeThatWins;

                        var dkgResult = dkgRun.Result;
                        if (dkgResult == null)
                        {
                            ceremony.Status = CeremonyStatus.Failed;
                            ceremony.ErrorMessage = "FROST DKG ceremony failed: " + (dkgRun.Error ?? "unknown error");
                            ceremony.CompletedTimestamp = TimeUtil.GetTime();
                            return;
                        }

                        // NEW-26 (follow-up): a finished ceremony whose contract consensus would refuse must not expose a deposit address.
                        var rawResultError = FrostDkgAttestation.CeremonyResultError(dkgRun.ContractUID!, dkgResult.GroupPublicKey, dkgResult.TaprootAddress, dkgResult.DKGProof, dkgResult.ParticipantAddresses, ceremony.IsS3C, payload.OwnerAddress);
                        if (rawResultError != null)
                        {
                            ceremony.Status = CeremonyStatus.Failed;
                            ceremony.ErrorMessage = "The key ceremony finished, but its contract would be refused: " + rawResultError;
                            ceremony.CompletedTimestamp = TimeUtil.GetTime();
                            return;
                        }

                        ceremony.ValidatorSnapshot = dkgResult.ParticipantAddresses;
                        ceremony.ContractUID = dkgRun.ContractUID;
                        ceremony.DepositAddress = dkgResult.TaprootAddress;
                        ceremony.FrostGroupPublicKey = dkgResult.GroupPublicKey;
                        ceremony.DKGProof = dkgResult.DKGProof;
                        ceremony.ProofBlockHeight = Globals.LastBlock.Height;
                        ceremony.Status = CeremonyStatus.Completed;
                        ceremony.ProgressPercentage = 100;
                        ceremony.CompletedTimestamp = TimeUtil.GetTime();
                    }
                    catch (Exception ex)
                    {
                        ceremony.Status = CeremonyStatus.Failed;
                        ceremony.ErrorMessage = ex.Message;
                        ceremony.CompletedTimestamp = TimeUtil.GetTime();
                    }
                });

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "MPC ceremony initiated with pre-signed auth. Poll GetCeremonyStatus for progress.",
                    CeremonyId = payload.CeremonyId,
                    Status = ceremony.Status.ToString()
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Create Contract Raw TX

        /// <summary>
        /// Build an unsigned VBTC_V2_CONTRACT_CREATE transaction for offline signing.
        /// Requires a completed MPC ceremony. Unlike CreateVBTCContractRaw which signs internally,
        /// this returns the unsigned TX hash for the web wallet to sign.
        /// </summary>
        [HttpPost("GetRawCreateContractTxData")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetRawCreateContractTxData([FromBody] VBTCContractRawPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (LedgerIntegrityRules.LinkedContractRefusal(payload.LinkedContractUID) is { } linkRefusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = linkRefusal });

                if (string.IsNullOrEmpty(payload.OwnerAddress) || string.IsNullOrEmpty(payload.Name) || string.IsNullOrEmpty(payload.CeremonyId))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "OwnerAddress, Name, and CeremonyId are required" });

                // Verify owner signature
                if (!string.IsNullOrEmpty(payload.OwnerSignature) && !string.IsNullOrEmpty(payload.UniqueId))
                {
                    var signatureData = $"{payload.OwnerAddress}{payload.Name}{payload.Description}{payload.Ticker}{payload.CeremonyId}{payload.Timestamp}{payload.UniqueId}";
                    if (!SignatureService.VerifySignature(payload.OwnerAddress, signatureData, payload.OwnerSignature))
                        return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid owner signature" });
                }

                // Retrieve and validate ceremony
                if (!_ceremonies.TryGetValue(payload.CeremonyId, out var ceremony))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Ceremony not found." });

                if (ceremony.Status != CeremonyStatus.Completed)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Ceremony not complete. Status: {ceremony.Status}" });

                if (ceremony.OwnerAddress != payload.OwnerAddress)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Owner address mismatch." });

                var effectiveCeremonyId = ceremony.IsRemote && !string.IsNullOrEmpty(ceremony.RemoteCeremonyId)
                    ? ceremony.RemoteCeremonyId : ceremony.EffectiveContractUID;

                // Create the smart contract object. NEW-26: its UID is the one the validators attested (the ceremony id,
                // unless the ceremony was rerun).
                var scUID = ceremony.EffectiveContractUID;

                var tokenizationV2Feature = new TokenizationV2Feature
                {
                    AssetName = payload.Name,
                    AssetTicker = payload.Ticker ?? "vBTC",
                    DepositAddress = ceremony.DepositAddress!,
                    Version = 2,
                    ValidatorAddressesSnapshot = ceremony.ValidatorSnapshot,
                    FrostGroupPublicKey = ceremony.FrostGroupPublicKey!,
                    RequiredThreshold = 51,
                    DKGProof = ceremony.DKGProof!,
                    ProofBlockHeight = Globals.LastBlock.Height,
                    CeremonyId = effectiveCeremonyId,
                    ImageBase = Globals.VBTCDefaultAssetOnly ? "default" : payload.ImageBase,
                    // S3C §5.4/§7.1: persist the ceremony's pool choice + optional companion link
                    // into the contract so it survives to every node via the state-trei seam.
                    IsS3C = ceremony.IsS3C,
                    LinkedContractUID = payload.LinkedContractUID
                };

                var scMain = new SmartContractMain
                {
                    SmartContractUID = scUID,
                    Name = payload.Name,
                    Description = payload.Description,
                    MinterAddress = payload.OwnerAddress,
                    MinterName = payload.OwnerAddress,
                    SCVersion = Globals.SCVersion,
                    SmartContractAsset = new SmartContractAsset
                    {
                        Name = "vbtc_v2_token",
                        Location = "default",
                        AssetAuthorName = payload.OwnerAddress,
                        FileSize = 0
                    },
                    Features = new List<SmartContractFeatures>
                    {
                        new SmartContractFeatures
                        {
                            FeatureName = FeatureName.TokenizationV2,
                            FeatureFeatures = tokenizationV2Feature
                        }
                    }
                };

                // Write and save smart contract
                var result = await SmartContractWriterService.WriteSmartContract(scMain);
                if (string.IsNullOrWhiteSpace(result.Item1))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to generate smart contract code" });

                SmartContractMain.SmartContractData.SaveSmartContract(result.Item2, result.Item1);
                await VBTCContractV2.SaveSmartContract(result.Item2, result.Item1, payload.OwnerAddress);

                // Build unsigned deploy TX (instead of calling MintSmartContractTx which signs internally)
                // Compress and Base64 encode the Trillium code (same as NFT mint pipeline)
                var bytes = Encoding.Unicode.GetBytes(result.Item1);
                var scBase64 = bytes.ToCompress().ToBase64();
                var defaultMD5 = "defaultvBTC.png::150b90aa9d06f7e4fc5703ca6d7f01db";
                string? md5List = null;
                if (scMain.SmartContractAsset.Location != "default")
                    md5List = await MD5Utility.GetMD5FromSmartContract(scMain);
                else
                    md5List = defaultMD5;

                var txData = JsonConvert.SerializeObject(new[]
                {
                    new { Function = "Mint()", ContractUID = scUID, Data = scBase64, MD5List = md5List }
                });

                var deployTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = payload.OwnerAddress,
                    ToAddress = payload.OwnerAddress,
                    Amount = 0.0M,
                    Fee = 0.0M,
                    Nonce = AccountStateTrei.GetNextNonce(payload.OwnerAddress),
                    TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                    Data = txData
                };

                deployTx.Fee = FeeCalcService.CalculateTXFee(deployTx);
                deployTx.Build();

                _pendingRawVbtcTxs[deployTx.Hash] = deployTx;
                RecordCreationTx(scUID, deployTx.Hash, deployTx.Timestamp); // NEW-26 (follow-up)

                // Don't consume ceremony yet — wait until TX is signed and broadcast
                // Store ceremony mapping so SendRawCreateContractTx can clean up
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Hash = deployTx.Hash,
                    SmartContractUID = scUID,
                    DepositAddress = ceremony.DepositAddress,
                    DepositAddressConfirmed = false, // NEW-26 (follow-up): do not deposit until GetMPCDepositAddress returns it (contract on chain)
                    CeremonyId = payload.CeremonyId,
                    Timestamp = deployTx.Timestamp,
                    Fee = deployTx.Fee,
                    Nonce = deployTx.Nonce,
                    // The signed content, as the other raw builders give it, so a wallet can recompute Hash and refuse
                    // to sign on a mismatch instead of signing blind.
                    FromAddress = deployTx.FromAddress,
                    ToAddress = deployTx.ToAddress,
                    Amount = deployTx.Amount,
                    TransactionType = deployTx.TransactionType.ToString(),
                    Data = deployTx.Data,
                    HashPreimage = deployTx.GetHashPreimage(),
                    Message = "Sign the Hash field and submit via SendRawCreateContractTx."
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Submit a pre-signed VBTC_V2_CONTRACT_CREATE transaction.
        /// </summary>
        [HttpPost("SendRawCreateContractTx")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SendRawCreateContractTx([FromBody] RawVBTCTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash) || string.IsNullOrWhiteSpace(body.Signature) || string.IsNullOrWhiteSpace(body.PublicKey))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Hash, Signature, and PublicKey are required" });

                if (!_pendingRawVbtcTxs.TryGetValue(body.Hash, out var pendingTx))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"No pending transaction found for hash {body.Hash}." });

                pendingTx.Signature = body.Signature;

                var (valid, reason) = await TransactionValidatorService.VerifyTX(pendingTx);
                if (!valid)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction verification failed: {reason}" });

                // Claim the build only now that it is known-good. Removing it BEFORE verification
                // (the old order) meant a bad signature or fee shortfall destroyed the build, and the
                // corrected retry got a misleading "No pending transaction found". The atomic remove
                // also stops a concurrent duplicate submit of the same hash from broadcasting twice.
                // What every peer checks on receipt: with this sender's transactions already waiting it must not overspend.
                var waitingOverspend = TransactionData.PendingOverspendReason(pendingTx);
                if (waitingOverspend != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Not broadcast: together with this address's transactions still waiting to be mined it would overspend ({waitingOverspend}). Submit it again once they are mined." });
                if (!_pendingRawVbtcTxs.TryRemove(body.Hash, out _))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction {body.Hash} was already submitted." });

                // Recorded in the wallet and charged only once this node's mempool has it: one it refuses is not relayed.
                var pooled = await TransactionData.AddToPool(pendingTx);
                if (pooled)
                {
                    await TransactionData.AddTxToWallet(pendingTx, true);
                    await AccountData.UpdateLocalBalance(pendingTx.FromAddress, pendingTx.Fee + pendingTx.Amount);
                }
                if (await TransactionData.RelayOwn(pendingTx, pooled) is { } notSent)
                    return JsonConvert.SerializeObject(new { Success = false, Hash = pendingTx.Hash, Message = TransactionData.NotSentMessage(pendingTx, notSent) });

                // Mark contract as published (one that waits in this node's mempool for a peer too)
                try
                {
                    // Extract scUID from TX data
                    var txDataArr = JsonConvert.DeserializeObject<dynamic[]>(pendingTx.Data);
                    if (txDataArr != null && txDataArr.Length > 0)
                    {
                        string contractUID = txDataArr[0].ContractUID;
                        if (!string.IsNullOrEmpty(contractUID))
                            await TokenizedBitcoin.SetTokenContractIsPublished(contractUID);
                    }
                }
                catch { /* Best-effort publish marking */ }

                return JsonConvert.SerializeObject(new { Success = true, Hash = pendingTx.Hash, Message = "vBTC contract creation transaction broadcast successfully." });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #endregion

        #region Balance & Status

        /// <summary>
        /// Get vBTC V2 balance for an address in a specific contract.
        /// For the contract owner, the balance includes the BTC deposit address balance
        /// (queried from ElectrumX) plus the net ledger balance from tokenization TXes.
        /// For non-owners, the balance is simply received - sent from tokenization TXes.
        /// </summary>
        /// <param name="address">VFX address</param>
        /// <param name="scUID">Smart contract UID</param>
        /// <returns>Balance information</returns>
        [HttpGet("GetVBTCBalance/{address}/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetVBTCBalance(string address, string scUID)
        {
            try
            {
                if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(scUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Address and Smart Contract UID are required" });

                // Get contract state from State Trei
                var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                if (scState == null)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract not found or no state available" });
                }

                decimal ledgerBalance = 0.0M;
                bool isOwner = false;
                decimal depositBalance = 0.0M;
                bool depositStale = false;

                // Calculate ledger balance from State Trei tokenization transactions.
                // State entries use negative amounts for debits, so the net balance is simply the sum.
                ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, address);

                // Check if this address is the contract owner. State trei is authoritative (available
                // on ALL nodes); the local VBTCContractV2 record only supplies the deposit address.
                var contract = VBTCContractV2.GetContract(scUID);
                // (The wallet's own record keeps the minter as owner after the vault has changed hands; state does not.)
                if (scState.OwnerAddress == address)
                {
                    isOwner = true;

                    // Owner ledger: full sum + completed-withdrawal add-back (same formula as
                    // GetAllVBTCBalances and the consensus validators — the inline raw sum above
                    // double-counts the owner's own withdrawal burns against the deposit balance).
                    ledgerBalance = Services.VBTCService.GetOwnerLedgerBalance(scState, address, Globals.LastBlock?.Height ?? 0);

                    // For the owner, the real-time deposit address balance (last known, flagged stale, when no
                    // Electrum server answers). Deposit address falls back to the state-trei contract code, so owner
                    // balances resolve correctly on nodes with no local VBTCContractV2 record (e.g. casters).
                    var depositAddr = Services.VBTCService.ResolveDepositAddress(scState, contract);
                    if (!string.IsNullOrEmpty(depositAddr))
                        (depositBalance, depositStale) = await Services.VBTCService.GetDepositBalanceForDisplay(depositAddr, contract, scState.SmartContractUID);
                }

                // Owner balance = deposit address balance + ledger balance
                // Non-owner balance = just ledger balance
                decimal totalBalance = isOwner ? depositBalance + ledgerBalance : ledgerBalance;

                // Get pending withdrawal amount (locked funds)
                var pendingWithdrawals = VBTCWithdrawalRequest.GetIncompleteWithdrawalAmount(address, scUID);

                // Reserve sends defer the ledger debit until unlock — exclude in-flight
                // amounts from spendable so the UI matches consensus.
                var pendingReserveSends = address.StartsWith("xRBX")
                    ? ReserveTransactions.GetPendingVBTCTransferTotal(address, scUID)
                    : 0M;

                // Escrowed withdrawals are already out of Balance (debited at REQUEST), so PendingWithdrawals does
                // not show them; an expired unpaid one comes back only by cancelling it.
                var (escrowedAmount, expiredEscrowAmount, escrowedRequests) = Services.VBTCService.DescribeEscrowedWithdrawals(address, scUID);
                var kind = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(scUID);

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Balance retrieved successfully",
                    // Attested: the owner's deposit is the vault's Bitcoin as the chain records it (no Electrum).
                    // Legacy: created before Bitcoin attestation; frozen from FreezeHeight.
                    kind.Attested,
                    kind.Legacy,
                    kind.FreezeHeight,
                    kind.Frozen,
                    kind.CustodyModel,
                    VaultNote = kind.Note,
                    Address = address,
                    SmartContractUID = scUID,
                    Balance = totalBalance,
                    DepositAddressBalance = isOwner ? depositBalance : (decimal?)null,
                    DepositBalanceStale = isOwner ? depositStale : (bool?)null,
                    LedgerBalance = ledgerBalance,
                    AvailableBalance = totalBalance - pendingWithdrawals - pendingReserveSends,
                    PendingWithdrawals = pendingWithdrawals,
                    PendingReserveSends = pendingReserveSends,
                    EscrowedWithdrawalAmount = escrowedAmount,
                    ExpiredEscrowAmount = expiredEscrowAmount,
                    EscrowedWithdrawals = escrowedRequests,
                    IsOwner = isOwner,
                    TransactionCount = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Rows(scState).Count(x => x.FromAddress == address || x.ToAddress == address)
                });
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"GetVBTCBalance error: {ex.Message}", "VBTCController.GetVBTCBalance");
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get all vBTC V2 balances for an address across all contracts. One answer works through as many as it can in a set time
        /// (which waiting for a Bitcoin server does not count in): when more are left it says Complete = false, and the same call with
        /// after = its Next goes on from there. TotalBalance is that of the contracts in the answer.
        /// </summary>
        /// <param name="address">VFX address</param>
        /// <param name="after">Optional: the Next of the answer before</param>
        /// <returns>List of balances by contract</returns>
        [HttpGet("GetAllVBTCBalances/{address}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetAllVBTCBalances(string address, [FromQuery] string? after = null)
        {
            try
            {
                if (string.IsNullOrEmpty(address))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Address is required" });

                var contractBalances = new List<object>();
                decimal totalBalance = 0.0M;

                // The address's vBTC V2 contracts from chain state (owner, or ledger rows): the local VBTCContractV2 table
                // holds only this node's wallet's contracts, so any other address saw missing balances.
                var contracts = Services.VBTCChainView.VaultsFor(address, out var complete)
                    .Where(uid => string.CompareOrdinal(uid, after) > 0).OrderBy(uid => uid, StringComparer.Ordinal).ToList();
                var (share, codeReads) = (Services.VBTCChainView.PassShare.OfItsVaults(), new Services.VBTCChainView.PassShare());
                string? last = null, next = null;
                //SCLogUtility.Log($"VBTC-TRACE [5-BalanceQuery]: GetAllVBTCBalances({address}) — local VBTCContractV2 records: {contracts?.Count ?? 0}",
                //    "VBTCController.GetAllVBTCBalances()");
                if (contracts.Any())
                {
                    foreach (var scUID in contracts)
                    {
                        if (!share.Another()) { next = last; break; }
                        last = scUID;

                        // Get contract state from State Trei to calculate current balance
                        var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                        
                        decimal ledgerBalance = 0.0M;
                        int txCount = 0;

                        if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scState))
                        {
                            var transactions = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.RowsNaming(scState, address);

                            if (transactions.Any())
                            {
                                ledgerBalance = transactions.Sum(x => x.Amount);
                                txCount = transactions.Count;
                            }
                        }

                        // Owner and deposit address from chain; the local record (owner's node only) just caches the BTC balance.
                        var local = VBTCContractV2.GetContract(scUID);
                        var depositAddress = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(scUID)?.DepositAddress ?? Services.VBTCChainView.GetVault(scUID)?.Feature.DepositAddress; // the current key's (plan 8.8)
                        bool isOwner = scState?.OwnerAddress == address;
                        decimal depositBalance = 0.0M;
                        bool depositStale = false;

                        // Owner ledger: full sum + completed-withdrawal add-back so withdrawal burn
                        // rows aren't double-counted against the deposit balance (which already
                        // reflects them), while transfer debits and bridge locks stay debited.
                        if (isOwner && scState != null)
                            ledgerBalance = Services.VBTCService.GetOwnerLedgerBalance(scState, address, Globals.LastBlock?.Height ?? 0);

                        if (isOwner && !string.IsNullOrEmpty(depositAddress))
                        {
                            (depositBalance, depositStale) = await Services.VBTCService.GetDepositBalanceForDisplay(depositAddress, local, scUID, share);
                        }

                        decimal contractBalance = isOwner ? depositBalance + ledgerBalance : ledgerBalance;

                        //SCLogUtility.Log($"VBTC-TRACE [5-BalanceQuery]: SCUID: {scUID} — StateTreiFound: {scState != null}, LedgerBalance: {ledgerBalance}, TxCount: {txCount}, IsOwner: {isOwner}, Included: {contractBalance > 0 || isOwner}",
                        //    "VBTCController.GetAllVBTCBalances()");

                        // A holder whose whole balance sits in escrow still has something on this contract.
                        var (escrowedAmount, expiredEscrowAmount, escrowedRequests) = Services.VBTCService.DescribeEscrowedWithdrawals(address, scUID);

                        if (contractBalance > 0 || isOwner || escrowedAmount > 0)
                        {
                            var pendingWithdrawals = VBTCWithdrawalRequest.GetIncompleteWithdrawalAmount(address, scUID);

                            // Reserve sends defer the ledger debit until unlock — exclude
                            // in-flight amounts from spendable so the UI matches consensus.
                            var pendingReserveSends = address.StartsWith("xRBX")
                                ? ReserveTransactions.GetPendingVBTCTransferTotal(address, scUID)
                                : 0M;

                            // What a watched vault's code alone tells (how its Bitcoin is held, for some if it is frozen) is null while that waits for a later answer.
                            var kind = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(scUID, mayRunCode: codeReads.Another);
                            contractBalances.Add(new
                            {
                                SmartContractUID = scUID,
                                kind.Attested,
                                kind.Legacy,
                                kind.FreezeHeight,
                                kind.Frozen,
                                kind.CustodyModel,
                                DepositAddress = depositAddress,
                                Balance = contractBalance,
                                DepositAddressBalance = isOwner ? depositBalance : (decimal?)null,
                                DepositBalanceStale = isOwner ? depositStale : (bool?)null,
                                LedgerBalance = ledgerBalance,
                                AvailableBalance = contractBalance - pendingWithdrawals - pendingReserveSends,
                                PendingWithdrawals = pendingWithdrawals,
                                PendingReserveSends = pendingReserveSends,
                                EscrowedWithdrawalAmount = escrowedAmount,
                                ExpiredEscrowAmount = expiredEscrowAmount,
                                EscrowedWithdrawals = escrowedRequests,
                                TransactionCount = txCount,
                                IsOwner = isOwner,
                                WithdrawalStatus = Services.VBTCChainView.WithdrawalStatus(scUID).ToString()
                            });

                            totalBalance += contractBalance;
                        }
                    }
                }

                //SCLogUtility.Log($"VBTC-TRACE [5-BalanceQuery]: GetAllVBTCBalances({address}) — returning {contractBalances.Count} contracts, TotalBalance: {totalBalance}",
                //    "VBTCController.GetAllVBTCBalances()");

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = $"Retrieved balances for {contractBalances.Count} contracts"
                        + (!complete ? ". This node has not read every contract of the address yet: ask again in a moment"
                            : next != null ? $". There are more: ask again with after={next}" : ""),
                    Complete = complete && next == null,
                    Next = complete ? next : null, // from the start again once every contract was read: one found late can come before it
                    Address = address,
                    TotalBalance = totalBalance,
                    ContractCount = contractBalances.Count,
                    Contracts = contractBalances
                });
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"GetAllVBTCBalances error: {ex.Message}", "VBTCController.GetAllVBTCBalances");
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get vBTC V2 contract details
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <returns>Contract information</returns>
        [HttpGet("GetContractDetails/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetContractDetails(string scUID)
        {
            try
            {
                var contract = VBTCContractV2.GetContract(scUID);
                if (contract == null)
                {
                    //SCLogUtility.Log($"VBTC-TRACE [7-Details]: GetContractDetails({scUID}) — no local VBTCContractV2 record on this node.",
                    //    "VBTCController.GetContractDetails()");

                    // Fallback: build read-only details from the state trei (available on ALL nodes),
                    // so any node can answer for any on-chain contract without a local record.
                    var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTrei != null && !string.IsNullOrWhiteSpace(scStateTrei.ContractData))
                    {
                        var scMainFallback = SmartContractMain.ReadStored(scStateTrei);
                        var tknzFallback = scMainFallback?.Features?
                            .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                            .Select(x => x.FeatureFeatures)
                            .FirstOrDefault() as TokenizationV2Feature;

                        if (tknzFallback != null)
                        {
                            return JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Contract details retrieved (state trei — no local record)",
                                Source = "state-trei",
                                SmartContractUID = scUID,
                                Vault = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(scUID),
                                Bitcoin = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Vault(scUID),
                                Contract = new
                                {
                                    SmartContractUID = scUID,
                                    OwnerAddress = scStateTrei.OwnerAddress,
                                    DepositAddress = Services.VBTCService.CurrentDepositAddress(scUID, tknzFallback.DepositAddress),
                                    FrostGroupPublicKey = tknzFallback.FrostGroupPublicKey,
                                    RequiredThreshold = tknzFallback.RequiredThreshold,
                                    DKGProof = tknzFallback.DKGProof,
                                    ProofBlockHeight = tknzFallback.ProofBlockHeight,
                                    IsS3C = tknzFallback.IsS3C,
                                    LinkedContractUID = tknzFallback.LinkedContractUID
                                }
                            });
                        }
                    }

                    return JsonConvert.SerializeObject(new { Success = false, Message = "Contract not found" });
                }

                // The local record's withdrawal fields are written when a request is mined and never cleared when it
                // expires, so a dead request showed as pending forever (and blocked the wallet's Withdraw button).
                // Report them from the withdrawal table with the expiry applied, like GetContractList (not saved).
                var active = Services.VBTCChainView.ActiveWithdrawal(scUID);
                contract.WithdrawalStatus = Services.VBTCChainView.WithdrawalStatus(scUID);
                contract.ActiveWithdrawalBTCDestination = active?.BTCDestination;
                contract.ActiveWithdrawalAmount = active?.Amount;
                contract.ActiveWithdrawalRequestHash = active?.TransactionHash;
                contract.WithdrawalRequestBlock = active?.RequestBlockHeight;
                contract.ActiveWithdrawalFeeRate = active?.FeeRate ?? 0;
                contract.ActiveWithdrawalRequestTime = active?.Timestamp ?? 0;
                // A vault the chain watches: its balance is its attested Bitcoin (not saved here either).
                if (VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUID))
                    contract.Balance = VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.DepositBtc(contract.SmartContractUID);
                // ... and the address to deposit to is its newest key's (round 16; not saved).
                contract.DepositAddress = Services.VBTCService.CurrentDepositAddress(scUID, contract.DepositAddress);
                // The record keeps no key ceremony proof (VBTCContractV2.RecordedValidators): it is the chain's vault's.
                if (string.IsNullOrEmpty(contract.DKGProof))
                    contract.DKGProof = Services.VBTCChainView.GetVault(scUID)?.Feature?.DKGProof;

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Contract details retrieved",
                    SmartContractUID = scUID,
                    Vault = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(scUID),
                    Bitcoin = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Vault(scUID),
                    Contract = contract
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Re-runs the local vBTC V2 record backfill on demand (same routine that runs at startup).
        /// Creates any missing local VBTCContractV2/SmartContract records for contracts that local
        /// accounts own or hold ledger balances on. Idempotent. Skip reasons are logged to SCLog
        /// under "VBTC-TRACE [6-Backfill]".
        /// </summary>
        [HttpGet("ResyncVBTCContracts")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> ResyncVBTCContracts()
        {
            try
            {
                var result = await Services.VBTCService.BackfillLocalVBTCContracts();
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Backfill complete. Skip reasons logged under VBTC-TRACE [6-Backfill].",
                    StateRecordsScanned = result.Scanned,
                    WithLocalInvolvement = result.LocalInvolvement,
                    RecordsCreated = result.Created,
                    SkippedAlreadyExisting = result.SkippedExisting
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get withdrawal history for a contract
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <returns>List of historical withdrawals</returns>
        [HttpGet("GetWithdrawalHistory/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetWithdrawalHistory(string scUID)
        {
            try
            {
                // From the withdrawal tables every node writes from blocks (the local record is on the owner's node only).
                if (Services.VBTCChainView.GetVault(scUID) == null)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Contract not found" });
                }

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Withdrawal history retrieved",
                    SmartContractUID = scUID,
                    WithdrawalHistory = Services.VBTCChainView.WithdrawalHistory(scUID, VBTCContractV2.GetContract(scUID)),
                    // Closed without payment and refunded in vBTC (WithdrawalHistory lists payments only).
                    Refunded = Services.VBTCChainView.WithdrawalsClosedWithoutPayment(scUID)
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get current withdrawal status for a contract
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <returns>Current withdrawal status</returns>
        [HttpGet("GetWithdrawalStatus/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetWithdrawalStatus(string scUID)
        {
            try
            {
                // From the withdrawal tables every node writes from blocks (the local record is on the owner's node only).
                if (Services.VBTCChainView.GetVault(scUID) == null)
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Contract not found" });
                }

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Withdrawal status retrieved",
                    SmartContractUID = scUID,
                    Status = Services.VBTCChainView.WithdrawalStatus(scUID).ToString(),
                    HasActiveWithdrawal = Services.VBTCChainView.HasActiveWithdrawal(scUID),
                    // A vault the chain watches can have several withdrawals open at once; each is listed with its
                    // Bitcoin transaction under Bitcoin.OpenWithdrawals.
                    Attested = VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scUID),
                    CustodyModel = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.CustodyModelOf(scUID),
                    Bitcoin = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Vault(scUID)
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get the health status of a vBTC V2 contract by checking how many of the original
        /// DKG validators are still online (heartbeating). Since 67% of original validators
        /// must be available for FROST signing, this gives users visibility into whether
        /// their contract can still process withdrawals.
        /// </summary>
        /// <param name="scUID">Smart contract UID</param>
        /// <returns>Validator health report with online/offline breakdown</returns>
        [HttpGet("GetContractHealth/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetContractHealth(string scUID)
        {
            try
            {
                if (string.IsNullOrEmpty(scUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract UID is required" });

                // Step 1: Resolve the ValidatorAddressesSnapshot from the contract.
                // Try local DB first, fall back to State Trei + in-memory decompile (works on any node).
                List<string>? originalValidators = null;
                int requiredThreshold = 67;
                long lastActivityBlock = 0;
                string? depositAddress = null;

                var vbtcContract = VBTCContractV2.GetContract(scUID);
                if (vbtcContract != null)
                {
                    lastActivityBlock = vbtcContract.LastValidatorActivityBlock;
                    depositAddress = vbtcContract.DepositAddress;
                    requiredThreshold = vbtcContract.RequiredThreshold;
                }

                // Get contract data from State Trei + decompile to extract ValidatorAddressesSnapshot
                var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                if (scState != null && !string.IsNullOrEmpty(scState.ContractData))
                {
                    try
                    {
                        var scMainDecompile = SmartContractMain.ReadStored(scState);
                        if (scMainDecompile?.Features != null)
                        {
                            var tknzFeature = scMainDecompile.Features
                                .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                                .Select(x => x.FeatureFeatures)
                                .FirstOrDefault();

                            if (tknzFeature is TokenizationV2Feature tknz)
                            {
                                originalValidators = VBTCContractV2.RecordedValidators(tknz.ValidatorAddressesSnapshot); // each name once
                                if (requiredThreshold <= 0) requiredThreshold = tknz.RequiredThreshold;
                                if (lastActivityBlock <= 0) lastActivityBlock = tknz.ProofBlockHeight;
                                if (string.IsNullOrEmpty(depositAddress)) depositAddress = tknz.DepositAddress;
                            }
                        }
                    }
                    catch (Exception decompileEx)
                    {
                        ErrorLogUtility.LogError($"Failed to decompile contract {scUID} for health check: {decompileEx.Message}",
                            "VBTCController.GetContractHealth()");
                    }
                }
                depositAddress = Services.VBTCService.CurrentDepositAddress(scUID, depositAddress) ?? ""; // the newest key's (round 16)

                if (originalValidators == null || !originalValidators.Any())
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "Could not resolve the original validator snapshot for this contract. " +
                                  "The contract may not exist or may not have a TokenizationV2 feature."
                    });
                }

                // Step 2: Get currently active validators from block scanning
                var activeValidators = Services.VBTCValidatorRegistry.GetActiveValidators();
                var activeAddressSet = new HashSet<string>(
                    activeValidators?.Select(v => v.ValidatorAddress) ?? Enumerable.Empty<string>());

                // Step 3: Cross-reference each original validator against the active set
                var validatorDetails = new List<object>();
                int onlineCount = 0;
                int offlineCount = 0;

                foreach (var addr in originalValidators)
                {
                    bool isOnline = activeAddressSet.Contains(addr);
                    long? lastHeartbeat = null;

                    if (isOnline)
                    {
                        onlineCount++;
                        var activeVal = activeValidators!.FirstOrDefault(v => v.ValidatorAddress == addr);
                        if (activeVal != null)
                            lastHeartbeat = activeVal.LastHeartbeatBlock;
                    }
                    else
                    {
                        offlineCount++;
                    }

                    validatorDetails.Add(new
                    {
                        Address = addr,
                        IsOnline = isOnline,
                        LastHeartbeatBlock = lastHeartbeat
                    });
                }

                // Step 4: Calculate health metrics
                int totalOriginal = originalValidators.Count;
                decimal onlinePercentage = totalOriginal > 0
                    ? Math.Round(((decimal)onlineCount / totalOriginal) * 100m, 2)
                    : 0m;

                bool meetsThreshold = onlinePercentage >= requiredThreshold;
                long currentBlock = Globals.LastBlock.Height;

                // Use VBTCThresholdCalculator for adjusted threshold info
                string thresholdExplanation;
                int adjustedThreshold;
                int requiredValidatorCount;
                try
                {
                    adjustedThreshold = Services.VBTCThresholdCalculator.CalculateAdjustedThreshold(
                        totalOriginal, onlineCount, lastActivityBlock, currentBlock);
                    requiredValidatorCount = Services.VBTCThresholdCalculator.CalculateRequiredValidators(
                        adjustedThreshold, onlineCount);
                    thresholdExplanation = Services.VBTCThresholdCalculator.GetThresholdExplanation(
                        totalOriginal, onlineCount, lastActivityBlock, currentBlock);
                }
                catch
                {
                    adjustedThreshold = requiredThreshold;
                    requiredValidatorCount = (int)Math.Ceiling(onlineCount * (requiredThreshold / 100.0));
                    thresholdExplanation = $"Original threshold: {requiredThreshold}%. Online: {onlineCount}/{totalOriginal} ({onlinePercentage}%).";
                }

                // Determine overall health status
                string healthStatus;
                if (onlinePercentage >= 80)
                    healthStatus = "Excellent";
                else if (onlinePercentage >= 67)
                    healthStatus = "Healthy";
                else if (onlinePercentage >= 50)
                    healthStatus = "Degraded";
                else if (onlinePercentage > 0)
                    healthStatus = "Critical";
                else
                    healthStatus = "Offline";

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Contract health retrieved",
                    SmartContractUID = scUID,
                    DepositAddress = depositAddress,
                    HealthStatus = healthStatus,
                    TotalOriginalValidators = totalOriginal,
                    OnlineValidators = onlineCount,
                    OfflineValidators = offlineCount,
                    OnlinePercentage = onlinePercentage,
                    RequiredThreshold = requiredThreshold,
                    AdjustedThreshold = adjustedThreshold,
                    RequiredValidatorCount = requiredValidatorCount,
                    CanProcessWithdrawals = onlineCount >= requiredValidatorCount,
                    IsHealthy = meetsThreshold,
                    CurrentBlockHeight = currentBlock,
                    ScanWindow = Services.VBTCValidatorRegistry.SCAN_WINDOW,
                    ThresholdExplanation = thresholdExplanation,
                    Validators = validatorDetails
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Utility

        /// <summary>
        /// Get default vBTC V2 image (Base64 encoded)
        /// </summary>
        /// <returns>Default image data</returns>
        [HttpGet("GetDefaultImageBase")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetDefaultImageBase()
        {
            try
            {
                var defaultImageLocation = NFTAssetFileUtility.GetvBTCDefaultLogoLocation();

                if (System.IO.File.Exists(defaultImageLocation))
                {
                    byte[] imageBytes = System.IO.File.ReadAllBytes(defaultImageLocation);
                    var imageBase = imageBytes.ToBase64();

                    return JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = "Default image retrieved",
                        EncodingFormat = "base64",
                        ImageExtension = "png",
                        ImageName = "defaultvBTC.png",
                        ImageBase = imageBase
                    });
                }

                return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not find file in: {defaultImageLocation}" });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get list of all vBTC V2 contracts, in the order they were made (an owner's: in the order they were last changed). One answer goes
        /// over as many as it can in a set time: when more are left it says Complete = false, and the same call with after = its Next goes on
        /// from there. (An owner's vault that changes between two answers can be in both.)
        /// </summary>
        /// <param name="address">Optional: Filter by owner address</param>
        /// <param name="after">Optional: the Next of the answer before</param>
        /// <returns>List of vBTC V2 contracts</returns>
        [HttpGet("GetContractList/{address?}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetContractList(string? address = null, [FromQuery] string? after = null)
        {
            try
            {
                // From chain state (owner filter = the on-chain owner): the local VBTCContractV2 table holds only this node's
                // wallet's contracts. Fields that exist only in a local record (the cached BTC balance and validator-activity
                // bookkeeping) come from it when this node has one, else they are empty.
                var enriched = new List<object>();
                var next = Services.VBTCChainView.ForEachVault(string.IsNullOrEmpty(address) ? null : address, after, v =>
                {
                    var c = VBTCContractV2.GetContract(v.SmartContractUID);
                    var active = Services.VBTCChainView.ActiveWithdrawal(v.SmartContractUID);
                    var kind = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(v.SmartContractUID);
                    enriched.Add(new
                    {
                        v.SmartContractUID,
                        v.OwnerAddress,
                        DepositAddress = Services.VBTCService.CurrentDepositAddress(v.SmartContractUID, v.Feature.DepositAddress), // the newest key's (round 16)
                        // Attested: the vault's Bitcoin as the chain records it. Legacy: created before Bitcoin
                        // attestation and frozen from FreezeHeight.
                        kind.Attested,
                        kind.Legacy,
                        kind.FreezeHeight,
                        kind.Frozen,
                        kind.CustodyModel,
                        Balance = kind.Attested ? VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.DepositBtc(v.SmartContractUID) : c?.Balance ?? 0M,
                        ValidatorAddressesSnapshot = VBTCContractV2.RecordedValidators(v.Feature.ValidatorAddressesSnapshot), // each name once
                        v.Feature.FrostGroupPublicKey,
                        FrostPubkeyPackage = c?.FrostPubkeyPackage,
                        v.Feature.RequiredThreshold,
                        v.Feature.DKGProof,
                        v.Feature.ProofBlockHeight,
                        LastValidatorActivityBlock = c?.LastValidatorActivityBlock ?? 0,
                        TotalRegisteredValidators = c?.TotalRegisteredValidators ?? VBTCContractV2.RecordedValidators(v.Feature.ValidatorAddressesSnapshot).Count,
                        OriginalThreshold = c?.OriginalThreshold ?? v.Feature.RequiredThreshold,
                        WithdrawalStatus = Services.VBTCChainView.WithdrawalStatus(v.SmartContractUID),
                        ActiveWithdrawalBTCDestination = active?.BTCDestination,
                        ActiveWithdrawalAmount = active?.Amount,
                        ActiveWithdrawalRequestHash = active?.TransactionHash,
                        WithdrawalRequestBlock = active?.RequestBlockHeight,
                        ActiveWithdrawalFeeRate = active?.FeeRate ?? 0,
                        ActiveWithdrawalRequestTime = active?.Timestamp ?? 0,
                        WithdrawalHistory = Services.VBTCChainView.WithdrawalHistory(v.SmartContractUID, c),
                        v.Name,
                        v.Description,
                    });
                });

                var whole = !StateTreiStatusService.IsBeingReplaced();
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = next != null ? $"Part of the contract list retrieved: ask again with after={next} for more"
                        : whole ? "Contract list retrieved" : "This node's state is being rebuilt, so contracts can be missing: ask again in a while",
                    Complete = next == null && whole,
                    Next = next,
                    Contracts = enriched
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #region Vaults the chain watches (Bitcoin attestation)

        /// <summary>
        /// Raise the Bitcoin fee of a pinned withdrawal that is not confirming, signed by the requester's account on
        /// this node. The chain fixes a replacement that spends the same coins; the higher fee comes out of the
        /// withdrawal's own amount. A web wallet uses GetRawBumpWithdrawalFeeTxData / SendRawBumpWithdrawalFeeTx.
        /// </summary>
        /// <param name="payload">SmartContractUID, RequestorAddress (the requester), WithdrawalRequestHash, FeeRate (sat/vB, above the current one)</param>
        [HttpPost("BumpWithdrawalFee")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> BumpWithdrawalFee([FromBody] VBTCWithdrawalFeeBumpPayload payload) => SendFeeBump(payload, release: false);

        /// <summary>
        /// Give up a pinned withdrawal that is not confirming (a release), signed by the requester's account on this
        /// node. The chain fixes a Bitcoin transaction that returns the withdrawal's coins to the vault. When Bitcoin
        /// shows it the withdrawal is closed and the vBTC refunded, less that transaction's Bitcoin fee, and the
        /// requester can withdraw again; if a payment of the withdrawal confirms first, it is paid as usual. A web
        /// wallet uses GetRawReleaseWithdrawalTxData / SendRawReleaseWithdrawalTx.
        /// </summary>
        /// <param name="payload">SmartContractUID, RequestorAddress (the requester), WithdrawalRequestHash, FeeRate (sat/vB, above the current one)</param>
        [HttpPost("ReleaseWithdrawal")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> ReleaseWithdrawal([FromBody] VBTCWithdrawalFeeBumpPayload payload) => SendFeeBump(payload, release: true);

        private async Task<string> SendFeeBump(VBTCWithdrawalFeeBumpPayload payload, bool release)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });
                if (string.IsNullOrEmpty(payload.SmartContractUID) || string.IsNullOrEmpty(payload.RequestorAddress) ||
                    string.IsNullOrEmpty(payload.WithdrawalRequestHash))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Required fields cannot be null" });
                if (payload.FeeRate <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Fee rate must be greater than zero" });
                if (AccountData.GetSingleAccount(payload.RequestorAddress) == null)
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = release
                            ? $"This node does not hold the key for {payload.RequestorAddress}, so it cannot sign the release. Build it with GetRawReleaseWithdrawalTxData, sign the hash, and submit it with SendRawReleaseWithdrawalTx."
                            : $"This node does not hold the key for {payload.RequestorAddress}, so it cannot sign the fee bump. Build it with GetRawBumpWithdrawalFeeTxData, sign the hash, and submit it with SendRawBumpWithdrawalFeeTx."
                    });

                var (ok, result) = release
                    ? await Services.VBTCService.ReleaseWithdrawal(payload.SmartContractUID, payload.RequestorAddress, payload.WithdrawalRequestHash, payload.FeeRate)
                    : await Services.VBTCService.BumpWithdrawalFee(payload.SmartContractUID, payload.RequestorAddress, payload.WithdrawalRequestHash, payload.FeeRate);
                if (!ok)
                    return JsonConvert.SerializeObject(new { Success = false, Message = result, Withdrawal = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Withdrawal(payload.SmartContractUID, payload.WithdrawalRequestHash) });

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = release
                        ? "Release transaction broadcast. When it is mined the Bitcoin transaction that returns the withdrawal's coins to the vault is fixed and the vault's signers sign it; the vBTC is refunded, less its Bitcoin fee, when Bitcoin has confirmed it. Follow it with GetWithdrawalPin."
                        : "Fee bump transaction broadcast. When it is mined the replacement Bitcoin transaction is fixed and the vault's signers sign it. Follow it with GetWithdrawalPin.",
                    FeeBumpTxHash = result,
                    Release = release,
                    SmartContractUID = payload.SmartContractUID,
                    WithdrawalRequestHash = payload.WithdrawalRequestHash,
                    FeeRate = payload.FeeRate
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Where a withdrawal from a vault the chain watches stands: waiting for coins, its Bitcoin transaction fixed
        /// (with every transaction fixed for it, their fees and the unsigned bytes), paid, or closed and refunded.
        /// Answered from chain state, so any node gives the same answer for any vault.
        /// </summary>
        [HttpGet("GetWithdrawalPin/{scUID}/{withdrawalRequestHash}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetWithdrawalPin(string scUID, string withdrawalRequestHash)
        {
            try
            {
                if (SmartContractStateTrei.GetSmartContractState(scUID) == null)
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Attested = false, Message = $"No contract {scUID} is on chain. Check the contract UID." }));
                if (!VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(SmartContractStateTrei.GetSmartContractState(scUID)?.SmartContractUID ?? scUID))
                    return Task.FromResult(JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Attested = false,
                        Message = "This vault is not one the chain watches (it was created before Bitcoin attestation). Its withdrawals are completed with CompleteWithdrawal.",
                        Vault = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(scUID)
                    }));
                var withdrawal = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Withdrawal(scUID, withdrawalRequestHash);
                var custody = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.CustodyModelOf(scUID);
                return Task.FromResult(JsonConvert.SerializeObject(withdrawal == null
                    ? new { Success = false, Attested = true, CustodyModel = custody, Message = "No such withdrawal request is recorded on this vault. If it was just sent, it has not been mined yet.", Withdrawal = (object?)null }
                    : new { Success = true, Attested = true, CustodyModel = custody, Message = "Withdrawal retrieved", Withdrawal = (object?)withdrawal }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// The Bitcoin of a vault as consensus holds it: the deposit script, every unspent coin and what holds it, the
        /// totals the owner's balance is computed from, and the withdrawals still open on it.
        /// </summary>
        [HttpGet("GetVaultBitcoin/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetVaultBitcoin(string scUID)
        {
            try
            {
                if (Services.VBTCChainView.GetVault(scUID) == null)
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = "Contract not found" }));
                var bitcoin = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Vault(scUID);
                var kind = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.KindOf(scUID);
                return Task.FromResult(JsonConvert.SerializeObject(new
                {
                    Success = bitcoin != null,
                    Message = bitcoin != null ? "Vault Bitcoin retrieved" : kind.Note ?? "This vault is not one the chain watches.",
                    SmartContractUID = scUID,
                    Vault = kind,
                    Bitcoin = bitcoin
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// The Bitcoin attestation layer as this node's chain state holds it: the three heights, the Bitcoin tip the
        /// chain has attested, how far vault events are recorded, the signer set, and the confirmations a Bitcoin
        /// block needs before it is reported.
        /// </summary>
        [HttpGet("GetBitcoinAttestationStatus")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetBitcoinAttestationStatus()
        {
            try
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, Message = "Bitcoin attestation status retrieved", Attestation = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Network() }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// What secures vBTC, as chain state holds it: the bonded validator stake, the Bitcoin locked for vBTC.b, and every
        /// public vault address (retired ones included) with the Bitcoin at it, its threshold and its holders. The same on
        /// every node at the same height; read-only.
        /// </summary>
        [HttpGet("GetSecurityFigures")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetSecurityFigures()
        {
            try
            {
                var figures = await Services.SecurityFigures.ComputeAsync(TimeSpan.FromSeconds(10));
                return figures == null
                    ? JsonConvert.SerializeObject(new { Success = false, Message = "The node is applying a block or recovering from a fork; ask again shortly." })
                    : JsonConvert.SerializeObject(new { Success = true, Message = "Security figures retrieved", Figures = figures });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// The bridge exit the chain holds for a Base burn: waiting, pinned, complete or failed, and for an exit on
        /// vaults the chain watches each vault's part with its Bitcoin transaction.
        /// </summary>
        [HttpGet("GetBridgeExit/{baseBurnTxHash}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetBridgeExit(string baseBurnTxHash)
        {
            try
            {
                var exit = VerifiedXCore.Bitcoin.Attestation.BtcVaultView.Exit(baseBurnTxHash);
                return Task.FromResult(JsonConvert.SerializeObject(exit == null
                    ? new { Success = false, Message = "No bridge exit is recorded for this burn.", Exit = (object?)null }
                    : new { Success = true, Message = "Bridge exit retrieved", Exit = (object?)exit }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// The 32 bytes the holder of a Base burn to Bitcoin signs, with the Base key that burned and as an EIP-191 message
        /// (personal_sign of these bytes), to set its exit's fee rate (action Rate, a rate in sat/vB) or cancel it (action
        /// Cancel). Submit the signature with SubmitBridgeExitControl.
        /// </summary>
        [HttpGet("GetBridgeExitControlDigest/{baseBurnTxHash}/{action}/{feeRate?}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetBridgeExitControlDigest(string baseBurnTxHash, string action, long feeRate = 0)
        {
            if (action is not (VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.RateAction or VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.CancelAction))
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = "The action is Rate or Cancel." }));
            var digest = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitControlDigest(baseBurnTxHash, action, feeRate);
            return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, Message = "Sign these bytes with personal_sign (EIP-191) using the burning Base key.", Digest = "0x" + Convert.ToHexString(digest).ToLowerInvariant() }));
        }

        /// <summary>A holder's signed control of its exit (GetBridgeExitControlDigest), carried to the chain by this node.</summary>
        public sealed class BridgeExitControlRequest
        {
            public string BaseBurnTxHash { get; set; } = "";
            public string Action { get; set; } = "";
            public long FeeRate { get; set; }
            public string Signature { get; set; } = "";
        }

        /// <summary>
        /// Carries a holder's signed control of its exit to the chain: a higher fee rate, or a cancellation before any of the
        /// exit's transactions can be signed (refunded on Base). Checked as the chain checks it before it is sent.
        /// </summary>
        [HttpPost("SubmitBridgeExitControl")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SubmitBridgeExitControl([FromBody] BridgeExitControlRequest req)
        {
            try
            {
                if (req == null) return JsonConvert.SerializeObject(new { Success = false, Message = "A control carries BaseBurnTxHash, Action, FeeRate and Signature." });
                var control = new VerifiedXCore.Bitcoin.Attestation.ExitControl(req.BaseBurnTxHash ?? "", req.Action ?? "", req.FeeRate, req.Signature ?? "");
                var next = (Globals.LastBlock?.Height ?? 0) + 1;
                if (VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitControlRefusal(control, next) is { } refusal)
                    return JsonConvert.SerializeObject(new { Success = false, Message = refusal });
                var tx = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL,
                    VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitControlData(control));
                var (ok, why) = await VerifiedXCore.Bitcoin.Attestation.BtcReportService.SubmitAsync(tx, waitForAPeer: true);
                return JsonConvert.SerializeObject(new { Success = ok, Message = ok ? "The exit control was sent." : why, Hash = ok ? tx.Hash : null });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #region Privacy (vBTC shielded pool, Phase 7)

        /// <summary>Transparent vBTC → shielded (T→Z). Optional co-shield warning when local wallet has little shielded VFX for future fees.</summary>
        [HttpPost("ShieldVBTC")]
        public async Task<string> ShieldVBTC([FromBody] ShieldVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.FromAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "FromAddress required." });
                if (req.FromAddress.StartsWith("xRBX"))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Reserve-held vBTC cannot be shielded. Move it to a normal VFX address first." });
                if (!AddressValidateUtility.ValidateAddress(req.FromAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Invalid FromAddress." });
                var account = AccountData.GetSingleAccount(req.FromAddress);
                if (account == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "FromAddress not in local wallet." });

                var sw = PrivacyDbContext.Wallets().FindOne(x => x.TransparentSourceAddress == req.FromAddress);
                var vfxUnspent = PrivacyApiHelper.SumVfxUnspent(sw);
                string? coShieldWarning = vfxUnspent < Globals.PrivateTxFixedFee * 2
                    ? "Low or no shielded VFX for future ZK fees; consider also shielding VFX."
                    : null;

                var nonce = AccountStateTrei.GetNextNonce(req.FromAddress);
                var ts = TimeUtil.GetTime();
                if (!VbtcPrivateTransactionBuilder.TryBuildShield(
                        req.FromAddress,
                        req.VbtcContractUid,
                        req.VbtcAmount,
                        Globals.MinFeePerKB,
                        nonce,
                        ts,
                        req.RecipientZfxAddress,
                        req.Memo,
                        out var tx,
                        out var err,
                        DbContext.DB_Privacy))
                    return JsonConvert.SerializeObject(new { Success = false, Message = err ?? "Build failed." });

                tx!.Fee = req.TransparentFee ?? FeeCalcService.CalculateTXFee(tx);
                tx.BuildPrivate();
                var pk = account.GetPrivKey;
                if (pk == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Cannot sign (wallet locked?)." });
                var sig = SignatureService.CreateSignature(tx.Hash, pk, account.PublicKey);
                if (sig == "ERROR")
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Signature failed." });
                tx.Signature = sig;

                var (ok, json) = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx);
                if (!ok)
                    return json;
                return JsonConvert.SerializeObject(new { Success = true, Hash = tx.Hash, Message = "Broadcast.", CoShieldWarning = coShieldWarning });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.For(ex) });
            }
        }

        [HttpPost("UnshieldVBTC")]
        public async Task<string> UnshieldVBTC([FromBody] UnshieldVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "ZfxAddress required." });
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "No shielded wallet for zfx address." });
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return JsonConvert.SerializeObject(new { Success = false, Message = kmErr ?? "Keys" });

                var asset = VbtcPrivacyAsset.FormatAssetKey(req.VbtcContractUid);
                var candidates = w.UnspentCommitments?.Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, asset, StringComparison.Ordinal)).ToList() ?? new List<UnspentCommitment>();
                var fee = Globals.PrivateTxFixedFee;
                if (!CommitmentSelectionService.TrySelectInputs(candidates, req.TransparentVbtcAmount + fee, out var inputs, out _, out var selErr))
                    return JsonConvert.SerializeObject(new { Success = false, Message = selErr ?? "Input selection failed." });

                var vfxCandidates = w.UnspentCommitments?.Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal)).ToList() ?? new List<UnspentCommitment>();
                var vfxFeeNote = vfxCandidates.Where(c => c.Amount >= fee).OrderBy(c => c.Amount).FirstOrDefault();
                if (vfxFeeNote == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Need at least one shielded VFX note whose amount covers the fixed ZK fee. Co-shield VFX or consolidate notes first." });

                var ts = TimeUtil.GetTime();
                if (!VbtcPrivateTransactionBuilder.TryBuildUnshield(req.VbtcContractUid, inputs, req.TransparentVbtcAmount, req.TransparentToAddress, keys, ts, out var tx, out var berr, vfxFeeNote, DbContext.DB_Privacy))
                    return JsonConvert.SerializeObject(new { Success = false, Message = berr ?? "Build failed." });

                var (ok, json) = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);
                return ok ? JsonConvert.SerializeObject(new { Success = true, Hash = tx!.Hash, Message = "Broadcast." }) : json;
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.For(ex) });
            }
        }

        [HttpPost("PrivateTransferVBTC")]
        public async Task<string> PrivateTransferVBTC([FromBody] PrivateTransferVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "ZfxAddress required." });
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "No shielded wallet for zfx address." });
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return JsonConvert.SerializeObject(new { Success = false, Message = kmErr ?? "Keys" });

                var asset = VbtcPrivacyAsset.FormatAssetKey(req.VbtcContractUid);
                var candidates = w.UnspentCommitments?.Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, asset, StringComparison.Ordinal)).ToList() ?? new List<UnspentCommitment>();
                var fee = Globals.PrivateTxFixedFee;
                if (!CommitmentSelectionService.TrySelectInputs(candidates, req.PaymentAmount + fee, out var inputs, out _, out var selErr))
                    return JsonConvert.SerializeObject(new { Success = false, Message = selErr ?? "Input selection failed." });

                var vfxCandidates = w.UnspentCommitments?.Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal)).ToList() ?? new List<UnspentCommitment>();
                var vfxFeeNote = vfxCandidates.Where(c => c.Amount >= fee).OrderBy(c => c.Amount).FirstOrDefault();
                if (vfxFeeNote == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Need at least one shielded VFX note whose amount covers the fixed ZK fee. Co-shield VFX or consolidate notes first." });

                var ts = TimeUtil.GetTime();
                if (!VbtcPrivateTransactionBuilder.TryBuildPrivateTransfer(req.VbtcContractUid, inputs, req.PaymentAmount, req.RecipientZfxAddress, keys, ts, out var tx, out var berr, vfxFeeNote, DbContext.DB_Privacy))
                    return JsonConvert.SerializeObject(new { Success = false, Message = berr ?? "Build failed." });

                var (ok, json) = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);
                return ok ? JsonConvert.SerializeObject(new { Success = true, Hash = tx!.Hash, Message = "Broadcast." }) : json;
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.For(ex) });
            }
        }

        [HttpGet("GetShieldedVBTCBalance")]
        public Task<string> GetShieldedVBTCBalance([FromQuery] string zfxAddress, [FromQuery] string scUID)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(zfxAddress) || string.IsNullOrWhiteSpace(scUID))
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = "zfxAddress and scUID required." }));
                var w = ShieldedWalletService.FindByZfxAddress(zfxAddress);
                if (w == null)
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, Balance = 0.0m }));
                var asset = VbtcPrivacyAsset.FormatAssetKey(scUID);
                var sum = w.UnspentCommitments?.Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, asset, StringComparison.Ordinal)).Sum(c => c.Amount) ?? 0;
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, Balance = sum, Asset = asset }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.For(ex) }));
            }
        }

        [HttpGet("GetShieldedVBTCPoolState/{scUID}")]
        public Task<string> GetShieldedVBTCPoolState(string scUID)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(scUID))
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = "scUID required." }));
                var st = VBTCPrivacyService.GetPoolState(scUID);
                if (st == null)
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, Asset = VbtcPrivacyAsset.FormatAssetKey(scUID), CurrentMerkleRoot = (string?)null, TotalCommitments = 0L, TotalShieldedSupply = 0.0M, LastUpdateHeight = 0L }));
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, st.AssetType, st.CurrentMerkleRoot, st.TotalCommitments, st.TotalShieldedSupply, st.LastUpdateHeight }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.For(ex) }));
            }
        }

        #endregion

        #region Base Bridge Operations

        /// <summary>
        /// Lock vBTC for bridging to Base, the same way as the wallet route (/wallet/api/vbtc/bridge/toBase): this node
        /// checks that the owner's derived Base address has ETH for gas before anything is broadcast, then broadcasts the
        /// lock and, once it confirms, collects the validators' signatures and sends mintWithProof from that address.
        /// </summary>
        /// <param name="payload">Bridge lock request</param>
        /// <returns>Lock ID and status</returns>
        [HttpPost("BridgeToBase")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> BridgeToBase([FromBody] VBTCBridgeLockPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (string.IsNullOrEmpty(payload.SmartContractUID))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "SmartContractUID is required" });

                if (string.IsNullOrEmpty(payload.OwnerAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "OwnerAddress is required" });

                if (string.IsNullOrEmpty(payload.EvmDestination))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "EvmDestination is required" });

                // Validate EVM address format
                if (!payload.EvmDestination.StartsWith("0x") || payload.EvmDestination.Length != 42)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "EvmDestination must be a valid EVM address (0x + 40 hex chars)" });

                if (payload.Amount <= 0)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Amount must be greater than zero" });

                if (AccountData.GetSingleAccount(payload.OwnerAddress) == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "OwnerAddress must be a wallet account on this node (required to sign VBTC_V2_BRIDGE_LOCK)." });

                // Check available balance using existing service
                var balResult = await Services.VBTCService.TryGetAvailableTransparentVbtcBalance(
                    payload.SmartContractUID, payload.OwnerAddress);

                if (!balResult.success)
                    return JsonConvert.SerializeObject(new { Success = false, Message = balResult.error ?? "Failed to check balance" });

                // Deduct local bridge reservations not yet reflected in state trei (see BridgeLockRecord.GetLockedAmount)
                var alreadyLocked = BridgeLockRecord.GetLockedAmount(payload.OwnerAddress, payload.SmartContractUID);
                var availableBalance = balResult.availableBalance - alreadyLocked;

                if (payload.Amount > availableBalance)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = $"Insufficient available balance. Available: {availableBalance} BTC, Requested: {payload.Amount} BTC, Reserved (pending VFX confirmation): {alreadyLocked} BTC"
                    });
                }

                var bridge = await Services.UserBridgeMintService.ExecuteBridgeToBase(
                    payload.SmartContractUID, payload.OwnerAddress, payload.Amount, payload.EvmDestination);
                if (!bridge.Success)
                    return JsonConvert.SerializeObject(new { Success = false, Message = bridge.Message, LockId = bridge.LockId });

                var lockId = bridge.LockId;
                var vfxTxHash = bridge.VfxTxHash;
                if (BridgeLockRecord.GetByLockId(lockId) == null)
                {
                    return JsonConvert.SerializeObject(new
                    {
                        Success = false,
                        Message = "VFX lock transaction was broadcast but saving the local bridge record failed. Check wallet transactions.",
                        LockId = lockId,
                        VfxLockTxHash = vfxTxHash
                    });
                }
                var amountSats = (long)(payload.Amount * 100_000_000M);

                LogUtility.Log($"[BaseBridge] VFX bridge lock broadcast. LockId: {lockId}, Tx: {vfxTxHash}, Amount: {payload.Amount} BTC, To: {payload.EvmDestination}",
                    "VBTCController.BridgeToBase");

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "vBTC bridge lock transaction broadcast",
                    LockId = lockId,
                    VfxLockTxHash = vfxTxHash,
                    SmartContractUID = payload.SmartContractUID,
                    Amount = payload.Amount,
                    AmountSats = amountSats,
                    EvmDestination = payload.EvmDestination,
                    Status = bridge.Message,
                    BridgeEnabled = VbtcBaseBridge.IsEnabled
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get bridge lock status by lock ID
        /// </summary>
        [HttpGet("GetBridgeLockStatus/{lockId}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetBridgeLockStatus(string lockId)
        {
            try
            {
                var record = BridgeLockRecord.GetByLockId(lockId);
                if (record == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Bridge lock not found" });

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Bridge lock found",
                    Lock = record
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Validator node: sign the VBTCb mint message for a confirmed VFX bridge lock.
        /// Casters POST the same <see cref="MintAttestationRequest"/> body to each validator; response uses lowercase <c>success</c> / <c>signature</c> for collector compatibility.
        /// </summary>
        [HttpPost("SignMintAttestation")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SignMintAttestation([FromBody] MintAttestationRequest request)
        {
            try
            {
                if (request == null)
                    return JsonConvert.SerializeObject(new { success = false, message = "Payload cannot be null" });

                var (ok, sig, err) = await Services.BaseBridgeAttestationService.HandleMintAttestationRequest(request);
                if (!ok)
                    return JsonConvert.SerializeObject(new { success = false, message = err ?? "Signing failed" });

                return JsonConvert.SerializeObject(new { success = true, signature = sig });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, message = ApiErrorText.For(ex) });
            }
        }

        /// <summary>
        /// Validator node: sign the vBTCb contract's Refund(to, amount, burnId) for a refund the chain recorded
        /// (<see cref="RefundAttestationRequest"/>); same answer shape as SignMintAttestation.
        /// </summary>
        [HttpPost("SignRefundAttestation")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> SignRefundAttestation([FromBody] RefundAttestationRequest request)
        {
            try
            {
                if (request == null)
                    return JsonConvert.SerializeObject(new { success = false, message = "Payload cannot be null" });
                var (ok, sig, err) = await Services.BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(request);
                return ok
                    ? JsonConvert.SerializeObject(new { success = true, signature = sig })
                    : JsonConvert.SerializeObject(new { success = false, message = err ?? "Signing failed" });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { success = false, message = ApiErrorText.For(ex) });
            }
        }

        /// <summary>A refund the chain recorded for a Base burn VFX cannot pay (VBTCBridgeRefundState), by its exact id.</summary>
        [HttpGet("GetBridgeRefund/{refundId}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public string GetBridgeRefund(string refundId)
        {
            try
            {
                var refund = VBTCBridgeRefundState.Get(refundId);
                return refund == null
                    ? JsonConvert.SerializeObject(new { Success = false, Message = "No refund recorded under this id" })
                    : JsonConvert.SerializeObject(new { Success = true, Refund = refund });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.For(ex) });
            }
        }

        /// <summary>
        /// Returns in-memory mint attestation progress for a lock ID on this node (caster-collected signatures).
        /// </summary>
        [HttpGet("GetMintAttestation/{lockId}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> GetMintAttestation(string lockId)
        {
            try
            {
                var state = Services.BaseBridgeAttestationService.GetAttestationState(lockId);
                if (state == null)
                    return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = "No attestation state for this lock on this node" }));

                return Task.FromResult(JsonConvert.SerializeObject(new { Success = true, Attestation = state }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.For(ex) }));
            }
        }

        /// <summary>
        /// List all bridge locks for a contract
        /// </summary>
        [HttpGet("GetBridgeLocks/{scUID}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetBridgeLocks(string scUID)
        {
            try
            {
                var records = BridgeLockRecord.GetBySmartContract(scUID);
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = $"Found {records.Count} bridge locks",
                    Locks = records
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// List all bridge locks for an owner address (across all contracts)
        /// </summary>
        [HttpGet("GetBridgeLocksByOwner/{ownerAddress}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetBridgeLocksByOwner(string ownerAddress)
        {
            try
            {
                var records = BridgeLockRecord.GetByOwner(ownerAddress);
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = $"Found {records.Count} bridge locks for owner",
                    Locks = records
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Deprecated: VBTCb does not use a relay-key queue. Mint uses validator attestations and caster-submitted mintWithProof.
        /// </summary>
        [HttpPost("RelayPendingBridgeLocks")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public Task<string> RelayPendingBridgeLocks()
        {
            return Task.FromResult(JsonConvert.SerializeObject(new
            {
                Success = false,
                Message = "VBTCb has no relay queue. Use SignMintAttestation on validators and caster flow for mintWithProof after the VFX lock confirms."
            }));
        }

        /// <summary>
        /// Get vBTC.b balance on Base for a given EVM address
        /// </summary>
        [HttpGet("GetBaseBalance/{evmAddress}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetBaseBalance(string evmAddress)
        {
            try
            {
                var result = await VbtcBaseBridge.GetBaseBalance(evmAddress);
                return JsonConvert.SerializeObject(new
                {
                    Success = result.Success,
                    Message = result.Message,
                    EvmAddress = evmAddress,
                    VBTCbBalance = result.Balance,
                    ContractAddress = VbtcBaseBridge.VBTCbContractAddress,
                    Network = VbtcBaseBridge.BaseNetworkDisplayName,
                    ChainId = VbtcBaseBridge.BaseChainId
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get bridge configuration status
        /// </summary>
        [HttpGet("GetBridgeStatus")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetBridgeStatus()
        {
            try
            {
                var pendingAttestations = BridgeLockRecord.GetPendingV2Attestations().Count;
                var totalSupply = VbtcBaseBridge.CanReadVbtcToken
                    ? await VbtcBaseBridge.GetBaseTotalSupply()
                    : (false, 0M, "Not configured");

                var sync = BridgeExitSyncState.GetOrCreate();
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    BridgeEnabled = VbtcBaseBridge.IsEnabled,
                    ExitWatchConfigured = VbtcBaseBridgeExit.IsConfigured,
                    BaseRpcUrl = VbtcBaseBridge.BaseRpcUrl,
                    VBTCbContractAddress = VbtcBaseBridge.VBTCbContractAddress,
                    BaseChainId = VbtcBaseBridge.BaseChainId,
                    PendingV2Attestations = pendingAttestations,
                    BaseTotalSupply = totalSupply.Item2,
                    ExitPollLastScannedBlock = sync.LastScannedBlock,
                    Network = VbtcBaseBridge.BaseNetworkDisplayName
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Returns the contract address, chainId, and ABI needed by the frontend to call mintWithProof via MetaMask.
        /// </summary>
        [HttpGet("GetBridgeConfig")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public string GetBridgeConfig()
        {
            return JsonConvert.SerializeObject(new
            {
                Success = true,
                IsEnabled = VbtcBaseBridge.IsEnabled,
                ContractAddress = VbtcBaseBridge.ContractAddress,
                ChainId = VbtcBaseBridge.BaseChainId,
                Network = VbtcBaseBridge.BaseNetworkDisplayName,
                // From Globals.BaseBridgeV6Height the contract is V6 (TM-B2): its ABI, and its message version.
                Abi = Services.VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1) == Services.VbtcbTypedData.MessageVersionV6
                    ? Services.BaseBridgeService.CONTRACT_ABI_V6 : Services.BaseBridgeService.CONTRACT_ABI,
                MessageVersion = Services.VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1),
            });
        }

        /// <summary>
        /// Configure the Base bridge at runtime (alternative to environment variables).
        /// WARNING: Only use in development/demo. In production, use environment variables.
        /// </summary>
        [HttpPost("ConfigureBridge")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> ConfigureBridge([FromBody] VBTCBridgeConfigPayload payload)
        {
            try
            {
                if (payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Payload cannot be null" });

                if (!string.IsNullOrEmpty(payload.BaseRpcUrl))
                    VbtcBaseBridge.BaseRpcUrl = payload.BaseRpcUrl;

                if (!string.IsNullOrEmpty(payload.VBTCbContractAddress))
                    VbtcBaseBridge.VBTCbContractAddress = payload.VBTCbContractAddress;

                if (payload.BaseChainId > 0)
                    VbtcBaseBridge.BaseChainId = payload.BaseChainId;

                LogUtility.Log($"[BaseBridge] Configuration updated via API. Enabled: {VbtcBaseBridge.IsEnabled}",
                    "VBTCController.ConfigureBridge");

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Bridge configuration updated",
                    BridgeEnabled = VbtcBaseBridge.IsEnabled,
                    BaseRpcUrl = VbtcBaseBridge.BaseRpcUrl,
                    VBTCbContractAddress = VbtcBaseBridge.VBTCbContractAddress,
                    BaseChainId = VbtcBaseBridge.BaseChainId
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Manually poll Base for <c>burnForExit</c> / <c>ExitBurned</c> and unlock matching VFX locks (same as background worker).
        /// </summary>
        [HttpPost("PollBaseExitBurns")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> PollBaseExitBurns()
        {
            try
            {
                var result = await VbtcBaseBridgeExit.PollOnce();
                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Processed = result.Processed,
                    ScannedToBlock = result.ScannedToBlock,
                    Message = result.Message
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Reset the exit burn scan cursor to rescan from a specific Base block number.
        /// Use this to re-detect missed burn events (e.g. VfxExitBurned, BTCExitBurned).
        /// The background loop will automatically rescan from the specified block on its next tick.
        /// </summary>
        [HttpPost("RescanExitBurns/{fromBlock}")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public string RescanExitBurns(long fromBlock)
        {
            try
            {
                var result = VbtcBaseBridgeExit.RescanFromBlock(fromBlock);
                return JsonConvert.SerializeObject(new
                {
                    result.Success,
                    result.Message
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        #endregion

        #endregion

        #region FROST Contract Blacklist

        /// <summary>
        /// Manually blacklist a contract's FROST keys (e.g., contracts DKG'd before the participant ordering fix).
        /// Blacklisted contracts are skipped during BTC exit contract selection.
        /// </summary>
        [HttpPost("InvalidateFrostContract/{scUID}")]
        public IActionResult InvalidateFrostContract(string scUID)
        {
            if (string.IsNullOrWhiteSpace(scUID))
                return BadRequest(new { Success = false, Message = "scUID is required" });

            FrostBlacklist.Blacklist(scUID, "Manually invalidated via API");
            return Ok(new { Success = true, Message = $"Contract {scUID} has been blacklisted for FROST signing (24h TTL)" });
        }

        /// <summary>
        /// Remove a contract from the FROST blacklist (e.g., after successful re-DKG).
        /// </summary>
        [HttpPost("RemoveFrostBlacklist/{scUID}")]
        public IActionResult RemoveFrostBlacklist(string scUID)
        {
            if (string.IsNullOrWhiteSpace(scUID))
                return BadRequest(new { Success = false, Message = "scUID is required" });

            var removed = FrostBlacklist.Remove(scUID);
            return Ok(new { Success = true, Message = removed ? $"Contract {scUID} removed from blacklist" : $"Contract {scUID} was not in the blacklist" });
        }

        /// <summary>
        /// List all currently blacklisted FROST contracts.
        /// </summary>
        [HttpGet("GetFrostBlacklist")]
        public IActionResult GetFrostBlacklist()
        {
            var blacklist = FrostBlacklist.GetAll();
            return Ok(new { Success = true, Blacklist = blacklist });
        }

        #endregion
    }

    #region Payload Models

    public class VBTCContractPayload
    {
        public string OwnerAddress { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string? Ticker { get; set; }
        public string? ImageBase { get; set; }
        /// <summary>
        /// Optional: Ceremony ID from a completed MPC ceremony
        /// If provided, the deposit address from the ceremony will be used
        /// If not provided, you must call InitiateMPCCeremony first
        /// </summary>
        public string? CeremonyId { get; set; }
        /// <summary>S3C §5: when minting a public companion, the linked S3C contract's scUID.</summary>
        public string? LinkedContractUID { get; set; }
    }

    public class S3CAutoBridgePayload
    {
        public string S3CContractUID { get; set; }
        public string RequesterAddress { get; set; }   // holds S3C vBTC, owns/creates the companion, signs
        public decimal Amount { get; set; }
        public string EvmDestination { get; set; }     // where vBTC.b mints (0x...)
        public decimal? PriorityFee { get; set; }      // optional, as InitiateMPCCeremony's: for creating the companion
    }

    public class VBTCTransferPayload
    {
        public string SmartContractUID { get; set; }
        public string FromAddress { get; set; }
        public string ToAddress { get; set; }
        public decimal Amount { get; set; }
    }

    /// <summary>
    /// Payload for GetRawTransferVBTCMultiData — the offline-signing counterpart of
    /// TransferVBTCMulti. No SmartContractUID: the contracts come from <see cref="Inputs"/>, or are
    /// chosen by the node when Inputs is omitted.
    /// </summary>
    public class VBTCTransferMultiRawPayload
    {
        /// <summary>The sending VFX address; it signs the returned Hash offline.</summary>
        public string FromAddress { get; set; }
        public string ToAddress { get; set; }
        /// <summary>Total vBTC to send — must equal the sum of Inputs when Inputs is supplied.</summary>
        public decimal TotalAmount { get; set; }
        /// <summary>
        /// Explicit per-contract allocation. Recommended for wallets holding their own keys: it is
        /// preflighted against the state trei, so it works for contracts this node has no local
        /// record of. Omit to let the node allocate from its local contract table.
        /// </summary>
        public List<VBTCV2MultiTransferInput>? Inputs { get; set; }
        /// <summary>
        /// Optional nonce override for callers running their own per-address counter. Omit to use
        /// the node's mempool-aware next nonce (safe for sequential build→submit). Required when
        /// building several TXs before submitting any — they would otherwise share a nonce. Must
        /// not be below the node's next nonce; the response echoes both.
        /// </summary>
        public long? Nonce { get; set; }
    }

    public class VBTCTransferMultiPayload
    {
        public string FromAddress { get; set; }
        public string ToAddress { get; set; }
        /// <summary>
        /// Total vBTC to send. The node auto-allocates it across the sender's spendable
        /// contracts (largest available balance first) into one transaction.
        /// </summary>
        public decimal TotalAmount { get; set; }
    }

    /// <summary>
    /// Payload for GetRawRequestWithdrawalMultiTxData — the offline-signing counterpart of
    /// RequestWithdrawalMulti. No SmartContractUID: the vaults come from <see cref="Inputs"/>, or
    /// are chosen by the node when Inputs is omitted.
    /// </summary>
    public class VBTCWithdrawalMultiRawPayload
    {
        /// <summary>The VFX address requesting the withdrawal; it signs the returned Hash offline.</summary>
        public string RequestorAddress { get; set; }
        public string BTCAddress { get; set; }
        /// <summary>Total vBTC to withdraw — must equal the sum of Inputs when Inputs is supplied.</summary>
        public decimal TotalAmount { get; set; }
        /// <summary>Bitcoin fee rate (sats/vB), charged once PER allocated contract.</summary>
        public int FeeRate { get; set; }
        /// <summary>
        /// Explicit per-contract allocation. Recommended for wallets holding their own keys: it is
        /// preflighted against the state trei, so it works for contracts this node has no local
        /// record of. Omit to let the node allocate from its local contract table.
        /// </summary>
        public List<VBTCV2MultiWithdrawalInput>? Inputs { get; set; }
        /// <summary>
        /// Optional client-generated unique id, carried into tx.Data so a RequestWithdrawalRaw
        /// pre-registration row is updated at mine time instead of duplicated.
        /// </summary>
        public string? UniqueId { get; set; }
    }

    /// <summary>Payload for CompleteWithdrawalMulti — the REQUEST tx hash identifies every share.</summary>
    public class VBTCWithdrawalCompleteMultiPayload
    {
        public string WithdrawalRequestHash { get; set; }
    }

    public class VBTCWithdrawalPayload
    {
        /// <summary>
        /// The contract to withdraw from. RequestWithdrawal needs it; RequestWithdrawalMulti does not use it (it allocates
        /// across every contract the requestor holds), so it is optional here and each route checks it itself.
        /// </summary>
        public string? SmartContractUID { get; set; }
        /// <summary>
        /// The VFX address requesting withdrawal. Can be any address with a vBTC balance — not just the contract owner.
        /// </summary>
        public string RequestorAddress { get; set; }
        public string BTCAddress { get; set; }
        public decimal Amount { get; set; }
        public int FeeRate { get; set; }
        /// <summary>
        /// Optional client-generated unique id. Web wallets that pre-registered via
        /// RequestWithdrawalRaw MUST pass the same UniqueId here — StateData stores it as the mined
        /// record's OriginalUniqueId, which lets the Save dedup UPDATE the local pre-registration
        /// row (stamping the real TransactionHash and mined height) instead of inserting a second,
        /// forever-incomplete row.
        /// </summary>
        public string? UniqueId { get; set; }
    }

    public class VBTCWithdrawalCompletePayload
    {
        public string SmartContractUID { get; set; }
        public string WithdrawalRequestHash { get; set; }
    }

    public class VBTCCancellationPayload
    {
        public string SmartContractUID { get; set; }
        public string OwnerAddress { get; set; }
        public string WithdrawalRequestHash { get; set; }
        // Optional: CancelWithdrawal reads neither. Declared as plain strings they were required by model validation, so a
        // request without them (a watched vault's cancel has neither) was answered 400 before the action ran.
        public string? BTCTxHash { get; set; }
        public string? FailureProof { get; set; }
    }

    public class VBTCCancellationVotePayload
    {
        public string CancellationUID { get; set; }
        public string ValidatorAddress { get; set; }
        public bool Approve { get; set; }
        public string ValidatorSignature { get; set; }
    }

    // Raw Contract Creation Payload Models (for external/pre-signed requests)

    public class VBTCContractRawPayload
    {
        public string OwnerAddress { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string? Ticker { get; set; }
        public string? ImageBase { get; set; }
        public string CeremonyId { get; set; }           // Ceremony ID from completed MPC ceremony
        public long Timestamp { get; set; }              // Unix timestamp
        public string UniqueId { get; set; }             // Unique request ID (prevents replay)
        public string OwnerSignature { get; set; }       // Signature of request data
        public string? LinkedContractUID { get; set; }   // S3C §5: linked S3C contract for a public companion
    }

    // Raw Withdrawal Payload Models (for external/pre-signed requests)

    public class VBTCWithdrawalRawPayload
    {
        public string VFXAddress { get; set; }           // Owner's VFX address
        public string BTCAddress { get; set; }           // BTC destination
        public string SmartContractUID { get; set; }
        public decimal Amount { get; set; }
        public int FeeRate { get; set; }
        public long Timestamp { get; set; }              // Unix timestamp
        public string UniqueId { get; set; }             // Unique request ID (prevents replay)
        public string VFXSignature { get; set; }         // Signature of request data
        public bool IsTest { get; set; }                 // Testnet flag
    }

    public class VBTCCancellationRawPayload
    {
        public string SmartContractUID { get; set; }
        public string OwnerAddress { get; set; }
        public string WithdrawalRequestHash { get; set; }
        public string? BTCTxHash { get; set; }           // Optional, as on VBTCCancellationPayload (signed as "" when absent)
        public string? FailureProof { get; set; }        // Optional; proof of BTC TX failure
        public long Timestamp { get; set; }
        public string UniqueId { get; set; }
        public string OwnerSignature { get; set; }       // VFX signature
    }

    // Raw TX Submission Model (for all GetRaw*/SendRaw* endpoint pairs)

    public class RawVBTCTxSubmission
    {
        /// <summary>TX hash that was returned by GetRaw*Data (the value the client signed).</summary>
        public string Hash { get; set; } = "";
        /// <summary>ECDSA base64 signature over UTF8(Hash).</summary>
        public string Signature { get; set; } = "";
        /// <summary>Hex-encoded secp256k1 public key of the signing account.</summary>
        public string PublicKey { get; set; } = "";
    }

    // Raw Complete Withdrawal TX Payload (for web wallet — records VFX withdrawal completion after BTC broadcast)

    public class RawCompleteWithdrawalTxPayload
    {
        public string SmartContractUID { get; set; } = "";
        /// <summary>The withdrawal requestor's VFX address (FromAddress for the completion TX).</summary>
        public string FromAddress { get; set; } = "";
        public string WithdrawalRequestHash { get; set; } = "";
        /// <summary>The BTC transaction hash from the FROST signing result (after wallet broadcasts to Bitcoin).</summary>
        public string BTCTransactionHash { get; set; } = "";
        /// <summary>Withdrawal amount in BTC.</summary>
        public decimal Amount { get; set; }
        /// <summary>BTC destination address.</summary>
        public string BTCDestination { get; set; } = "";
    }

    // Raw Withdrawal Cancel TX Payload

    /// <summary>A requester raises the Bitcoin fee of its pinned withdrawal (vaults the chain watches).</summary>
    public class ExecuteS3CVaultMoveRawPayload
    {
        public string SmartContractUID { get; set; } = "";
        public string OwnerAddress { get; set; } = "";
        /// <summary>The key UID PrepareS3CVaultMoveRaw gave.</summary>
        public string CeremonyId { get; set; } = "";
        public string SessionId { get; set; } = "";
        public long StartTimestamp { get; set; }
        public string StartSignature { get; set; } = "";
        public long ShareDistributionTimestamp { get; set; }
        public string ShareDistributionSignature { get; set; } = "";
        public string? DelegationSignature { get; set; }
    }

    public class VBTCS3CVaultMovePayload
    {
        public string SmartContractUID { get; set; } = "";
        /// <summary>The vault's owner: it signs the move request and leads the key ceremony.</summary>
        public string OwnerAddress { get; set; } = "";
        /// <summary>The S3C validators to hold the new key. Empty: this node's configured S3C pool.</summary>
        public List<string>? To { get; set; }
    }

    public class VBTCWithdrawalFeeBumpPayload
    {
        public string SmartContractUID { get; set; } = "";
        /// <summary>The address that requested the withdrawal; it signs the fee bump.</summary>
        public string RequestorAddress { get; set; } = "";
        public string WithdrawalRequestHash { get; set; } = "";
        /// <summary>The new fee rate, sat/vB. Above the rate the withdrawal's newest Bitcoin transaction pays.</summary>
        public long FeeRate { get; set; }
    }

    public class VBTCWithdrawalCancelTxPayload
    {
        public string SmartContractUID { get; set; } = "";
        public string RequestorAddress { get; set; } = "";
        public string WithdrawalRequestHash { get; set; } = "";
    }

    // Raw MPC Ceremony Payload Models (for web wallet pre-signed auth)

    // Raw Complete Withdrawal Payload Models (for web wallet pre-signed FROST auth)

    public class PrepareCompleteWithdrawalRawPayload
    {
        public string OwnerAddress { get; set; } = "";
        public string SmartContractUID { get; set; } = "";
        public string WithdrawalRequestHash { get; set; } = "";
    }

    public class ExecuteCompleteWithdrawalRawPayload
    {
        public string OwnerAddress { get; set; } = "";
        public string SmartContractUID { get; set; } = "";
        public string WithdrawalRequestHash { get; set; } = "";
        public string SessionId { get; set; } = "";
        public long StartTimestamp { get; set; }
        public string StartSignature { get; set; } = "";
        public long ShareDistributionTimestamp { get; set; }
        public string ShareDistributionSignature { get; set; } = "";
        /// <summary>Delegated withdrawal amount (BTC). Passed through if local DB doesn't have the withdrawal request.</summary>
        public decimal Amount { get; set; }
        /// <summary>Delegated BTC destination address.</summary>
        public string BTCDestination { get; set; } = "";
        /// <summary>Delegated fee rate (sats/vB).</summary>
        public int FeeRate { get; set; }
        /// <summary>
        /// Per-input start signatures for MULTI-INPUT withdrawals. PrepareCompleteWithdrawalRaw
        /// returns one StartMessage per transaction input (each with its own derived session id);
        /// sign each and return them here. Input 0's signature may be supplied either here or via
        /// the legacy top-level StartSignature. Omit entirely for single-input withdrawals.
        /// </summary>
        public List<StartSignatureEntry>? StartSignatures { get; set; }
    }

    /// <summary>One signed ceremony-start message for a specific transaction input.</summary>
    public class StartSignatureEntry
    {
        public int InputIndex { get; set; }
        public string Signature { get; set; } = "";
    }

    public class PrepareMPCCeremonyRawPayload
    {
        public string OwnerAddress { get; set; } = "";
        /// <summary>
        /// Optional: the priority fee in VFX the owner chooses to sign, 1 at least and 20 at most, for example the one GetCeremonyStatus named
        /// (PriorityFeeThatWins) after its last creation was outbid. Of a fee above 1 only the first transactions are sent, for what the owner
        /// did not pay in the last blocks. 1 when not given.
        /// </summary>
        public decimal? PriorityFee { get; set; }
    }

    public class RawCeremonySession
    {
        public string SessionId { get; set; } = "";
        public long StartTimestamp { get; set; }
        public string StartSignature { get; set; } = "";
        public long ShareDistributionTimestamp { get; set; }
        public string ShareDistributionSignature { get; set; } = "";
        /// <summary>From the signed-start height (TM-K1): the vault UID PrepareMPCCeremonyRaw gave this rerun, and the owner's signature over its DelegationMessage.</summary>
        public string? ContractUid { get; set; }
        public string? DelegationSignature { get; set; }
    }

    public class ExecuteMPCCeremonyRawPayload
    {
        /// <summary>
        /// Optional: PrepareMPCCeremonyRaw's PriorityFeeTransactions, each signed by the owner (its Hash), in the order given. Sent only
        /// if validators' key ceremony places are full (DkgPriorityFee); never sent otherwise.
        /// </summary>
        public List<VerifiedXCore.Models.Transaction>? PriorityFeeTransactions { get; set; }
        public string OwnerAddress { get; set; } = "";
        public string CeremonyId { get; set; } = "";
        public string SessionId { get; set; } = "";
        public long StartTimestamp { get; set; }
        public string StartSignature { get; set; } = "";
        public long ShareDistributionTimestamp { get; set; }
        public string ShareDistributionSignature { get; set; } = "";
        /// <summary>From the signed-start height (TM-K1): the owner's signature over the DelegationMessage PrepareMPCCeremonyRaw returned.</summary>
        public string? DelegationSignature { get; set; }
        /// <summary>Optional signed sessions from the RetrySessions of PrepareMPCCeremonyRaw: one ceremony rerun each.</summary>
        public List<RawCeremonySession>? RetrySessions { get; set; }
    }

    // Base Bridge Payload Models

    public class VBTCBridgeLockPayload
    {
        public string SmartContractUID { get; set; } = string.Empty;
        public string OwnerAddress { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string EvmDestination { get; set; } = string.Empty;
    }

    public class VBTCBridgeConfigPayload
    {
        public string? BaseRpcUrl { get; set; }
        public string? VBTCbContractAddress { get; set; }
        public int BaseChainId { get; set; } = 0;
    }

    #endregion
}

