using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Linq;

namespace VerifiedXCore.Controllers
{
    [Route("valapi/[controller]")]
    [ApiController]
    public class ValidatorController : ControllerBase
    {
        [HttpGet]
        public ActionResult<string> Get()
        {
            return "Hello from ValidatorController!";
        }

        #region vBTC V2 Bridge Endpoints

        /// <summary>
        /// Validators sign a mint attestation for a VFX bridge lock.
        /// Called by the user's node (or any node) to collect validator ECDSA signatures
        /// for the VBTCb <c>mintWithProof</c> call on Base.
        /// </summary>
        [HttpPost]
        [Route("SignMintAttestation")]
        public async Task<ActionResult<string>> SignMintAttestation([FromBody] Bitcoin.Models.MintAttestationRequest? request)
        {
            var reqIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            try
            {
                if (request == null)
                {
                    LogUtility.Log($"[BridgeAttest] SignMintAttestation: empty request body from IP={reqIp}", "ValidatorController.SignMintAttestation");
                    return BadRequest(JsonConvert.SerializeObject(new { success = false, error = "Empty request body" }));
                }

                LogUtility.Log($"[BridgeAttest] SignMintAttestation request from IP={reqIp}: lockId={request.LockId}, evmDest={request.EvmDestination}, amountSats={request.AmountSats}, nonce={request.Nonce}, chainId={request.ChainId}, contract={request.ContractAddress}, scUID={request.SmartContractUID}", "ValidatorController.SignMintAttestation");

                var (success, signatureHex, error) = await Bitcoin.Services.BaseBridgeAttestationService.HandleMintAttestationRequest(request);

                if (success)
                {
                    LogUtility.Log($"[BridgeAttest] SignMintAttestation SUCCESS for lockId={request.LockId}. Signature={signatureHex?.Substring(0, Math.Min(20, signatureHex?.Length ?? 0))}...", "ValidatorController.SignMintAttestation");
                    return Ok(JsonConvert.SerializeObject(new { success = true, signature = signatureHex }));
                }
                else
                {
                    LogUtility.Log($"[BridgeAttest] SignMintAttestation REJECTED for lockId={request.LockId}: {error}", "ValidatorController.SignMintAttestation");
                    return Ok(JsonConvert.SerializeObject(new { success = false, error = error ?? "Attestation failed" }));
                }
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[BridgeAttest] SignMintAttestation EXCEPTION for lockId={request?.LockId}: {ex.Message}", "ValidatorController.SignMintAttestation");
                return StatusCode(500, JsonConvert.SerializeObject(new { success = false, error = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// Validators sign the vBTCb contract's Refund(to, amount, burnId) for a refund the chain recorded
        /// (BaseBridgeAttestationService.HandleRefundAttestationRequest). Called by the refund's holder's node or wallet.
        /// </summary>
        [HttpPost]
        [Route("SignRefundAttestation")]
        public async Task<ActionResult<string>> SignRefundAttestation([FromBody] Bitcoin.Models.RefundAttestationRequest? request)
        {
            try
            {
                if (request == null)
                    return BadRequest(JsonConvert.SerializeObject(new { success = false, error = "Empty request body" }));
                var (success, signatureHex, error) = await Bitcoin.Services.BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(request);
                return Ok(success
                    ? JsonConvert.SerializeObject(new { success = true, signature = signatureHex })
                    : JsonConvert.SerializeObject(new { success = false, error = error ?? "Attestation failed" }));
            }
            catch (Exception ex)
            {
                return StatusCode(500, JsonConvert.SerializeObject(new { success = false, error = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// Validators sign a vBTCb validator addition or removal (BaseValidatorSyncService). Publicly reachable: the node
        /// signs only the change it computes itself for the current epoch, so the caller chooses nothing that is signed.
        /// </summary>
        [HttpPost]
        [Route("SignValidatorUpdate")]
        public async Task<ActionResult<string>> SignValidatorUpdate([FromBody] Bitcoin.Services.BaseValidatorSyncService.ValidatorUpdateSignRequest? request)
        {
            var reqIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            try
            {
                var leftOutSigned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var here = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var (signature, reason) = await Bitcoin.Services.BaseValidatorSyncService.SignValidatorUpdateAsync(request, leftOutSigned, here);
                if (signature == null)
                {
                    LogUtility.Log($"[BaseValidatorSync] SignValidatorUpdate REJECTED from IP={reqIp}, action={request?.Action}, epoch={request?.VfxBlockHeight}: {reason}",
                        "ValidatorController.SignValidatorUpdate");
                    // A part refused because a candidate it leaves out signed its own seat here: that signature goes back to the
                    // member that asked, which can then send the full list. So does what a new seat signed to show that it is there.
                    // Sent with 200 so the asker reads the body.
                    if (leftOutSigned.Count > 0)
                        return Ok(JsonConvert.SerializeObject(new { Success = false, Message = reason, LeftOutSignatures = leftOutSigned, Here = here }));
                    return StatusCode(403, JsonConvert.SerializeObject(new { Success = false, Message = reason }));
                }
                // One that signs hands the same back for those in the request that are not shown to be there: the asker may hold nothing of them.
                return Ok(leftOutSigned.Count > 0 ? JsonConvert.SerializeObject(new { Success = true, Signature = signature, LeftOutSignatures = leftOutSigned, Here = here })
                    : here.Count > 0 ? JsonConvert.SerializeObject(new { Success = true, Signature = signature, Here = here })
                    : JsonConvert.SerializeObject(new { Success = true, Signature = signature }));
            }
            catch (Exception ex)
            {
                return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// The node operator signs a vBTCb contract change with this validator's Base key: UPGRADE (V3), or on V4
        /// PROPOSE_UPGRADE, PROPOSE_UPGRADE_DELAY, PROPOSE_REMOVAL, CANCEL_PENDING (BaseAdminSigningService). Localhost only:
        /// these signatures change the contract's code and validator set, so only the operator asks for them. That holds
        /// for PROPOSE_REMOVAL's NotSigningOnBase too (a validator still seen on VFX that the operator names as not signing
        /// on Base): it is read here and nowhere else, so no other caller can have this node sign for, or stop vetoing for,
        /// a live validator.
        /// </summary>
        [HttpPost]
        [OperatorRoute]
        [Route("SignBaseAdminAction")]
        public async Task<ActionResult<string>> SignBaseAdminAction([FromBody] Bitcoin.Services.BaseAdminSigningService.Request? request)
        {
            try
            {
                var result = await Bitcoin.Services.BaseAdminSigningService.SignAsync(request);
                return result.Success ? Ok(JsonConvert.SerializeObject(result)) : BadRequest(JsonConvert.SerializeObject(result));
            }
            catch (Exception ex)
            {
                return StatusCode(500, JsonConvert.SerializeObject(new { Success = false, Error = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>How long an answer of <see cref="GetBaseContractState"/> is given again without asking Base, from when its read finished.</summary>
        internal static int BaseContractStateKeepSeconds = 30;
        private static readonly object BaseContractStateLock = new();
        private static Task<(long DoneAt, ActionResult<string> Answer)>? _baseContractState;

        /// <summary>
        /// Returns the current Base contract state: validators, nonce, thresholds. Open to anyone, so one answer is read from
        /// Base and given to every request for <see cref="BaseContractStateKeepSeconds"/> seconds (requests meanwhile share
        /// the read): each anonymous request made five calls on the first provider, and enough of them used up its quota.
        /// </summary>
        [HttpGet]
        [Route("GetBaseContractState")]
        public async Task<ActionResult<string>> GetBaseContractState()
        {
            Task<(long DoneAt, ActionResult<string> Answer)> read;
            lock (BaseContractStateLock)
            {
                // A read still running is shared however long it takes; a finished one for its keep time from when it finished.
                var kept = _baseContractState;
                if (kept != null && (!kept.IsCompleted
                        || (kept.IsCompletedSuccessfully && kept.Result.Answer.Result is OkObjectResult
                            && Utilities.TimeUtil.GetTime() - kept.Result.DoneAt < BaseContractStateKeepSeconds)))
                    read = kept;
                else
                    _baseContractState = read = ReadStamped();
            }
            return (await read).Answer;

            static async Task<(long, ActionResult<string>)> ReadStamped()
            {
                var answer = await ReadBaseContractState();
                return (Utilities.TimeUtil.GetTime(), answer);
            }
        }

        internal static void ForgetBaseContractStateForTests() { lock (BaseContractStateLock) _baseContractState = null; }

        private static async Task<ActionResult<string>> ReadBaseContractState()
        {
            try
            {
                var rpcUrl = Bitcoin.Services.BaseBridgeService.BaseRpcUrl;
                var contractAddr = Bitcoin.Services.BaseBridgeService.ContractAddress;

                if (string.IsNullOrEmpty(rpcUrl) || string.IsNullOrEmpty(contractAddr))
                    return new OkObjectResult(JsonConvert.SerializeObject(new { Success = false, Message = "Base bridge not configured" }));

                var abi = @"[
                    {""inputs"":[],""name"":""getValidators"",""outputs"":[{""internalType"":""address[]"",""name"":"""",""type"":""address[]""}],""stateMutability"":""view"",""type"":""function""},
                    {""inputs"":[],""name"":""getAdminNonce"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
                    {""inputs"":[],""name"":""validatorCount"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
                    {""inputs"":[],""name"":""requiredMintSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""},
                    {""inputs"":[],""name"":""requiredRemoveSignatures"",""outputs"":[{""internalType"":""uint256"",""name"":"""",""type"":""uint256""}],""stateMutability"":""view"",""type"":""function""}
                ]";

                // Advisory: the contract's state as shown to the operator.
                var (validators, adminNonce, valCount, mintSigs, removeSigs) = await Bitcoin.Services.BaseRpc.AdvisoryPrimaryAsync(async web3 =>
                {
                    var contract = web3.Eth.GetContract(abi, contractAddr);
                    return (await contract.GetFunction("getValidators").CallAsync<List<string>>(),
                        await contract.GetFunction("getAdminNonce").CallAsync<System.Numerics.BigInteger>(),
                        await contract.GetFunction("validatorCount").CallAsync<System.Numerics.BigInteger>(),
                        await contract.GetFunction("requiredMintSignatures").CallAsync<System.Numerics.BigInteger>(),
                        await contract.GetFunction("requiredRemoveSignatures").CallAsync<System.Numerics.BigInteger>());
                });

                return new OkObjectResult(JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Validators = validators,
                    AdminNonce = adminNonce.ToString(),
                    ValidatorCount = valCount.ToString(),
                    RequiredMintSignatures = mintSigs.ToString(),
                    RequiredRemoveSignatures = removeSigs.ToString(),
                    Network = Bitcoin.Services.BaseBridgeService.BaseNetworkDisplayName
                }));
            }
            catch (Exception ex)
            {
                return new BadRequestObjectResult(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// Receives a BurnAlert from another caster.
        /// </summary>
        [HttpPost]
        [Route("BurnAlert")]
        public ActionResult<string> BurnAlert([FromBody] Bitcoin.Services.BurnExitConsensusService.BurnAlert alert)
        {
            try
            {
                if (alert == null || string.IsNullOrEmpty(alert.BaseBurnTxHash))
                    return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid alert" }));

                _ = Bitcoin.Services.BurnExitConsensusService.HandleBurnAlert(alert);
                return Ok(JsonConvert.SerializeObject(new { Success = true }));
            }
            catch (Exception ex)
            {
                return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>Why a burn exit round message is refused unchecked: too many from callers that are not casters for now.</summary>
        internal const string BurnExitBudgetRefusal = "Too many burn exit messages to check from this caller; send it again later.";

        /// <summary>
        /// Receives a BurnExitProposal from another caster.
        /// </summary>
        [HttpPost]
        [Route("BurnExitProposal")]
        public ActionResult<string> BurnExitProposal([FromBody] Bitcoin.Services.BurnExitConsensusService.BurnExitProposal proposal)
        {
            try
            {
                if (proposal == null || string.IsNullOrEmpty(proposal.BaseBurnTxHash))
                    return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid proposal" }));
                // Its signature is checked only within the caller's budget: anyone could send copies and junk naming a caster.
                if (!Bitcoin.Attestation.BtcReportSignatureBudget.TryTakeForBurnExit(HttpContext?.Connection.RemoteIpAddress))
                    return StatusCode(StatusCodes.Status429TooManyRequests, JsonConvert.SerializeObject(new { Success = false, Message = BurnExitBudgetRefusal }));

                Bitcoin.Services.BurnExitConsensusService.HandleBurnExitProposal(proposal);
                return Ok(JsonConvert.SerializeObject(new { Success = true }));
            }
            catch (Exception ex)
            {
                return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// Receives a BurnExitConfirmation from another caster.
        /// </summary>
        [HttpPost]
        [Route("BurnExitConfirmation")]
        public ActionResult<string> BurnExitConfirmation([FromBody] Bitcoin.Services.BurnExitConsensusService.BurnExitConfirmation confirmation)
        {
            try
            {
                if (confirmation == null || string.IsNullOrEmpty(confirmation.BaseBurnTxHash))
                    return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid confirmation" }));
                if (!Bitcoin.Attestation.BtcReportSignatureBudget.TryTakeForBurnExit(HttpContext?.Connection.RemoteIpAddress))
                    return StatusCode(StatusCodes.Status429TooManyRequests, JsonConvert.SerializeObject(new { Success = false, Message = BurnExitBudgetRefusal }));

                Bitcoin.Services.BurnExitConsensusService.HandleBurnExitConfirmation(confirmation);
                return Ok(JsonConvert.SerializeObject(new { Success = true }));
            }
            catch (Exception ex)
            {
                return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = ApiErrorText.Generic(ex) }));
            }
        }

        #endregion

        [HttpPost]
        [Route("Status")]
        public async Task<ActionResult<string>> Status([FromBody] NetworkValidator networkVal)
        {
            try
            {
                var remoteIpAddress = HttpContext.Connection.RemoteIpAddress;

                var peerIP = remoteIpAddress?.ToString()?.Replace("::ffff:", "") ?? "";

                if (networkVal == null)
                    return BadRequest("Could not deserialize network val request");

                if (!string.IsNullOrEmpty(peerIP) && Globals.BannedIPs.ContainsKey(peerIP))
                {
                    return Unauthorized();
                }

                var portCheck = await PortUtility.IsPortOpenAsync(peerIP.Replace("::ffff:", ""), Globals.ValAPIPort);
                if (!portCheck)
                {
                    return Unauthorized();
                }
                var ablList = Globals.ABL.ToList();

                if (ablList.Exists(x => x == networkVal.Address))
                {
                    BanService.BanPeer(peerIP, "Request malformed", "OnConnectedAsync");
                    return Unauthorized();
                }

                networkVal.IPAddress = peerIP.Replace("::ffff:", "");

                // VX-07: the validator's own advertisement — fresh, single-use, key bound to address.
                // The peer record is updated only AFTER validation (it used to persist the claimed
                // PublicKey before any check ran).
                if (await NetworkValidator.AddValidatorToPool(networkVal, advertisingPeerIP: null, directFromValidator: true))
                    _ = Peers.UpdatePeerAsVal(peerIP.Replace("::ffff:", ""), networkVal.Address, networkVal.PublicKey);
                else
                    return Unauthorized();
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Status failed: {ex.Message}", "ValidatorController.Status()");
                return BadRequest("Request failed");
            }

            return Ok();
        }

        [HttpPost]
        [Route("ReceiveWinningProof")]
        public async Task<ActionResult<string>> ReceiveWinningProof([FromBody] Proof proof)
        {
            try
            {
                var remoteIpAddress = HttpContext.Connection.RemoteIpAddress;

                // Convert it to a string if it's not null
                string? peerIP = remoteIpAddress?.ToString();

                if (peerIP != null)
                {
                    peerIP = peerIP.Replace("::ffff:", "");
                }

                if (proof == null)
                    return BadRequest("Could not deserialize network val request");

                if (peerIP != null && Globals.BannedIPs.ContainsKey(peerIP))
                {
                    return Unauthorized();
                }

                if (string.IsNullOrEmpty(peerIP))
                    return BadRequest("Could not determine caller IP");

                // VX-05: only casters push winner proofs to this route (BlockcasterNode.SendWinningProof).
                // CasterProofDict is keyed by sender IP and its entries are the casters' votes, so an
                // arbitrary host must not be able to add entries.
                if (!BanService.IsCasterIP(peerIP))
                    return Unauthorized();

                // VX-05: full ingress validation (binding, round, eligibility, registry IP).
                if (ProofUtility.ValidateIncomingProofForNextRound(proof, out _))
                {
                    if (!Globals.CasterProofDict.ContainsKey(peerIP))
                    {
                        while (!Globals.CasterProofDict.TryAdd(peerIP, proof))
                        {
                            await Task.Delay(75);
                        }
                    }
                }

                return Ok();
            }
            catch (Exception ex)
            {
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }


        [HttpGet]
        [Route("SendWinningProof/{blockHeight}")]
        public async Task<ActionResult<string>> SendWinningProof(long blockHeight)
        {
            try
            {
                var remoteIpAddress = HttpContext.Connection.RemoteIpAddress;

                string? peerIP = remoteIpAddress?.ToString();
                if (peerIP != null)
                    peerIP = peerIP.Replace("::ffff:", "");

                if (!string.IsNullOrEmpty(peerIP) && Globals.BannedIPs.ContainsKey(peerIP))
                {
                    // FIX 1 (caster-ban-cascade): If the banned IP is actually a caster, auto-unban it
                    // instead of rejecting. This recovers from pre-fix bans that are still in the dictionary.
                    if (BanService.IsCasterIP(peerIP))
                    {
                        BanService.UnbanPeer(peerIP);
                        CasterLogUtility.Log($"SendWinningProof AUTO-UNBANNED caster IP {peerIP} height={blockHeight}", "PROOFDIAG");
                        // Fall through to serve the proof normally
                    }
                    else
                    {
                        CasterLogUtility.Log($"SendWinningProof REJECTED — banned IP {peerIP} height={blockHeight}", "PROOFDIAG");
                        return Unauthorized();
                    }
                }

                // FIX 3: Stale height suppression — if the requested height is more than 10 blocks
                // behind our tip, return "0" immediately instead of spinning. This prevents stuck
                // casters from flooding peers with stale proof requests that can never succeed.
                var staleThreshold = 10;
                var myHeightForStale = Globals.LastBlock.Height;
                if (blockHeight < myHeightForStale - staleThreshold)
                {
                    CasterLogUtility.Log($"SendWinningProof → {peerIP} height={blockHeight} result=0 (stale: {myHeightForStale - blockHeight} blocks behind tip {myHeightForStale})", "PROOFDIAG");
                    return Ok("0");
                }

                // FIX C: If the requested height is close to our tip (within 2 blocks),
                // spin-wait up to 2 seconds for CasterRoundDict to populate instead of
                // returning "0" immediately. This handles the timing skew where a newly-joined
                // caster generates proofs before peers have entered the same round.
                const int PROOF_WAIT_MS = 2000;
                const int PROOF_WAIT_POLL_MS = 100;
                var myHeight = Globals.LastBlock.Height;
                var heightDelta = blockHeight - myHeight;

                if (heightDelta >= 0 && heightDelta <= 2)
                {
                    var waitSw = System.Diagnostics.Stopwatch.StartNew();
                    while (waitSw.ElapsedMilliseconds < PROOF_WAIT_MS)
                    {
                        if (Globals.CasterRoundDict.TryGetValue(blockHeight, out var waitRound)
                            && waitRound?.Proof != null)
                        {
                            CasterLogUtility.Log($"SendWinningProof → {peerIP} height={blockHeight} result=proof addr={waitRound.Proof.Address} VRF={waitRound.Proof.VRFNumber} (after {waitSw.ElapsedMilliseconds}ms wait)", "PROOFDIAG");
                            return Ok(JsonConvert.SerializeObject(waitRound.Proof));
                        }
                        await Task.Delay(PROOF_WAIT_POLL_MS);
                    }
                    CasterLogUtility.Log($"SendWinningProof → {peerIP} height={blockHeight} result=0 (wait expired after {PROOF_WAIT_MS}ms, myHeight={myHeight})", "PROOFDIAG");
                    return Ok("0");
                }

                if (Globals.CasterRoundDict.ContainsKey(blockHeight))
                {
                    var round = Globals.CasterRoundDict[blockHeight];
                    if (round == null)
                    {
                        CasterLogUtility.Log($"SendWinningProof → {peerIP} height={blockHeight} result=0 (round null)", "PROOFDIAG");
                        return Ok("0");
                    }
                    if (round.Proof == null)
                    {
                        CasterLogUtility.Log($"SendWinningProof → {peerIP} height={blockHeight} result=0 (proof null, validator={round.Validator ?? "?"})", "PROOFDIAG");
                        return Ok("0");
                    }

                    CasterLogUtility.Log($"SendWinningProof → {peerIP} height={blockHeight} result=proof addr={round.Proof.Address} VRF={round.Proof.VRFNumber}", "PROOFDIAG");
                    return Ok(JsonConvert.SerializeObject(round.Proof));
                }

                CasterLogUtility.Log($"SendWinningProof → {peerIP} height={blockHeight} result=0 (no CasterRoundDict entry, myHeight={myHeight}, delta={heightDelta})", "PROOFDIAG");
                return Ok("0");
            }
            catch (Exception ex)
            {
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }

        [HttpGet]
        [Route("GetCasterVote")]
        public async Task<ActionResult<string>> GetCasterVote()
        {
            try
            {
                if (BlockcasterNode._currentRound == null)
                    return BadRequest();

                if (BlockcasterNode._currentRound.IsFinalized)
                    return BadRequest();

                if (BlockcasterNode._currentRound.MyChosenCaster == null)
                    return BadRequest();

                return Ok(JsonConvert.SerializeObject(BlockcasterNode._currentRound.MyChosenCaster));
            }
            catch { return BadRequest(); }
        }

        [HttpGet]
        [Route("GetBlock/{blockHeight}")]
        [BlockReply]
        public ActionResult<string?> GetBlock(long blockHeight)
        {
            // A committed height serves the committed block only. The round draft used to come first, so a caster whose
            // draft was another producer's block (mainnet fork at 7,414,815) served that block while GetBlockHash
            // reported its committed hash — and a forked peer's resolution, fetching from it, never got the right block.
            if (blockHeight > (Globals.LastBlock?.Height ?? -1) && Globals.CasterRoundDict.ContainsKey(blockHeight))
            {
                var round = Globals.CasterRoundDict[blockHeight];
                if(round == null)
                    return Ok("0");
                if(round.Block == null)
                    return Ok("0");

                // Do not publish attestations from this unauthenticated GET (DoS amplifier). Use authenticated RequestBlock / post-accept paths.
                return Ok(JsonConvert.SerializeObject(round.Block));
            }

            // Wave 5 served COMMITTED blocks windowed to tip−100. STALL-RESOLVE lifts the window:
            // that window was the direct cause of stranded validators never self-healing — once
            // the majority moved more than 100 blocks past the divergence, the fork-choice detector
            // and the reorg both fetched "0" here and silently gave up. Single committed blocks are
            // small, and the main API already serves any height unauthenticated (GetBlockByHeight),
            // so there is no new exposure. Bulk history still goes through GetAllBlocks.
            var tip = Globals.LastBlock?.Height ?? -1;
            if (blockHeight >= 0 && blockHeight <= tip)
            {
                if (P2P.BlockReplies.ForHttp(blockHeight) is { } committed) return Ok(committed);
            }

            return Ok("0");
        }

        /// <summary>
        /// Receives a catch-up block pushed by an existing caster after promotion.
        /// Only accepts blocks that are ahead of our current chain tip and validates
        /// basic block structure before appending. This prevents newly promoted casters
        /// from lagging behind and failing proof generation on their first rounds.
        /// </summary>
        [HttpPost]
        [Route("ReceiveCatchUpBlock")]
        public async Task<ActionResult<string>> ReceiveCatchUpBlock([FromBody] Block? block)
        {
            try
            {
                var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString()?.Replace("::ffff:", "") ?? "unknown";

                if (block == null || block.Height <= 0 || string.IsNullOrEmpty(block.Hash))
                    return BadRequest("Invalid block");

                // Only accept from known casters
                var isCaster = Globals.BlockCasters.Any(c =>
                    !string.IsNullOrEmpty(c.PeerIP) &&
                    c.PeerIP.Replace("::ffff:", "") == remoteIp);
                if (!isCaster)
                {
                    CasterLogUtility.Log(
                        $"ReceiveCatchUpBlock REJECT: block {block.Height} from non-caster {remoteIp}",
                        "CATCHUP");
                    return Unauthorized();
                }

                var lastBlock = Globals.LastBlock;
                if (lastBlock == null)
                    return BadRequest("No local chain");

                // Only accept blocks we don't have yet (ahead of our tip)
                if (block.Height <= lastBlock.Height)
                {
                    CasterLogUtility.Log(
                        $"ReceiveCatchUpBlock SKIP: block {block.Height} ≤ our tip {lastBlock.Height} from {remoteIp}",
                        "CATCHUP");
                    return Ok("already have");
                }

                // Only accept the very next block (no gaps)
                if (block.Height != lastBlock.Height + 1)
                {
                    CasterLogUtility.Log(
                        $"ReceiveCatchUpBlock SKIP: block {block.Height} != expected {lastBlock.Height + 1} from {remoteIp}",
                        "CATCHUP");
                    return Ok("gap");
                }

                // Validate prev hash chain continuity
                if (block.PrevHash != lastBlock.Hash)
                {
                    CasterLogUtility.Log(
                        $"ReceiveCatchUpBlock REJECT: block {block.Height} prevHash mismatch from {remoteIp}",
                        "CATCHUP");
                    return BadRequest("prevHash mismatch");
                }

                // Accept and commit the block
                var result = await BlockValidatorService.ValidateBlock(block, ignoreAdjSignatures: false, blockDownloads: true);
                if (result)
                {
                    CasterLogUtility.Log(
                        $"ReceiveCatchUpBlock ACCEPTED: block {block.Height} from {remoteIp}",
                        "CATCHUP");
                    return Ok("accepted");
                }
                else
                {
                    CasterLogUtility.Log(
                        $"ReceiveCatchUpBlock REJECT: block {block.Height} validation failed from {remoteIp}",
                        "CATCHUP");
                    return BadRequest("validation failed");
                }
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log(
                    $"ReceiveCatchUpBlock ERROR: {ex.Message}",
                    "CATCHUP");
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }

        static bool IsCasterParticipantAddress(string? address)
        {
            if (string.IsNullOrEmpty(address))
                return false;
            if (Globals.BlockCasters.Any(x => x.ValidatorAddress == address))
                return true;
            lock (Globals.KnownCastersLock)
                return Globals.KnownCasters.Any(x => x.Address == address);
        }

        [HttpPost]
        [Route("SubmitAttestation")]
        public ActionResult<string> SubmitAttestation([FromBody] SubmitAttestationRequest? body)
        {
            try
            {
                var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString().Replace("::ffff:", "");
                if (remoteIp != null && Globals.BannedIPs.ContainsKey(remoteIp))
                    return Unauthorized();

                if (body == null
                    || string.IsNullOrWhiteSpace(body.BlockHash)
                    || string.IsNullOrWhiteSpace(body.WinnerAddress)
                    || string.IsNullOrWhiteSpace(body.PrevHash)
                    || string.IsNullOrWhiteSpace(body.CasterAddress)
                    || string.IsNullOrWhiteSpace(body.Signature))
                    return BadRequest("invalid body");

                if (!IsCasterParticipantAddress(body.CasterAddress))
                    return Unauthorized();

                // Before its text and its signature are read: the store takes none for a height far ahead.
                if (ConsensusAttestationStore.TooFarAhead(body.BlockHeight))
                    return Conflict(ConsensusAttestationStore.HeightTooFarAhead);

                // From the V2 height the body carries the exact text signed. It must name this chain and the block the body
                // names, and the signature must be over it; it is kept as it came. What only the block tells (its time and
                // committee) is read by the collector that counts it (ConsensusCertificateVerifier.CountV2).
                string? text = null;
                if (ConsensusMessageFormatter.NamesTheChainAt(body.BlockHeight))
                {
                    if (!AttestationV2.TryParse(body.Text, out var named) || named!.Chain != ConsensusMessageFormatter.ChainIdAt(body.BlockHeight)
                        || named.Height != body.BlockHeight || named.Block != ConsensusMessageFormatter.NormalizeHash(body.BlockHash)
                        || named.Winner != body.WinnerAddress || named.Prev != ConsensusMessageFormatter.NormalizeHash(body.PrevHash))
                        return BadRequest("the text is not an attestation of this block");
                    text = body.Text;
                }

                var msg = text ?? ConsensusMessageFormatter.FormatAttestation(body.BlockHeight, body.BlockHash, body.WinnerAddress, body.PrevHash);
                if (!SignatureService.VerifySignature(body.CasterAddress, msg, body.Signature))
                    return Unauthorized();

                var att = new CasterAttestation
                {
                    CasterAddress = body.CasterAddress,
                    Signature = body.Signature,
                    Timestamp = TimeUtil.GetTime(),
                    Text = text,
                    Proof = text == null ? null : body.Proof
                };
                // Witnesses are kept only beside a text naming blocks given up at the height, and only as many as may be read.
                ConsensusCertificateVerifier.KeepReadFields(att, body.BlockHeight);

                // Where the block is in hand (the one this caster signed there, or one staged), a copy whose release proof passes
                // replaces one kept first whose proof does not. The block is looked for only when two copies meet.
                var proofCounts = new Lazy<Func<CasterAttestation, bool>?>(() => ConsensusCertificateVerifier.ProofCountsFor(
                    AttestationGuard.SignedBlockAt(body.BlockHeight) is { } signedHere && string.Equals(signedHere.Hash, body.BlockHash, StringComparison.OrdinalIgnoreCase) ? signedHere
                    : BlockDownloadService.BlockDict.TryGetValue(body.BlockHeight, out var staged)
                        ? staged.ToList().Select(x => x.block).FirstOrDefault(b => string.Equals(b?.Hash, body.BlockHash, StringComparison.OrdinalIgnoreCase)) : null));
                if (!ConsensusAttestationStore.TryAdd(body.BlockHeight, body.CasterAddress, body.BlockHash, att, out var err,
                        text == null ? null : a => proofCounts.Value?.Invoke(a) ?? false))
                    return Conflict(err);

                return Ok();
            }
            catch (Exception ex)
            {
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }

        [HttpGet]
        [Route("GetAttestations/{blockHeight}")]
        public ActionResult<string> GetAttestations(long blockHeight, [FromQuery] string? hash = null)
        {
            var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString().Replace("::ffff:", "");
            if (remoteIp != null && Globals.BannedIPs.ContainsKey(remoteIp))
                return Unauthorized();
            // With the block's hash, only the attestations over it: a caster that gave up a block at the height has a later one.
            var list = ConsensusAttestationStore.GetForHeight(blockHeight, hash);
            return Ok(JsonConvert.SerializeObject(list));
        }

        /// <summary>
        /// What this caster signed at a height not yet committed here: the hash, and the block when it kept it. Casters ask
        /// each other this after a restart, to finish a block some of them signed before they stopped or to give up a claim
        /// that can never gather a certificate (HeldClaimResolver). A committed height answers with nothing.
        /// </summary>
        [HttpGet]
        [Route("GetSignedBlock/{blockHeight}")]
        public ActionResult<string> GetSignedBlock(long blockHeight)
        {
            var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString().Replace("::ffff:", "");
            if (remoteIp != null && Globals.BannedIPs.ContainsKey(remoteIp))
                return Unauthorized();
            if (blockHeight > Globals.LastBlock.Height) return new SharedText(HeldClaimResolver.OwnText(blockHeight));
            return Ok(JsonConvert.SerializeObject(new HeldClaimResolver.Answer { Height = blockHeight }));
        }

        [HttpPost]
        [Route("RequestBlock")]
        public async Task<ActionResult<string>> RequestBlock([FromBody] RequestBlockRequest? req)
        {
            try
            {
                var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString().Replace("::ffff:", "");
                if (remoteIp != null && Globals.BannedIPs.ContainsKey(remoteIp))
                    return Unauthorized();

                if (req == null || string.IsNullOrWhiteSpace(req.CasterAddress) || string.IsNullOrWhiteSpace(req.WinnerAddress) || string.IsNullOrWhiteSpace(req.Signature))
                    return BadRequest();

                // VX-23: membership first, then an overflow-free freshness check. Math.Abs(now - req.Timestamp) threw
                // OverflowException for Timestamp = long.MinValue before any authentication ran, and the catch returned
                // the stack trace to the anonymous caller.
                if (!IsCasterParticipantAddress(req.CasterAddress))
                    return Unauthorized();

                var now = TimeUtil.GetTime();
                if (!ConsensusRequestAuth.IsFresh(req.Timestamp, now))
                    return Unauthorized("timestamp");

                var msg = ConsensusMessageFormatter.FormatRequestBlockV1(req.BlockHeight, req.CasterAddress, req.WinnerAddress, req.Timestamp);
                if (!SignatureService.VerifySignature(req.CasterAddress, msg, req.Signature))
                    return Unauthorized();

                if (RequestBlockCache.TryGet(req.BlockHeight, req.WinnerAddress, out var cached) && cached != null)
                    return Ok(JsonConvert.SerializeObject(cached));

                if (req.BlockHeight != Globals.LastBlock.Height + 1)
                    return BadRequest("height");

                if (Globals.CasterRoundDict.TryGetValue(req.BlockHeight, out var cr))
                {
                    if (!string.IsNullOrEmpty(cr.Validator) && cr.Validator != req.WinnerAddress)
                        return BadRequest("winner mismatch");
                    if (cr.Block != null && cr.Block.Validator == req.WinnerAddress)
                    {
                        RequestBlockCache.Add(req.BlockHeight, req.WinnerAddress, cr.Block);
                        return Ok(JsonConvert.SerializeObject(cr.Block));
                    }
                }

                // FIX (CRITICAL): Do NOT craft a new block here.
                // The winning caster's consensus loop (iAmWinner path) is solely responsible for crafting
                // the block and storing it in CasterRoundDict. If RequestBlock independently crafts a block,
                // it races with the consensus loop and produces a DIFFERENT block (different timestamp/txs = 
                // different hash), causing non-winners to end up with a different block than the winner ? FORK.
                // Return "0" (not found) so the requesting caster retries until the consensus loop stores the block.
                return Ok("0");
            }
            catch (Exception ex)
            {
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }

        [HttpGet]
        [Route("GetCasterList")]
        public ActionResult<string> GetCasterList()
        {
            try
            {
                var acc = AccountData.GetLocalValidator();
                if (acc == null || acc.GetPrivKey == null)
                    return BadRequest();

                var list = Globals.BlockCasters
                    .Where(x => !string.IsNullOrEmpty(x.ValidatorAddress))
                    .Select(x => new CasterInfo
                    {
                        Address = x.ValidatorAddress!,
                        PeerIP = (x.PeerIP ?? "").Replace("::ffff:", ""),
                        PublicKey = x.ValidatorPublicKey ?? ""
                    })
                    .OrderBy(x => x.Address, StringComparer.Ordinal)
                    .ToList();

                var h = (int)Math.Min(int.MaxValue, Math.Max(0, Globals.LastBlock.Height));
                var canonical = ConsensusMessageFormatter.FormatSignedCasterListV1(h, list.Select(c => (c.Address, c.PeerIP, c.PublicKey)));
                var sig = SignatureService.CreateSignature(canonical, acc.GetPrivKey, acc.PublicKey);
                if (sig == "ERROR")
                    return BadRequest("sign failed");

                var resp = new SignedCasterListResponse
                {
                    AsOfBlockHeight = h,
                    Casters = list,
                    SignerAddress = acc.Address,
                    Signature = sig
                };
                return Ok(JsonConvert.SerializeObject(resp));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }

        [HttpPost]
        [Route("CasterInvitation")]
        public ActionResult<string> CasterInvitation([FromBody] CasterRotationBroadcast? _)
        {
            return Accepted("CasterInvitation reserved for signed rotation flow (plan §7.4).");
        }

        /// <summary>
        /// Returns this node's current block height as a plain number.
        /// Used by SyncHeightWithPeersAsync to check if peers are ahead.
        /// </summary>
        [HttpGet]
        [Route("GetBlockHeight")]
        public ActionResult<string> GetBlockHeight()
        {
            return Ok(Globals.LastBlock.Height.ToString());
        }

        /// <summary>
        /// Caster readiness check — returns this caster's current height and ready status.
        /// Used by the startup readiness barrier so all casters sync before beginning consensus.
        /// </summary>
        [HttpGet]
        [Route("CasterReadyCheck/{height}")]
        public ActionResult<string> CasterReadyCheck(long height)
        {
            try
            {
                var myHeight = Globals.LastBlock.Height;
                var ready = Globals.IsBlockCaster && !string.IsNullOrEmpty(Globals.ValidatorAddress) && Globals.ProofVerifierReady;
                // Wave 3: RecordSeq lets round peers detect a stale membership view and trigger catch-up.
                var recordSeq = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1;
                var result = new { Height = myHeight, Ready = ready, Address = Globals.ValidatorAddress ?? "", RecordSeq = recordSeq };
                return Ok(JsonConvert.SerializeObject(result));
            }
            catch { return BadRequest(); }
        }

        /// <summary>
        /// CASTER-CONSENSUS-FIX: Winner vote exchange endpoint for mandatory agreement phase.
        /// Receives a peer caster's winner vote, stores it in CasterWinnerVoteDict,
        /// and returns all known votes for that height so peers can converge.
        /// </summary>
        [HttpPost]
        [Route("ExchangeWinnerVote")]
        public ActionResult<string> ExchangeWinnerVote([FromBody] WinnerVoteRequest? req)
        {
            try
            {
                if (req == null || req.BlockHeight <= 0 || string.IsNullOrEmpty(req.VoterAddress) || string.IsNullOrEmpty(req.WinnerAddress))
                    return BadRequest("0");

                var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString().Replace("::ffff:", "");
                if (remoteIp != null && Globals.BannedIPs.ContainsKey(remoteIp))
                    return Unauthorized();

                // VX-08: only the round in progress (was: any height, so future rounds could be pre-seeded).
                if (!ConsensusRequestAuth.IsHeightInWindow(req.BlockHeight, Globals.LastBlock.Height))
                    return BadRequest("0");

                // VX-08: the vote must be signed by its voter, who must be a caster. It is stored through
                // WinnerVoteStore — a caster's vote can only be replaced by a newer vote signed by that caster
                // (it used to be overwritten by indexer from any request naming a public caster address).
                if (WinnerVoteStore.TryRecord(req.ToSignedVote(), IsCasterParticipantAddress) == WinnerVoteRecordResult.Invalid)
                    return BadRequest("0");

                // Also ensure our own vote is present (if we have one from CasterRoundDict) — signed.
                if (!string.IsNullOrEmpty(Globals.ValidatorAddress) &&
                    !WinnerVoteStore.GetSigned(req.BlockHeight).Any(v => v.VoterAddress == Globals.ValidatorAddress))
                {
                    if (Globals.CasterRoundDict.TryGetValue(req.BlockHeight, out var round) && round?.Proof != null)
                        WinnerVoteStore.TryRecord(WinnerVoteStore.CreateOwn(req.BlockHeight, round.Proof.Address), IsCasterParticipantAddress);
                }

                // Return every vote held for this height WITH its signature, so the caller can verify
                // each one (including votes this node relays from other casters).
                var result = new { BlockHeight = req.BlockHeight, SignedVotes = WinnerVoteStore.GetSigned(req.BlockHeight) };
                return Ok(JsonConvert.SerializeObject(result));
            }
            catch { return BadRequest("0"); }
        }

        /// <summary>
        /// CONSENSUS-V2 (Fix #4): Exchange full validator list entries between casters.
        /// VX-15: the request must be signed by a committee caster (fresh, single-use); each entry must carry a key
        /// that derives its address and hold the validator balance; entries stay pending until distinct committee
        /// casters corroborate them and a liveness check passes (<see cref="ValidatorListExchange"/>). We echo back
        /// our own trusted entries, signed, so the caller can fill its gaps in a single round-trip.
        /// </summary>
        [HttpPost]
        [Route("ExchangeValidatorList")]
        public async Task<ActionResult<string>> ExchangeValidatorList([FromBody] ValidatorListExchangeRequest? req)
        {
            try
            {
                if (req == null || req.BlockHeight <= 0 || string.IsNullOrEmpty(req.CasterAddress))
                    return BadRequest("0");

                // VX-15: committee membership alone was the gate (a public address string). The list must now be
                // signed by that caster, fresh, and used once.
                if (!ValidatorListExchange.VerifyMessage(req.CasterAddress, req.Timestamp, req.Signature, req.Validators, consumeSignature: true, out var whyRejected))
                {
                    CasterLogUtility.Log($"VALLIST-SYNC: ExchangeValidatorList from {req.CasterAddress} rejected: {whyRejected}", "CONSENSUS");
                    return BadRequest("0");
                }

                int merged = 0;
                int pending = 0;
                int rejected = 0;
                if (req.Validators != null)
                {
                    var budget = new ValidatorListExchange.Budget(ValidatorListExchange.PromotionBudgetPerMessage);
                    foreach (var entry in req.Validators)
                    {
                        // VX-15: entry rules + corroboration; never trusted straight from the wire, first-seen is local.
                        var r = await ValidatorListExchange.OfferAsync(entry, req.CasterAddress, budget.TryTake);
                        if (r == ValidatorListExchange.OfferResult.Promoted) merged++;
                        else if (r == ValidatorListExchange.OfferResult.Pending || r == ValidatorListExchange.OfferResult.Deferred) pending++;
                        else if (r == ValidatorListExchange.OfferResult.Rejected || r == ValidatorListExchange.OfferResult.Unreachable) rejected++;
                    }
                }

                if (merged > 0 || pending > 0 || rejected > 0)
                    CasterLogUtility.Log(
                        $"VALLIST-SYNC: ExchangeValidatorList from {req.CasterAddress} h={req.BlockHeight} merged={merged} pending={pending} rejected={rejected} (peer reported {req.Validators?.Count ?? 0})",
                        "CONSENSUS");

                // Build response from our own trusted entries.
                var myEntries = Globals.NetworkValidators.Values
                    .Where(v => v != null
                                && v.IsFullyTrusted
                                && !string.IsNullOrEmpty(v.Address)
                                && !string.IsNullOrEmpty(v.IPAddress))
                    .Select(v => new ValidatorListEntry
                    {
                        Address = v.Address,
                        IPAddress = v.IPAddress,
                        PublicKey = v.PublicKey ?? "",
                        FirstSeenAtHeight = v.FirstSeenAtHeight,
                        LastSeen = v.LastSeen,
                    })
                    .ToList();

                var response = new ValidatorListExchangeResponse
                {
                    BlockHeight = req.BlockHeight,
                    CasterAddress = Globals.ValidatorAddress ?? "",
                    Validators = myEntries
                };
                // VX-15: the response is signed too; the caller merges only a list signed by the caster it asked.
                try
                {
                    var (ts, sig) = ValidatorListExchange.SignOwn(myEntries);
                    response.Timestamp = ts;
                    response.Signature = sig;
                }
                catch { /* unsigned response: the caller will ignore it */ }
                return Ok(JsonConvert.SerializeObject(response));
            }
            catch { return BadRequest("0"); }
        }

        /// <summary>
        /// CONSENSUS-V2 (Fix #5): Receives a peer caster's <see cref="ProofSetCommitment"/>
        /// for a given block height, stores it in <see cref="Globals.CasterProofSetCommitDict"/>
        /// through <see cref="ProofSetCommitmentStore"/> (VX-16: signed by its caster, caster accepted,
        /// height in the current window, hash re-verified), and returns the full set of signed commitments
        /// this node currently holds for that height. Pure exchange — no consensus decisions are made
        /// here; the caller's <c>ReachProofSetAgreementAsync</c> tallies cross-peer responses.
        /// </summary>
        [HttpPost]
        [Route("ExchangeProofSet")]
        public ActionResult<string> ExchangeProofSet([FromBody] ProofSetCommitment? req)
        {
            try
            {
                if (req == null
                    || req.BlockHeight <= 0
                    || string.IsNullOrEmpty(req.CasterAddress)
                    || string.IsNullOrEmpty(req.CommitmentHash))
                    return BadRequest("0");

                var remoteIp = HttpContext?.Connection?.RemoteIpAddress?.ToString().Replace("::ffff:", "");
                if (remoteIp != null && Globals.BannedIPs.ContainsKey(remoteIp))
                    return Unauthorized();

                // VX-16: only the round in progress (was: any height — the audit stored 205 identities at h=42, tip 0).
                if (!ConsensusRequestAuth.IsHeightInWindow(req.BlockHeight, Globals.LastBlock.Height))
                    return BadRequest("0");

                // VX-16: signed by its caster, caster accepted, hash matches the list; a caster's commitment is replaced
                // only by a newer one it signed (was: stored for any caller-supplied address, overwritten by indexer).
                if (ProofSetCommitmentStore.TryRecord(req, IsCasterParticipantAddress) == ProofSetRecordResult.Invalid)
                {
                    CasterLogUtility.Log($"[CONSENSUS-V2] ExchangeProofSet REJECT from {req.CasterAddress} h={req.BlockHeight}: unsigned, not a caster, or hash mismatch", "CONSENSUS");
                    return BadRequest("0");
                }

                ProofSetCommitmentStore.PruneBelow(Globals.LastBlock.Height - 10);

                // Snapshot for the response (signed commitments, so the caller can verify relayed ones).
                var snapshot = ProofSetCommitmentStore.Snapshot(req.BlockHeight);

                var resp = new ProofSetExchangeResponse
                {
                    BlockHeight = req.BlockHeight,
                    Commitments = snapshot,
                };
                return Ok(JsonConvert.SerializeObject(resp));
            }
            catch
            {
                return BadRequest("0");
            }
        }


        /// <summary>Receives a signed promotion to join the caster pool (dynamic discovery).
        /// Returns "accepted" if the node accepts, or a rejection reason string.
        /// The promoter waits for this response before adding the node to its caster list.</summary>
        [HttpPost]
        [Route("PromoteToCaster")]
        public async Task<ActionResult<string>> PromoteToCaster([FromBody] CasterPromotionRequest? req)
        {
            var remoteIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "?";
            try
            {
                if (req == null || string.IsNullOrEmpty(req.PromotedAddress))
                {
                    CasterLogUtility.Log(
                        $"HTTP /PromoteToCaster from {remoteIp}: REJECT invalid request (null or missing PromotedAddress)",
                        "CasterFlow");
                    return BadRequest("rejected: invalid request");
                }

                CasterLogUtility.Log(
                    $"HTTP /PromoteToCaster from {remoteIp} | promoter={req.PromoterAddress} promoted={req.PromotedAddress} " +
                    $"height={req.BlockHeight} casterListCount={(req.CasterList?.Count ?? 0)} self={Globals.ValidatorAddress}",
                    "CasterFlow");
                ConsoleWriterService.OutputValCaster(
                    $"[CasterFlow] HTTP /PromoteToCaster inbound from {remoteIp} (promoter={req.PromoterAddress})");

                if (req.PromotedAddress != Globals.ValidatorAddress)
                {
                    CasterLogUtility.Log(
                        $"HTTP /PromoteToCaster from {remoteIp}: REJECT — PromotedAddress='{req.PromotedAddress}' does not match self='{Globals.ValidatorAddress}'",
                        "CasterFlow");
                    return BadRequest("rejected: not for us");
                }
                var result = await CasterDiscoveryService.HandlePromotion(req);
                CasterLogUtility.Log(
                    $"HTTP /PromoteToCaster from {remoteIp}: returning '{result}' | IsBlockCaster(now)={Globals.IsBlockCaster} BlockCasters.Count(now)={Globals.BlockCasters.Count}",
                    "CasterFlow");
                return Ok(result);
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log(
                    $"HTTP /PromoteToCaster from {remoteIp}: EXCEPTION {ex.GetType().Name}: {ex.Message}",
                    "CasterFlow");
                return BadRequest($"rejected: {ApiErrorText.Generic(ex)}");
            }
        }


        /// <summary>Graceful caster departure notice (signed by departing caster).</summary>
        [HttpPost]
        [Route("AnnounceCasterDeparture")]
        public async Task<ActionResult<string>> AnnounceCasterDeparture([FromBody] CasterDepartureNotice? notice)
        {
            try
            {
                if (notice == null || string.IsNullOrEmpty(notice.DepartingAddress))
                    return BadRequest("invalid");
                if (!Globals.BlockCasters.Any(c => c.ValidatorAddress == notice.DepartingAddress))
                    return BadRequest("not a known caster");
                await CasterDiscoveryService.HandleDeparture(notice);
                return Ok();
            }
            catch (Exception ex)
            {
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }

        /// <summary>
        /// CONSENSUS-V2 (Fix #3): Inbound signed promotion announcement from a peer caster.
        /// We re-run port + version gates locally and (if they pass) merge the new caster atomically.
        /// </summary>
        [HttpPost]
        [Route("AnnounceCasterPromotion")]
        public async Task<ActionResult<string>> AnnounceCasterPromotion([FromBody] CasterPromotionAnnouncement? announce)
        {
            var remoteIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "?";
            try
            {
                if (announce == null || string.IsNullOrEmpty(announce.PromotedAddress))
                {
                    CasterLogUtility.Log(
                        $"HTTP /AnnounceCasterPromotion from {remoteIp}: REJECT invalid request",
                        "CasterFlow");
                    return BadRequest("rejected: invalid request");
                }

                CasterLogUtility.Log(
                    $"HTTP /AnnounceCasterPromotion from {remoteIp} | promoter={announce.PromoterAddress} promoted={announce.PromotedAddress} h={announce.BlockHeight}",
                    "CasterFlow");

                var result = await CasterDiscoveryService.HandlePromotionAnnouncement(announce);
                return Ok(result);
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log(
                    $"HTTP /AnnounceCasterPromotion from {remoteIp}: EXCEPTION {ex.GetType().Name}: {ex.Message}",
                    "CasterFlow");
                return BadRequest($"rejected: {ApiErrorText.Generic(ex)}");
            }
        }

        /// <summary>Caster demotion notice (signed by a peer caster that detected the issue).</summary>
        [HttpPost]
        [Route("AnnounceCasterDemotion")]
        public async Task<ActionResult<string>> AnnounceCasterDemotion([FromBody] CasterDemotionNotice? notice)
        {
            try
            {
                if (notice == null || string.IsNullOrEmpty(notice.DemotedAddress))
                    return BadRequest("invalid");
                await CasterDiscoveryService.HandleDemotion(notice);
                return Ok();
            }
            catch (Exception ex)
            {
                return BadRequest(ApiErrorText.Generic(ex));
            }
        }

        /// <summary>Diagnostics: top caster candidates by balance.</summary>
        [HttpGet]
        [Route("GetCasterCandidates")]
        public ActionResult<string> GetCasterCandidates()
        {
            try
            {
                var currentCasterAddresses = Globals.BlockCasters.ToList()
                    .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                    .Select(c => c.ValidatorAddress!)
                    .ToHashSet();

                var candidates = Globals.NetworkValidators.Values
                    .Where(v => !string.IsNullOrEmpty(v.Address)
                             && !currentCasterAddresses.Contains(v.Address)
                             && v.IsFullyTrusted)
                    .Select(v => new
                    {
                        Address = v.Address,
                        IP = v.IPAddress,
                        Balance = AccountStateTrei.GetAccountBalance(v.Address),
                        LastSeen = v.LastSeen,
                        FailCount = v.CheckFailCount
                    })
                    .OrderByDescending(x => x.Balance)
                    .Take(10)
                    .ToList();

                return Ok(JsonConvert.SerializeObject(new
                {
                    CurrentCasters = Globals.BlockCasters.Count,
                    MaxCasters = CasterDiscoveryService.MaxCasters,
                    MinBalance = CasterDiscoveryService.MinCasterBalance,
                    SlotsAvailable = Math.Max(0, CasterDiscoveryService.MaxCasters - Globals.BlockCasters.Count),
                    Candidates = candidates
                }));
            }
            catch { return Ok("0"); }
        }

        /// <summary>
        /// Returns the block hash this caster has for the given height.
        /// Used in the block-hash agreement phase to ensure all casters commit the same block.
        /// </summary>
        [HttpGet]
        [Route("GetBlockHash/{blockHeight}")]
        public ActionResult<string> GetBlockHash(long blockHeight)
        {
            try
            {
                // FIX: Return the COMMITTED block hash from the actual blockchain,
                // not stale CasterRoundDict data. CasterRoundDict may hold an outdated
                // block version from before hash-agreement or validation replaced it,
                // causing phantom mismatches and infinite HASHSYNC loops.
                
                // 1. If this is the current committed block, return Globals.LastBlock directly
                // SPLIT-GUARD: `Committed` tells validators' commit gate whether this hash is our
                // committed chain (cases 1-2) or only a round draft (case 3). Additive field.
                if (blockHeight == Globals.LastBlock.Height && !string.IsNullOrEmpty(Globals.LastBlock.Hash))
                {
                    var result = new { Hash = Globals.LastBlock.Hash, Validator = Globals.LastBlock.Validator, Height = blockHeight, Committed = true };
                    return Ok(JsonConvert.SerializeObject(result));
                }

                // 2. If this is a past block, look it up from the actual blockchain database
                if (blockHeight < Globals.LastBlock.Height)
                {
                    // The two fields alone: anyone may ask, and peers ask for past heights often.
                    var block = BlockchainData.GetBlocks().Query().Where(x => x.Height == blockHeight).Select(x => new { x.Hash, x.Validator }).Limit(1).ToList().FirstOrDefault();
                    if (block != null && !string.IsNullOrEmpty(block.Hash))
                    {
                        var result = new { Hash = block.Hash, Validator = block.Validator, Height = blockHeight, Committed = true };
                        return Ok(JsonConvert.SerializeObject(result));
                    }
                }

                // 3. Only for FUTURE blocks (being crafted), use CasterRoundDict
                if (blockHeight > Globals.LastBlock.Height &&
                    Globals.CasterRoundDict.TryGetValue(blockHeight, out var round) && round?.Block != null)
                {
                    var result = new { Hash = round.Block.Hash, Validator = round.Block.Validator, Height = blockHeight, Committed = false };
                    return Ok(JsonConvert.SerializeObject(result));
                }
                
                return Ok("0");
            }
            catch { return Ok("0"); }
        }

        [HttpGet]
        [Route("GetApproval/{blockHeight}")]
        [BlockReply]
        public ActionResult<string?> GetApproval(long blockHeight)
        {
            if (Globals.CasterRoundDict.ContainsKey(blockHeight))
            {
                var casterRound = Globals.CasterRoundDict[blockHeight];

                if(string.IsNullOrEmpty(casterRound.Validator))
                    return Ok("1");

                return Ok(JsonConvert.SerializeObject(casterRound));
            }

            return Ok("0");
        }

        [HttpGet]
        [Route("SendApproval/{blockHeight}/{validatorAddress}")]
        public ActionResult<string?> SendApproval(long blockHeight, string validatorAddress)
        {
            var remoteIpAddress = HttpContext.Connection.RemoteIpAddress;
            // Convert it to a string if it's not null
            string? peerIP = remoteIpAddress?.ToString();

            if(peerIP != null)
            {
                peerIP = peerIP.Replace("::ffff:", "");
            }

            if (blockHeight >= Globals.LastBlock.Height)
            {
                _ = BlockcasterNode.GetApproval(peerIP, blockHeight, validatorAddress);
            }

            return Ok("0");
        }

        [HttpGet]
        [Route("HeartBeat/{address}")]
        public ActionResult<string> HeartBeat(string address)
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress))
                return BadRequest();

            if (!Globals.NetworkValidators.ContainsKey(address))
            {
                return Accepted();
            }

            return Ok();
        }

        [HttpGet]
        [Route("HeartBeat")]
        public ActionResult<string> HeartBeat()
        {
            return Ok();
        }

        /// <summary>
        /// Returns this node's wallet/CLI version string.
        /// Used by casters during VerifyWinnerAvailability to reject validators
        /// running outdated versions that can't participate in consensus properly.
        /// Old nodes won't have this endpoint ? 404 ? rejected as winner.
        /// </summary>
        [HttpGet]
        [Route("GetWalletVersion")]
        public ActionResult<string> GetWalletVersion()
        {
            return Ok(Globals.CLIVersion);
        }

        /// <summary>
        /// A2: returns this node's consensus-compatibility version. Used by the caster
        /// version audit — a mismatch (or 404 from an old binary) demotes the caster
        /// through the existing outdated-version flow.
        /// </summary>
        [HttpGet]
        [Route("GetConsensusVersion")]
        public ActionResult<string> GetConsensusVersion()
        {
            return Ok(Globals.ConsensusVersion.ToString());
        }

        /// <summary>
        /// Wave 5: producer-readiness signal. Casters query this before finalizing a winner —
        /// a node mid-recovery answers "false" and is skipped instead of wasting a round. A caster that asks with
        /// <paramref name="probation"/> is told "probation" by a node only its state probation holds back; any other is told "false".
        /// </summary>
        [HttpGet]
        [Route("ProducerReady")]
        public ActionResult<string> ProducerReadyCheck([FromQuery] bool probation = false)
        {
            return Ok(Globals.ProducerReady ? "true" : probation && Globals.ReadyButForProbation ? ProofUtility.OnProbationAnswer : "false");
        }

        /// <summary>
        /// Phase E: combined status used by the cooperative bootstrap agreement between seeds
        /// (tip + stall candidacy + identity in one call).
        /// </summary>
        [HttpGet]
        [Route("BootstrapStatus")]
        public ActionResult<string> BootstrapStatus()
        {
            var lastBlock = Globals.LastBlock;
            var account = AccountData.GetLocalValidator();
            var payload = new
            {
                Height = lastBlock?.Height ?? -1L,
                TipHash = lastBlock?.Hash ?? "",
                IsBootstrapCandidate = Globals.IsLocalBootstrapCaster && Globals.IsChainStalledForBootstrap,
                IsChainSynced = Globals.IsChainSynced,
                CasterCount = Globals.BlockCasters.Count,
                ValidatorAddress = Globals.ValidatorAddress ?? "",
                ValidatorPublicKey = account?.PublicKey ?? "",
                Version = Globals.CLIVersion
            };
            return Ok(JsonConvert.SerializeObject(payload));
        }

        /// <summary>
        /// Phase E: receives a peer seed's signed bootstrap-agreement notice. If this node is
        /// itself a stalled bootstrap candidate and its hash at the notice height matches, it
        /// counter-signs and returns its own notice; otherwise 409.
        /// </summary>
        [HttpPost]
        [Route("BootstrapAgree")]
        public ActionResult<string> BootstrapAgree([FromBody] BootstrapAgreementNotice? notice)
        {
            if (notice == null)
                return BadRequest();

            var counterSigned = BootstrapCoordinationService.HandleAgreeRequest(notice);
            if (counterSigned == null)
                return Conflict("Not a concurring bootstrap candidate.");

            return Ok(JsonConvert.SerializeObject(counterSigned));
        }

        /// <summary>
        /// An answer as <c>Ok(text)</c> gives it, from UTF-8 text many answers share: sent a piece at a time as the caller takes it, so
        /// that none has a copy of its own, however many ask at once or slowly they read.
        /// </summary>
        private sealed class SharedText : ActionResult
        {
            private const int PieceBytes = 32 * 1024;
            private readonly ReadOnlyMemory<byte>[] _parts;
            public SharedText(params ReadOnlyMemory<byte>[] parts) => _parts = parts;

            public override async Task ExecuteResultAsync(ActionContext context)
            {
                var (response, gone) = (context.HttpContext.Response, context.HttpContext.RequestAborted); // (a caller that left is no error)
                response.ContentType = "text/plain; charset=utf-8";
                response.ContentLength = _parts.Sum(p => (long)p.Length);
                foreach (var part in _parts)
                    for (var at = 0; at < part.Length && !gone.IsCancellationRequested; at += PieceBytes)
                        await response.Body.WriteAsync(part.Slice(at, Math.Min(PieceBytes, part.Length - at)), default);
            }
        }

        /// <summary>
        /// Wave 3: returns the membership record head, or the chain after {sinceSeq} for catch-up.
        /// Records are hash-chained + majority-signed, so callers verify them independently —
        /// no trust in this server is required.
        /// </summary>
        [HttpGet]
        [Route("GetMembershipRecord/{sinceSeq?}")]
        public ActionResult<string> GetMembershipRecord(long? sinceSeq = null)
        {
            if (sinceSeq.HasValue) return new SharedText(CasterMembershipStore.AnswerSince(sinceSeq.Value));
            var head = CasterMembershipStore.GetCurrent();
            var response = new MembershipRecordResponse { HeadSeq = head?.RecordSeq ?? -1 };
            if (head != null) response.Records = new List<CasterMembershipRecord> { head };
            return Ok(JsonConvert.SerializeObject(response));
        }

        /// <summary>
        /// Who is on the way into P (TM-V3): the events above <paramref name="sinceHeight"/> (a bond funded, a seat aged,
        /// queued, or entered P), and the alarm: the stake waiting to join against N, at a tenth, a third and a half. Chain
        /// state only; enforces nothing. AsOfHeight is the last block whose state this node has written: -1, with no events,
        /// while the state is rebuilt or waits for a repair. Ask on from the last event's Height, or from AsOfHeight when there was
        /// none (a long answer ends at a whole height), and now and then again from some blocks lower: the newest blocks can still
        /// be replaced. A notice can come again, as a seat's age does when the seat comes back: drop one whose Kind, Address and At
        /// were already read.
        /// </summary>
        [HttpGet]
        [Route("GetSeatNotices")]
        public ActionResult<string> GetSeatNotices([FromQuery] long sinceHeight = 0)
        {
            var (asOf, events, alarm) = SeatNotices.Feed(sinceHeight);
            return Ok(JsonConvert.SerializeObject(new { Success = true, AsOfHeight = asOf, Events = events, Alarm = alarm }));
        }

        /// <summary>
        /// Evidence recorded against validators (TM-S3), one row per offence: the kind (two attestations at one height, or
        /// two election records for one rung), the older message's height, the transaction and the evidence itself, which
        /// anyone can check again. Chain state only. With <paramref name="address"/>, that validator's alone.
        /// </summary>
        [HttpGet]
        [Route("GetEvidence")]
        public ActionResult<string> GetEvidence([FromQuery] string? address = null)
        {
            var rows = string.IsNullOrEmpty(address)
                ? SlashingEvidence.AllRows()
                : SlashingEvidence.RowsFor(address);
            return Ok(JsonConvert.SerializeObject(new { Success = true, Evidence = rows }));
        }

        /// <summary>
        /// A body read as its sender wrote it: this host binds bodies with System.Text.Json, which builds no Newtonsoft object
        /// (an action taking a JObject was answered 400 before it ran, whatever was sent). Strings stay strings. Null when the
        /// body is not an object.
        /// </summary>
        private static Newtonsoft.Json.Linq.JObject? BodyAsSent(System.Text.Json.JsonElement request) =>
            request.ValueKind == System.Text.Json.JsonValueKind.Object ? ConsensusData.ParseObjectNoDates(request.GetRawText()) : null;

        /// <summary>
        /// LOCALHOST ONLY: sends evidence that one validator key signed two conflicting messages (TM-S3), from an account
        /// of this node's wallet, with no fee. The body is { FromAddress, Evidence }: the Kind, the Signer and the
        /// two messages, as <see cref="SlashingEvidence"/> reads them. The same rules hold for a pre-signed transaction
        /// sent to TXV1/SendRawTransaction.
        /// </summary>
        [HttpPost]
        [OperatorRoute]
        [Route("SubmitEvidence")]
        [BoundedBody(typeof(SlashingEvidence.SubmitEvidenceShape))]
        public async Task<ActionResult<string>> SubmitEvidence([FromBody] System.Text.Json.JsonElement request)
        {
            try
            {
                var body = BodyAsSent(request);
                var from = body?["FromAddress"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)body["FromAddress"] : null;
                if (string.IsNullOrEmpty(from) || body?["Evidence"] is not Newtonsoft.Json.Linq.JObject evidence)
                    return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = "The body needs FromAddress and Evidence." }));
                var account = AccountData.GetSingleAccount(from);
                var key = account?.GetPrivKey;
                if (account == null || key == null)
                    return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = $"No key for {from} in this node's wallet." }));
                // Two attestations are sent in one order (A's block hash below B's): sorted here for the caller.
                var tx = SlashingEvidence.BuildTransaction(from, SlashingEvidence.InCanonicalOrder(evidence));
                tx.Signature = SignatureService.CreateSignature(tx.Hash, key, account.PublicKey);
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                if (!ok)
                    return Ok(JsonConvert.SerializeObject(new { Success = false, Message = why }));
                var scope = NotRelayedAnswer.BeginScope(); // this host's controllers carry no wallet API filter
                if (await TransactionData.SubmitOwnTransaction(tx, from, tx.Fee + tx.Amount, waitForAPeer: true) is { } notSent)
                    return Ok(NotRelayedAnswer.MarkText(JsonConvert.SerializeObject(new { Success = false, Message = notSent }), NotRelayedAnswer.Notes(scope)));
                return Ok(NotRelayedAnswer.MarkText(JsonConvert.SerializeObject(new { Success = true, Hash = tx.Hash }), NotRelayedAnswer.Notes(scope)));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// A seat's signature over a Base burn (TM-X2), given only when this node is a seat of the P in force at the epoch
        /// named and its own read of Base (two agreeing providers at a finalized block) shows the burn exactly so. The body is
        /// { Claim, Epoch, Asker, Time, Signature }: the asker, a seat or a caster of the committee, signs the request with its
        /// validator key (BurnAttestations.AskMessage). The answer is { Signer, Signature }, or the refusal.
        /// </summary>
        [HttpPost]
        [Route("SignBurnAttestation")]
        public async Task<ActionResult<string>> SignBurnAttestation([FromBody] System.Text.Json.JsonElement request)
        {
            try
            {
                var body = BodyAsSent(request);
                var claim = body?["Claim"] is Newtonsoft.Json.Linq.JObject c ? c.ToObject<VerifiedXCore.Bitcoin.Services.BurnAttestations.Claim>() : null;
                var epoch = body?["Epoch"]?.Type == Newtonsoft.Json.Linq.JTokenType.Integer ? (long)body["Epoch"]! : -1;
                if (claim == null || epoch < 0)
                    return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = "The body needs Claim and Epoch." }));
                var asker = body?["Asker"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)body["Asker"] : null;
                var time = body?["Time"]?.Type == Newtonsoft.Json.Linq.JTokenType.Integer ? (long)body["Time"]! : 0;
                var askSignature = body?["Signature"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)body["Signature"] : null;
                // The asker's signature is checked within its caller's budget. Kestrel names every caller's address; a call
                // made in this process (no request behind it) is not budgeted.
                var caller = HttpContext?.Connection.RemoteIpAddress;
                var (signature, refusal) = await VerifiedXCore.Bitcoin.Services.BurnAttestations.SignAskedAsync(claim, epoch, asker, time, askSignature,
                    mayCheck: caller == null ? null : () => VerifiedXCore.Bitcoin.Attestation.BtcReportSignatureBudget.TryTakeForBurnAsk(asker!, caller, Globals.LastBlock?.Height ?? 0));
                return Ok(signature != null
                    ? JsonConvert.SerializeObject(new { Success = true, signature.Signer, signature.Signature })
                    : JsonConvert.SerializeObject(new { Success = false, Message = refusal }));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" }));
            }
        }

        /// <summary>
        /// Operator maintenance, LOCALHOST ONLY: wipes the caster membership record chain and
        /// returns the node to the legacy era (cert enforcement disarmed). For disaster recovery
        /// when the stored chain has diverged from the live network — e.g. seeds holding a
        /// genesis record whose committee no longer matches the actual caster set. The record
        /// era is re-minted at the next coordinated restart.
        /// </summary>
        [HttpPost]
        [OperatorRoute]
        [Route("ClearMembershipRecord")]
        public ActionResult<string> ClearMembershipRecord()
        {
            var removed = CasterMembershipStore.ClearAllForOperatorReset();
            return Ok(JsonConvert.SerializeObject(new
            {
                Success = true,
                RecordsRemoved = removed,
                RecordEraActive = CasterMembershipStore.RecordEraActive,
                CertEnforceHeight = Globals.CertEnforceHeight
            }));
        }

        /// <summary>
        /// LOCALHOST ONLY. Once forgot which block this caster signed at each height; forgetting let it sign a second block
        /// at a height it signed. Now the claims are kept and the node signs nothing slashable for the signing record's
        /// window (Globals.SigningRecordBlocks) from its tip. A claim proven never to be certified is given up on its own.
        /// </summary>
        [HttpPost]
        [OperatorRoute]
        [Route("ClearAttestationGuard")]
        public ActionResult<string> ClearAttestationGuard()
        {
            var (kept, through) = AttestationGuard.ClearForOperatorReset();
            return Ok(JsonConvert.SerializeObject(new { Success = through >= 0, ClaimsRemoved = 0, ClaimsKept = kept, SilencedThroughHeight = through }));
        }

        /// <summary>
        /// BOOTSTRAP-RESET (Sep 2026), LOCALHOST ONLY: the operator's answer to the one question the
        /// node cannot decide — a stalled chain whose committee majority does not answer the survey
        /// (dead, or partitioned and producing elsewhere?). Arms the next survey window on THIS seed
        /// to treat CommitteeUnreachable as Stalled. PeerAhead, HashDisagreement and InsufficientReach
        /// still veto; the other seeds still co-sign only under their own stale-tip rule. Run on any
        /// one seed after confirming the silent nodes are actually down.
        /// </summary>
        [HttpPost]
        [OperatorRoute]
        [Route("BootstrapResetForce")]
        public ActionResult<string> BootstrapResetForce()
        {
            if (!Globals.IsLocalBootstrapCaster)
                return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = "Not a bootstrap seed — the reset is proposed by seeds only." }));

            BootstrapResetService.ForceNextReset();
            return Ok(JsonConvert.SerializeObject(new
            {
                Success = true,
                ForceArmed = BootstrapResetService.ForceArmed,
                ForceWindowSeconds = BootstrapResetService.ForceWindowSeconds,
                BootstrapState = BootstrapCoordinationService.State.ToString(),
                TipAgeSeconds = CasterMembershipStore.TipAgeSeconds(),
                MinStallSeconds = CasterMembershipStore.BootstrapResetMinStallSeconds,
                Note = "Next survey window may propose a seed-set committee reset if no peer is ahead and all reachable nodes agree on our tip hash."
            }));
        }

        /// <summary>BOOTSTRAP-RESET: read-only progress of the survey ladder (any caller).</summary>
        [HttpGet]
        [Route("BootstrapResetStatus")]
        public ActionResult<string> BootstrapResetStatus()
        {
            var head = CasterMembershipStore.GetCurrent();
            return Ok(JsonConvert.SerializeObject(new
            {
                IsSeed = Globals.IsLocalBootstrapCaster,
                BootstrapState = BootstrapCoordinationService.State.ToString(),
                TipHeight = Globals.LastBlock?.Height ?? -1L,
                TipAgeSeconds = CasterMembershipStore.TipAgeSeconds(),
                MinStallSeconds = CasterMembershipStore.BootstrapResetMinStallSeconds,
                RecordSeq = head?.RecordSeq ?? -1L,
                CommitteeSize = head?.Casters.Count ?? 0,
                CommitteeQuorum = head != null ? ConsensusQuorum.Required(head.Casters.Count) : 0,
                ConsecutiveStalledSurveys = BootstrapResetService.Consecutive,
                RequiredConsecutiveSurveys = BootstrapResetService.RequiredConsecutiveSurveys,
                LastVerdict = BootstrapResetService.LastVerdict,
                LastDetail = BootstrapResetService.LastDetail,
                ForceArmed = BootstrapResetService.ForceArmed,
                WatchdogStalledSeconds = ChainProgressWatchdog.StalledSeconds
            }));
        }

        /// <summary>
        /// Wave 3: a proposer requests our signature on a candidate rotation record. We sign only
        /// if it derives correctly from OUR head, we are in the previous set, and we have not
        /// signed a different record at that seq (equivocation guard).
        /// </summary>
        [HttpPost]
        [Route("SignMembershipRecord")]
        public async Task<ActionResult<string>> SignMembershipRecord([FromBody] MembershipSignRequest? request)
        {
            if (request?.Candidate == null)
                return BadRequest();
            var signature = await CasterMembershipService.HandleSignRequestAsync(request);
            if (signature == null)
                return Conflict("Refused to sign.");
            return Ok(JsonConvert.SerializeObject(signature));
        }

        /// <summary>SEAT-HEAL: a restarted committee member asks for its seat back. Always answers (approve or refuse, with
        /// our head sequence so a requester behind on the record can catch up).</summary>
        [HttpPost]
        [Route("RequestCasterResume")]
        public ActionResult<string> RequestCasterResume([FromBody] CasterResumeRequest? request)
        {
            if (request == null || string.IsNullOrEmpty(request.Address))
                return BadRequest();
            return Ok(JsonConvert.SerializeObject(CasterSeatService.HandleResumeRequest(request)));
        }

        /// <summary>SEAT-HEAL: a member resumed; verified against our record before it re-enters our live list.</summary>
        [HttpPost]
        [Route("AnnounceCasterResumed")]
        public ActionResult<string> AnnounceCasterResumed([FromBody] CasterResumedNotice? notice)
        {
            if (notice?.Request == null)
                return BadRequest();
            return CasterSeatService.HandleResumedNotice(notice) ? Ok("1") : Conflict("0");
        }

        /// <summary>SEAT-HEAL: /maintenance — a member about to restart asks for the longer grace period.</summary>
        [HttpPost]
        [Route("AnnounceCasterMaintenance")]
        public ActionResult<string> AnnounceCasterMaintenance([FromBody] CasterMaintenanceNotice? notice)
        {
            if (notice == null)
                return BadRequest();
            return CasterSeatService.HandleMaintenanceNotice(notice) ? Ok("1") : Conflict("0");
        }

        /// <summary>
        /// Wave 3: receives a finalized (majority-signed) membership record. Full validation runs
        /// in TryAppend; on success the live caster pool is reconciled to the record.
        /// </summary>
        /// <summary>
        /// A seat's finality vote, posted by the voter to every seat. Held when it is a seat's validly signed vote for this
        /// chain inside the epochs kept (FinalityVotePool); nothing else is done with it here.
        /// </summary>
        [HttpPost]
        [Route("FinalityVote")]
        public ActionResult<string> FinalityVote([FromBody] FinalityVoteMessage? message)
        {
            if (message == null) return BadRequest();
            var refusal = FinalityVotePool.Receive(message.Text, message.Signature);
            return refusal == null || refusal == "known" ? Ok(refusal ?? "held") : BadRequest(refusal);
        }

        private static readonly object Announced = new();

        [HttpPost]
        [Route("AnnounceMembershipRecord")]
        public ActionResult<string> AnnounceMembershipRecord([FromBody] CasterMembershipRecord? record)
        {
            if (record == null)
                return BadRequest();
            // A lone election text for a rung that never opened here: refused before any of its signatures is verified.
            if (VreeElection.IncomingRefusal(record) is { } neverOpened)
                return Conflict(neverOpened);

            // Wave 6: a valid seed-signed GENESIS is accepted even when the local store is empty —
            // this is how adopting the record arms a node's era. TryAppend validates everything.
            // One announce at a time: its signatures are checked with the store's lock held, which this node's own work (the next
            // block's, an election's signature) needs too and so finds one announce ahead of it at most, however many are sent.
            bool appended;
            string reason;
            lock (Announced) appended = CasterMembershipStore.TryAppend(record, out reason);
            if (!appended)
            {
                // A stale announce (seq <= head) is normal gossip noise; anything else is logged loudly.
                var head = CasterMembershipStore.GetCurrent();
                if (head != null && record.RecordSeq > head.RecordSeq + 1)
                {
                    // We're behind by more than one — pull the chain from the sender's own store later.
                    CasterLogUtility.Log($"MEMBERSHIP: announce seq {record.RecordSeq} ahead of head {head.RecordSeq} — catch-up needed.", "MEMBERSHIP");
                }
                return Conflict(reason);
            }

            CasterMembershipService.ReconcileBlockCastersToRecord(record);
            return Ok("Appended");
        }

        /// <summary>
        /// F.2: single-call node health for update orchestration and runbooks.
        /// Green criteria for upgrades: IsChainSynced && StateTreiSynced && !Probation.Active
        /// && ForkStatus == "None" && height within ~1 of peers.
        /// </summary>
        [HttpGet]
        [Route("Health")]
        public ActionResult<string> Health()
        {
            var lastBlock = Globals.LastBlock;
            var probation = BlockValidatorService.GetProbationStatus();
            var vree = VreeService.Status();
            var payload = new
            {
                VreeActive = vree.Active,
                VreeAckCount = vree.AckCount,
                VreeReachSet = vree.ReachSet,
                VreeStandDown = vree.StandDown,
                // How long this node's tip has stood still: the clock an election reads (StallSeconds below is fork detection's,
                // which counts only while peers are ahead, so it reads 0 through a stall of the whole network).
                VreeStallSeconds = lastBlock == null || lastBlock.Height < 0 ? -1L : VreeElection.StallSeconds(),
                Version = Globals.CLIVersion,
                ConsensusVersion = Globals.ConsensusVersion,
                Height = lastBlock?.Height ?? -1L,
                TipHash = lastBlock?.Hash ?? "",
                IsChainSynced = Globals.IsChainSynced,
                IsValidator = !string.IsNullOrEmpty(Globals.ValidatorAddress),
                // Whether this node would sign a Base mint for a lock right now (BaseBridgeAttestationService.NotReadyToAttest:
                // at the network's height with a recent tip, not stalled, not on another chain than its peers). A node about
                // to make a bridge lock asks this of the contract's signers; only the signer knows how old its own tip is.
                ReadyToAttest = Bitcoin.Services.BaseBridgeAttestationService.NotReadyToAttest() == null,
                IsBlockCaster = Globals.IsBlockCaster,
                // SEAT-HEAL: casting right now (resumed, record current). Peers time a member's absence by this.
                Casting = CasterSeatService.CastingNow,
                // The height through which this node signs nothing slashable (a stored silence or the restart floor); 0 when
                // none, long.MaxValue while unknown. Peers' absence timers allow a short one; an election counts a candidate
                // silenced past the tip as down. Reported by every validator, caster or not.
                SilencedThrough = SigningRecord.SilencedThroughReported(),
                InBootstrap = Globals.IsBootstrapMode,
                BootstrapState = BootstrapCoordinationService.State.ToString(),
                StateTreiSynced = StateTreiStatusService.IsSynced(),
                Probation = new { Active = probation.Active, Streak = probation.Streak },
                MembershipRecordSeq = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1L,
                // The ratified election this node holds that has not begun: a node that passes one on leaves out who has it.
                ElectionHeld = CasterMembershipStore.HeldElection() is { } elected && VreeElection.ElectionNotStarted(elected, lastBlock?.Height ?? -1L) ? elected.RecordHash : "",
                ForkStatus = ForkDetectionService.ForkStatusText,
                // STALL-RESOLVE: explicit self-report. SyncState is Healthy | Stalled | Recovering.
                // A stalled node stops explorer check-ins and on-chain heartbeats, so an operator
                // seeing it vanish from the explorer can hit this endpoint to tell "offline" from
                // "online but stuck", and read exactly where it is stuck and what it has tried.
                SyncState = ForkDetectionService.SyncState,
                StallSeconds = ForkDetectionService.StallSeconds,
                StalledAtHeight = ForkDetectionService.StalledAtHeight,
                DivergenceHeight = ForkDetectionService.KnownDivergenceHeight,
                RecoveryAttempts = ForkDetectionService.RecoveryAttempts,
                LastRecoveryAttemptUtc = ForkDetectionService.LastRecoveryAttemptUtc,
                LastRecoveryResult = ForkDetectionService.LastRecoveryResult,
                ProducerReady = Globals.ProducerReady,
                PeerCount = Globals.Nodes.Count,
                ValidatorPeerCount = Globals.ValidatorNodes.Count,
                CasterCount = Globals.BlockCasters.Count,
                UpTimeSeconds = (long)(DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds
            };
            return Ok(JsonConvert.SerializeObject(payload));
        }

        /// <summary>The collector of a rung asks for this validator's signature on it. For a later rung it signs its request (<paramref name="asked"/>), and nobody else is given one; the answer names the rule that refused.</summary>
        [HttpGet]
        [Route("GetElectionSignature/{height}/{rung}")]
        public ActionResult<string> GetElectionSignature(long height, int rung, [FromQuery] string? replaced = null, [FromQuery] string? asked = null, [FromQuery] string? round = null) =>
            Ok(JsonConvert.SerializeObject(VreeService.AnswerSignature(height, rung, replaced, asked, round)));

        /// <summary>As above, for a request that shows the electors' reports, by which this validator signs a rung that passes over members it did not find down itself.</summary>
        [HttpPost]
        [Route("GetElectionSignature/{height}/{rung}")]
        public ActionResult<string> GetElectionSignatureByReports(long height, int rung, [FromBody] VreeSignatureRequest? request) =>
            request?.Replaced == null ? BadRequest() : Ok(JsonConvert.SerializeObject(VreeService.AnswerSignature(height, rung, string.Join(",", request.Replaced), request.Asked, shown: request)));

        /// <summary>An elector that collects the end of the committee's term asks for this validator's signature. A read: what it signs is the same for every asker.</summary>
        [HttpGet]
        [Route("GetTermEndSignature/{checkpoint}")]
        public ActionResult<string> GetTermEndSignature(long checkpoint) =>
            Ok(JsonConvert.SerializeObject(TermEndService.AnswerSignature(checkpoint)));

        /// <summary>The order this node holds that ends a committee's term above a height, or "0".</summary>
        [HttpGet]
        [Route("GetTermEnd/{above}")]
        public ActionResult<string> GetTermEnd(long above) =>
            Ok(TermEndService.Serve(above) is { } order ? JsonConvert.SerializeObject(order) : "0");

        /// <summary>The first block above a height that carried an election on this node's chain, or 0: a node that holds an order asks where it was answered.</summary>
        [HttpGet]
        [Route("GetElectionAbove/{height}")]
        public ActionResult<string> GetElectionAbove(long height) => Ok((TermEnd.ElectionAbove(height) ?? 0).ToString());

        /// <summary>An order that ends the committee's term, sent by whoever collected it. Kept when two thirds of the electors signed it.</summary>
        [HttpPost]
        [Route("AnnounceTermEnd")]
        public ActionResult<string> AnnounceTermEnd([FromBody] TermEndOrder? order)
        {
            if (order == null) return BadRequest();
            var refusal = TermEndService.Take(order);
            return refusal == null || refusal == "known" ? Ok(refusal ?? "kept") : Conflict(refusal);
        }

        /// <summary>A caster's certified tip. The acknowledgement says this validator verified it and does not sign an election against it.</summary>
        [HttpPost]
        [Route("ProbeTip")]
        public async Task<ActionResult<string>> ProbeTip([FromBody] VreeProbe? probe) =>
            Ok(JsonConvert.SerializeObject(await VreeService.AnswerProbeAsync(probe, HttpContext.Connection.RemoteIpAddress?.ToString())));

        /// <summary>The electorate as this node computes it near its tip.</summary>
        [HttpGet]
        [Route("GetElectorate")]
        public ActionResult<string> GetElectorate() =>
            Ok(JsonConvert.SerializeObject(VreeService.Electorate()));

        /// <summary>
        /// Operator maintenance, LOCALHOST ONLY, on a committee member: a majority-signed hold so a planned restart of the
        /// committee does not trigger an election. Issue it before stopping anything. All holds of one term together keep an elector
        /// from electing for no longer than the longest one can (VreeService.HoldsMayGoOn); a hold beyond that has no effect.
        /// </summary>
        [HttpPost]
        [OperatorRoute]
        [Route("VreeMaintenanceHold/{seconds}")]
        public async Task<ActionResult<string>> VreeMaintenanceHold(long seconds)
        {
            if (seconds <= 0 || seconds > VreeElection.MaxHoldSeconds)
                return BadRequest(JsonConvert.SerializeObject(new { Success = false, Message = $"seconds must be 1..{VreeElection.MaxHoldSeconds}." }));
            var ok = await CasterMembershipService.ProposeRotationAsync(VreeElection.MaintenanceHoldChangeType, "", null, seconds);
            return Ok(JsonConvert.SerializeObject(new { Success = ok, Seconds = seconds, RecordSeq = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1 }));
        }

        [HttpGet]
        [Route("SendSeedPart")]
        public ActionResult<string> SendSeedPart()
        {
            try
            {
                if (BlockcasterNode._currentRound == null)
                    return BadRequest();

                if (BlockcasterNode._currentRound.IsFinalized)
                    return BadRequest();

                var seedPart = BlockcasterNode._currentRound.SeedPiece.ToString();
                return Ok(seedPart);
            }
            catch { return BadRequest(); }
        }

        [HttpGet]
        [Route("VerifyBlock/{nextBlock}/{**proofHash}")]
        [BlockReply(WaitForCandidate = true)]
        public async Task<ActionResult<string>> VerifyBlock(long nextBlock, string proofHash)
        {
            // From the proof-rules height, a node without its PLONK verifier does not hand out a block it produced.
            if (!Globals.ProofVerifierReady)
                return BadRequest();

            var block = Globals.NextValidatorBlock;

            if (block.Height != nextBlock)
            {
                await Task.Delay(2000);
                block = Globals.NextValidatorBlock;
            }

            if (block != null && block.Height == nextBlock)
            {
                // Wait for the candidate before taking a place for the reply.
                if (HttpContext != null && !await BlockReplyAttribute.Take(HttpContext))
                    return StatusCode(StatusCodes.Status503ServiceUnavailable);
                return Ok(JsonConvert.SerializeObject(block));
            }
            
            return BadRequest();
        }

        [HttpGet]
        [Route("Blockcasters")]
        public ActionResult<string> Blockcasters()
        {
            var casterList = Globals.BlockCasters.ToList();
            if (casterList.Any())
                return Ok(JsonConvert.SerializeObject(casterList, Formatting.Indented));

            return Ok("0");
        }

        [HttpGet]
        [Route("ValidatorInfo")]
        public ActionResult<string> ValidatorInfo()
        {
            return Ok($"{Globals.ValidatorAddress},{Globals.ValidatorPublicKey}");
        }

        /// <summary>
        /// Get list of currently active vBTC V2 validators (based on heartbeat)
        /// Used by non-validators to fetch the latest validator list from the network
        /// </summary>
        /// <returns>Active validators</returns>
        [HttpGet]
        [Route("GetActiveValidators")]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        public async Task<string> GetActiveValidators()
        {
            try
            {
                // Get validators using blockchain-based staleness check
                var currentBlock = Globals.LastBlock.Height;
                var activeValidators = Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators();

                return JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = "Active validators retrieved",
                    CurrentBlock = currentBlock,
                    TotalValidators = activeValidators?.Count ?? 0,
                    ActiveValidators = activeValidators
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.Generic(ex)}" });
            }
        }

        #region FIX 4 + FIX 5 — GetCasters + ProposePromotion endpoints

        /// <summary>
        /// FIX 4: Returns the current BlockCasters list as JSON.
        /// Used by non-casters for self-recovery heartbeat.
        /// </summary>
        [HttpGet]
        [Route("GetCasters")]
        public ActionResult<string> GetCasters()
        {
            try
            {
                var casters = Globals.BlockCasters.ToList()
                    .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                    .Select(c => new CasterInfo
                    {
                        Address = c.ValidatorAddress!,
                        PeerIP = (c.PeerIP ?? "").Replace("::ffff:", ""),
                        PublicKey = c.ValidatorPublicKey ?? ""
                    })
                    .ToList();

                return Ok(JsonConvert.SerializeObject(new
                {
                    Height = Globals.LastBlock?.Height ?? 0,
                    Casters = casters
                }));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { Height = 0, Casters = new List<CasterInfo>(), Error = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// FIX 5: Receives a promotion proposal from a peer caster.
        /// </summary>
        [HttpPost]
        [Route("ProposePromotion")]
        public async Task<ActionResult<string>> ProposePromotion([FromBody] PromotionProposalRequest? proposal)
        {
            try
            {
                if (proposal == null || string.IsNullOrEmpty(proposal.CandidateAddress))
                {
                    return Ok(JsonConvert.SerializeObject(new PromotionProposalResponse
                    {
                        Accepted = false,
                        Reason = "Invalid request",
                        ResponderAddress = Globals.ValidatorAddress ?? ""
                    }));
                }

                var result = await CasterDiscoveryService.EvaluatePromotionProposal(proposal);
                CasterLogUtility.Log(
                    $"HTTP /ProposePromotion from {HttpContext.Connection.RemoteIpAddress}: candidate={proposal.CandidateAddress} accepted={result.Accepted} reason={result.Reason}",
                    "CasterFlow");
                return Ok(JsonConvert.SerializeObject(result));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new PromotionProposalResponse
                {
                    Accepted = false,
                    Reason = $"Error: {ApiErrorText.Generic(ex)}",
                    ResponderAddress = Globals.ValidatorAddress ?? ""
                }));
            }
        }

        #endregion

        #region FROST Key Backup

        /// <summary>
        /// Manually trigger FROST key recovery from peer validators.
        /// Used when a validator's database has been wiped and needs to restore FROST key packages.
        /// </summary>
        /// <summary>One FROST key recovery or backup broadcast at a time: each asks every peer and writes the key store.</summary>
        private static readonly SemaphoreSlim FrostKeyOperatorGate = new(1, 1);

        [HttpPost]
        [OperatorRoute]
        [Route("FrostKeyRecover")]
        public async Task<ActionResult<string>> FrostKeyRecover()
        {
            if (!await FrostKeyOperatorGate.WaitAsync(0))
                return Conflict(JsonConvert.SerializeObject(new { success = false, error = "A FROST key recovery or broadcast is already running." }));
            try
            {
                // As a key holder: a holder that has stopped validating can still get its shares back.
                var me = Bitcoin.FROST.FrostHolderIdentity.Current;
                if (string.IsNullOrEmpty(me))
                    return BadRequest(JsonConvert.SerializeObject(new { success = false, error = "Not running as a validator or key holder" }));

                var activeValidators = Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators();
                if (activeValidators == null || activeValidators.Count == 0)
                    return Ok(JsonConvert.SerializeObject(new { success = false, error = "No active validators found" }));

                var recovery = await Bitcoin.Services.FrostKeyBackupService.RecoverKeysFromPeersWithRetry(
                    me, activeValidators);
                var recoveredCount = recovery.Restored;

                return Ok(JsonConvert.SerializeObject(new
                {
                    success = recoveredCount > 0,
                    recoveredKeyPackages = recoveredCount,
                    peersAsked = recovery.PeersAsked,
                    peersUnanswered = recovery.PeersFailed,
                    unconfirmedKeyPackages = recovery.Unconfirmed.Count,
                    message = (recoveredCount > 0
                        ? $"Successfully recovered {recoveredCount} FROST key package(s) from peers"
                        : "No FROST key backup was recovered from any peer")
                        + (recovery.Unconfirmed.Count > 0
                            ? $". {recovery.Unconfirmed.Count} could not be checked or saved and were not restored: their vault is not on chain, too few of the key's other holders answered, or this node's key store did not take them (see the error log). The peers keep them; run this again later."
                            : "")
                }));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { success = false, error = $"Recovery failed: {ApiErrorText.Generic(ex)}" }));
            }
            finally { FrostKeyOperatorGate.Release(); }
        }

        /// <summary>
        /// Manually trigger retroactive broadcast of all existing FROST key packages to peers.
        /// Used to distribute backups for keys from already-completed DKG ceremonies.
        /// </summary>
        [HttpPost]
        [OperatorRoute]
        [Route("FrostKeyBroadcastAll")]
        public async Task<ActionResult<string>> FrostKeyBroadcastAll()
        {
            if (!await FrostKeyOperatorGate.WaitAsync(0))
                return Conflict(JsonConvert.SerializeObject(new { success = false, error = "A FROST key recovery or broadcast is already running." }));
            try
            {
                if (string.IsNullOrEmpty(Globals.ValidatorAddress))
                    return BadRequest(JsonConvert.SerializeObject(new { success = false, error = "Not running as a validator" }));

                var activeValidators = Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators();
                if (activeValidators == null || activeValidators.Count == 0)
                    return Ok(JsonConvert.SerializeObject(new { success = false, error = "No active validators found" }));

                var (totalSuccess, totalFail) = await Bitcoin.Services.FrostKeyBackupService.BroadcastAllExistingBackups(
                    Globals.ValidatorAddress, activeValidators);

                return Ok(JsonConvert.SerializeObject(new
                {
                    success = true,
                    totalSuccessfulPeerStores = totalSuccess,
                    totalFailedPeerStores = totalFail,
                    message = $"Retroactive broadcast complete: {totalSuccess} successful, {totalFail} failed"
                }));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { success = false, error = $"Broadcast failed: {ApiErrorText.Generic(ex)}" }));
            }
            finally { FrostKeyOperatorGate.Release(); }
        }

        #endregion

        #region Consensus Diagnostics (read-only)

        private bool IsBannedRemote()
        {
            var remoteIp = HttpContext?.Connection?.RemoteIpAddress?.ToString().Replace("::ffff:", "");
            return remoteIp != null && Globals.BannedIPs?.ContainsKey(remoteIp) == true;
        }

        /// <summary>
        /// Recent block rejections (height/validator/hash + the rollback tag naming the failing
        /// validation gate) and recent DB rollbacks. In-memory ring, ~200 entries, newest first.
        /// Read-only; exposes no secrets.
        /// </summary>
        [HttpGet]
        [Route("GetRejectionLog")]
        public ActionResult<string> GetRejectionLog()
        {
            if (IsBannedRemote())
                return Unauthorized();
            try
            {
                var payload = new
                {
                    BlockRejections = BlockDiagnostics.RejectionSnapshot(),
                    RecentRollbacks = BlockDiagnostics.RollbackSnapshot()
                };
                return Ok(JsonConvert.SerializeObject(payload, Formatting.Indented));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { Error = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// One-call consensus snapshot: tip, sync state, cert enforcement, committee/caster pool,
        /// recent round winners and approved hashes, pending BlockDict heights, failed producers,
        /// and attestation counts near the tip. Read-only; no proof/validator IPs beyond the
        /// already-public caster list.
        /// </summary>
        [HttpGet]
        [Route("GetConsensusState")]
        public ActionResult<string> GetConsensusState()
        {
            if (IsBannedRemote())
                return Unauthorized();
            try
            {
                var lastBlock = Globals.LastBlock;
                var tip = lastBlock?.Height ?? -1L;
                var head = CasterMembershipStore.GetCurrent();

                var approvedHashes = Globals.CasterApprovedBlockHashDict
                    .OrderByDescending(kv => kv.Key).Take(5)
                    .Select(kv => new { Height = kv.Key, Hash = kv.Value })
                    .ToList();

                var rounds = Globals.CasterRoundDict
                    .OrderByDescending(kv => kv.Key).Take(5)
                    .Select(kv => new
                    {
                        Height = kv.Key,
                        Validator = kv.Value?.Validator,
                        RoundAttempts = kv.Value?.RoundAttempts,
                        HasBlock = kv.Value?.Block != null,
                        BlockHash = kv.Value?.Block?.Hash
                    })
                    .ToList();

                var attestationCounts = new List<object>();
                for (var h = tip; h > tip - 3 && h > 0; h--)
                    attestationCounts.Add(new { Height = h, Count = ConsensusAttestationStore.GetForHeight(h).Count });

                var payload = new
                {
                    TimeUtc = DateTime.UtcNow,
                    Height = tip,
                    TipHash = lastBlock?.Hash ?? "",
                    TipValidator = lastBlock?.Validator ?? "",
                    TipTimestamp = lastBlock?.Timestamp ?? 0,
                    SecondsSinceLastBlock = Globals.LastBlockAddedTimestamp > 0 ? TimeUtil.GetTime() - Globals.LastBlockAddedTimestamp : -1,
                    Globals.IsChainSynced,
                    Globals.IsBlockCaster,
                    Globals.BlockTimeDiff,
                    Globals.CertEnforceHeight,
                    CertEnforcementActive = tip >= 0 && tip + 1 >= Globals.CertEnforceHeight,
                    Globals.ConsensusVersion,
                    MembershipRecordSeq = head?.RecordSeq ?? -1,
                    Seat = CasterSeatService.Snapshot(),
                    Committee = head?.Casters?.Select(c => c.Address).ToList() ?? new List<string>(),
                    BlockCasters = Globals.BlockCasters.ToList()
                        .Select(c => new { Address = c.ValidatorAddress, PeerIP = (c.PeerIP ?? "").Replace("::ffff:", "") })
                        .ToList(),
                    NetworkValidatorCount = Globals.NetworkValidators.Count,
                    FailedProducers = Globals.FailedProducerDict
                        .Select(kv => new { Address = kv.Key, LastFailTime = kv.Value.Item1, FailCount = kv.Value.Item2 })
                        .ToList(),
                    PendingBlockDictHeights = BlockDownloadService.BlockDict
                        .Select(kv => new { Height = kv.Key, Candidates = kv.Value?.Count ?? 0 })
                        .OrderBy(x => x.Height)
                        .ToList(),
                    ApprovedBlockHashes = approvedHashes,
                    RecentRounds = rounds,
                    AttestationCounts = attestationCounts,
                    EvidenceWatcher = EvidenceWatcher.Snapshot(),
                    OwnKeyAlarm = OwnKeyAlarm.Snapshot()
                };
                return Ok(JsonConvert.SerializeObject(payload, Formatting.Indented));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { Error = ApiErrorText.Generic(ex) }));
            }
        }

        /// <summary>
        /// Per-round consensus audit narrative. No height → the live in-progress round; with a
        /// height → the archived audit (retained ~1000 blocks behind tip). StepMessages is
        /// one-behind by design — CurrentStepMessage carries the newest step.
        /// </summary>
        [HttpGet]
        [Route("GetRoundAudit/{blockHeight?}")]
        public ActionResult<string> GetRoundAudit(long? blockHeight = null)
        {
            if (IsBannedRemote())
                return Unauthorized();
            try
            {
                CasterRoundAudit? audit;
                if (blockHeight == null)
                    audit = BlockcasterNode.CasterRoundAudit;
                else
                    Globals.CasterRoundAuditDict.TryGetValue(blockHeight.Value, out audit);

                if (audit == null)
                    return Ok(JsonConvert.SerializeObject(new { Found = false, RequestedHeight = blockHeight }));

                var payload = new
                {
                    Found = true,
                    audit.BlockHeight,
                    audit.TimeStart,
                    audit.Cycles,
                    audit.Step,
                    CurrentStepMessage = audit.StepMessage,
                    StepHistory = audit.StepMessages?.ToList() ?? new List<string>(),
                    ElapsedMs = (long)audit.GetElapsedTime().TotalMilliseconds
                };
                return Ok(JsonConvert.SerializeObject(payload, Formatting.Indented));
            }
            catch (Exception ex)
            {
                return Ok(JsonConvert.SerializeObject(new { Error = ApiErrorText.Generic(ex) }));
            }
        }

        #endregion
    }
}
