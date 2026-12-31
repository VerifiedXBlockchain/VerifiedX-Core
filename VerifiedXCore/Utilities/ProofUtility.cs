using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace VerifiedXCore.Utilities
{
    public class ProofUtility
    {
        private static readonly object ProofCacheLock = new object();
        private static long _proofCacheHeight = long.MinValue;
        private static List<Proof>? _allProofsCache;

        /// <summary>HEIGHT-GATE: Maximum number of blocks a validator can be behind chain tip
        /// and still be eligible for proof generation and winner selection.
        /// Sep 2026: lowered from 5 to 0. A producer that is even one block behind cannot craft
        /// tip+1 (its block would extend the wrong parent), and the bootstrap-node stall was a
        /// winner at behind=2 that passed this gate and then "returned no block" for three rounds.
        /// The cached height can be up to HEIGHT_CACHE_TTL_SECONDS stale, so
        /// <see cref="IsValidatorAtHeight"/> re-queries live before rejecting on a cached value.</summary>
        public const int HEIGHT_GATE_MAX_BEHIND = 0;

        /// <summary>Pure gate decision (tested): at the tip or ahead passes; any lag fails.</summary>
        internal static bool IsWithinHeightGate(long chainTip, long peerHeight) => (chainTip - peerHeight) <= HEIGHT_GATE_MAX_BEHIND;

        /// <summary>HEIGHT-GATE: How long (in seconds) to cache a validator's reported height
        /// before re-checking via HTTP. Short TTL ensures we detect when validators finish syncing.</summary>
        public const int HEIGHT_CACHE_TTL_SECONDS = 60;

        /// <summary>STALL-HEAL: Consecutive round failures at the same height. Set by consensus loop, read by VersionGate.</summary>
        public static volatile int StallRoundFailCount = 0;
        /// <summary>STALL-HEAL: Height at which stall counting started.</summary>
        public static long StallHeight = -1;
        /// <summary>STALL-HEAL: Minimum consecutive failures before triggering mass liveness sweep.</summary>
        public const int STALL_SWEEP_THRESHOLD = 3;
        /// <summary>STALL-HEAL: Timestamp of last mass sweep to prevent running it every round.</summary>
        private static long _lastMassSweepTick = 0;
        /// <summary>STALL-HEAL: Minimum interval between mass sweeps (30 seconds).</summary>
        private const long MASS_SWEEP_COOLDOWN_MS = 30_000;

        /// <summary>
        /// STALL-HEAL: Called by the consensus loop to track consecutive round failures.
        /// When failures exceed STALL_SWEEP_THRESHOLD, triggers a mass liveness sweep.
        /// </summary>
        public static void TrackRoundFailure(long height)
        {
            if (Interlocked.Read(ref StallHeight) == height)
            {
                StallRoundFailCount++;
            }
            else
            {
                Interlocked.Exchange(ref StallHeight, height);
                StallRoundFailCount = 1;
            }
        }

        /// <summary>
        /// STALL-HEAL: Reset stall tracking when a block is successfully produced.
        /// </summary>
        public static void ResetStallTracking()
        {
            StallRoundFailCount = 0;
            Interlocked.Exchange(ref StallHeight, -1);
        }

        /// <summary>
        /// STALL-HEAL: Whether the network is currently in a stall condition
        /// (multiple consecutive round failures at the same height).
        /// </summary>
        public static bool IsStalling => StallRoundFailCount >= STALL_SWEEP_THRESHOLD;

        /// <summary>
        /// STALL-HEAL: Performs a parallel HTTP liveness check on ALL non-caster NetworkValidators.
        /// Any validator that fails the check gets CheckFailCount=4, immediately removing it from
        /// future proof generation. After the sweep, clears the proof cache so the next round uses
        /// the pruned list. This is the nuclear option — only triggered after STALL_SWEEP_THRESHOLD
        /// consecutive round failures at the same height.
        /// </summary>
        public static async Task MassLivenessSweepAsync()
        {
            var now = Environment.TickCount64;
            if ((now - _lastMassSweepTick) < MASS_SWEEP_COOLDOWN_MS)
            {
                CasterLogUtility.Log(
                    $"STALL-HEAL: Mass sweep skipped — cooldown ({(now - _lastMassSweepTick)}ms < {MASS_SWEEP_COOLDOWN_MS}ms)",
                    "STALL-HEAL");
                return;
            }
            _lastMassSweepTick = now;

            var casterAddresses = new HashSet<string>(
                Globals.BlockCasters
                    .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                    .Select(c => c.ValidatorAddress!),
                StringComparer.Ordinal);

            // Get all non-caster validators that haven't already been excluded
            var candidates = Globals.NetworkValidators.Values
                .Where(nv => !string.IsNullOrEmpty(nv.Address)
                    && !casterAddresses.Contains(nv.Address)
                    && nv.CheckFailCount <= 3)
                .ToList();

            if (candidates.Count == 0)
            {
                CasterLogUtility.Log("STALL-HEAL: No candidates for mass sweep (all already excluded or are casters)", "STALL-HEAL");
                return;
            }

            CasterLogUtility.Log(
                $"STALL-HEAL: Starting mass liveness sweep of {candidates.Count} non-caster validators (StallRoundFailCount={StallRoundFailCount})",
                "STALL-HEAL");

            int evicted = 0;
            int alive = 0;

            // Parallel HTTP version check with 2s timeout per validator
            var tasks = candidates.Select(async nv =>
            {
                try
                {
                    var cleanIP = (nv.IPAddress ?? "").Replace("::ffff:", "");
                    if (string.IsNullOrEmpty(cleanIP)) return false;

                    using var client = Globals.HttpClientFactory.CreateClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var uri = $"http://{cleanIP}:{Globals.ValAPIPort}/valapi/validator/GetWalletVersion";
                    var resp = await client.GetAsync(uri, cts.Token);
                    if (resp.IsSuccessStatusCode)
                    {
                        var version = await resp.Content.ReadAsStringAsync();
                        if (!string.IsNullOrEmpty(version) && IsMajorVersionCurrent(version))
                        {
                            // Validator is alive and on current version
                            Interlocked.Increment(ref alive);
                            return true;
                        }
                    }
                    // HTTP responded but wrong version or error status
                    nv.CheckFailCount = 4;
                    Interlocked.Increment(ref evicted);
                    return false;
                }
                catch
                {
                    // Timeout or network error — validator unreachable
                    nv.CheckFailCount = 4;
                    Interlocked.Increment(ref evicted);
                    return false;
                }
            });

            await Task.WhenAll(tasks);

            // Clear the proof cache so the next round regenerates from the updated filter
            ClearProofGenerationCache();

            CasterLogUtility.Log(
                $"STALL-HEAL: Mass sweep complete — evicted={evicted}, alive={alive}, total={candidates.Count}. Proof cache cleared.",
                "STALL-HEAL");
        }

        public static void ClearProofGenerationCache()
        {
            lock (ProofCacheLock)
            {
                _proofCacheHeight = long.MinValue;
                _allProofsCache = null;
            }
        }

        public static async Task<List<Proof>> GenerateProofs()
        {
            return await GetOrCreateAllProofsAsync();
        }

        private static async Task<List<Proof>> GetOrCreateAllProofsAsync()
        {
            var blockHeight = Globals.LastBlock.Height + 1;

            lock (ProofCacheLock)
            {
                if (_proofCacheHeight == blockHeight && _allProofsCache != null)
                    return _allProofsCache;
            }

            await BanService.RunUnban();

            lock (ProofCacheLock)
            {
                if (_proofCacheHeight == blockHeight && _allProofsCache != null)
                    return _allProofsCache;
            }

            List<Proof> proofs;
            // FIX: Use legacy (NetworkValidators) path until liveness sweep confirms which validators
            // are actually reachable. The snapshot path reads from VBTCValidatorRegistry which contains
            // ALL historical validators including offline ones — we must not use it until we've verified liveness.
            if (Globals.IsBootstrapMode || !Globals.ValidatorLivenessSweepComplete)
                proofs = await GenerateProofsFromNetworkValidatorsLegacy();
            else
            {
                proofs = await GenerateProofsFromSnapshotAsync();
                if (proofs.Count == 0)
                    proofs = await GenerateProofsFromNetworkValidatorsLegacy();
            }

            lock (ProofCacheLock)
            {
                if (_proofCacheHeight == blockHeight && _allProofsCache != null)
                    return _allProofsCache;
                if (blockHeight >= _proofCacheHeight)
                {
                    _allProofsCache = proofs;
                    _proofCacheHeight = blockHeight;
                    Globals.LastProofBlockheight = blockHeight;
                }
            }

            return proofs;
        }

        /// <summary>Legacy path: in-memory NetworkValidators (bootstrap only).</summary>
        private static async Task<List<Proof>> GenerateProofsFromNetworkValidatorsLegacy()
        {
            List<Proof> proofs = new List<Proof>();

            var blockHeight = Globals.LastBlock.Height + 1;
            var prevHash = Globals.LastBlock.Hash;

            // FIX A: Only generate proofs for fully trusted validators.
            // The LastSeen fallback was allowing untrusted validators (hydrated from recent blocks
            // during startup with IsFullyTrusted=false) to enter the proof pool and win elections
            // they can't fulfill — causing version gate timeouts and block fetch failures.
            // This now aligns with EvalTick which also requires IsFullyTrusted for promotion.
            var newPeers = Globals.NetworkValidators.Values
                .Where(x => x.CheckFailCount <= 3 && x.IsFullyTrusted)
                .ToList();

            List<string> CompletedIPs = new List<string>();
            List<string> CompletedAddresses = new List<string>();
            int skippedNoPubKey = 0;
            int skippedNoState = 0;
            int skippedLowBalance = 0;
            int skippedDuplicate = 0;
            int skippedExcluded = 0;

            foreach (var val in newPeers)
            {
                if (val.Address == null)
                    continue;

                // FIX: Fallback — if the in-memory NetworkValidator entry has no PublicKey
                // (common when the entry was created without it, e.g. an older re-seed path
                // or a P2P advertisement that didn't include it), look it up from
                // Globals.BlockCasters which carries the genesis-trusted bootstrap pubkeys.
                // Without this fallback the legacy path silently drops the entry, allProofs
                // comes back empty, and the consensus loop stalls with no diagnostic.
                var pubKey = val.PublicKey;
                if (string.IsNullOrEmpty(pubKey))
                {
                    // VX-15: only a key that owns the address.
                    var fromCasters = Globals.BlockCasters
                        .FirstOrDefault(c => c.ValidatorAddress == val.Address && !string.IsNullOrEmpty(NetworkValidator.BoundPublicKey(val.Address, c.ValidatorPublicKey)));
                    if (fromCasters != null && !string.IsNullOrEmpty(fromCasters.ValidatorPublicKey))
                    {
                        pubKey = fromCasters.ValidatorPublicKey;
                        // Hydrate the NetworkValidator entry so future rounds don't take the slow path.
                        val.PublicKey = pubKey;
                        Globals.NetworkValidators[val.Address] = val;
                    }
                }

                if (string.IsNullOrEmpty(pubKey))
                {
                    skippedNoPubKey++;
                    continue;
                }

                if (CompletedIPs.Contains(val.IPAddress) ||
                    CompletedAddresses.Contains(val.Address))
                {
                    skippedDuplicate++;
                    continue;
                }
                if (IsProducerExcluded(val.Address) || ProducedARefusedBlockAt(val.Address, blockHeight) || VrfSeed.Ineligibility(val.Address, blockHeight) != null)
                {
                    skippedExcluded++;
                    continue;
                }

                CompletedIPs.Add(val.IPAddress);
                CompletedAddresses.Add(val.Address);

                var stateAddress = StateData.GetSpecificAccountStateTrei(val.Address);
                if (stateAddress == null)
                {
                    skippedNoState++;
                    continue;
                }

                if (stateAddress.Balance < ValidatorService.ValidatorRequiredAmount())
                {
                    skippedLowBalance++;
                    continue;
                }

                var proof = await CreateProof(val.Address, pubKey, blockHeight, prevHash);
                if (proof.Item1 != 0 && !string.IsNullOrEmpty(proof.Item2))
                {
                    proofs.Add(new Proof
                    {
                        Address = val.Address,
                        BlockHeight = blockHeight,
                        PreviousBlockHash = prevHash,
                        ProofHash = proof.Item2,
                        PublicKey = pubKey,
                        VRFNumber = proof.Item1,
                        IPAddress = (val.IPAddress ?? "").Replace("::ffff:", "")
                    });
                }
            }

            // DIAGNOSTIC: When we end up with zero proofs but had eligible peers, dump per-reason
            // counts so the operator can see *why* (no PublicKey / no state / low balance / etc.).
            // Without this the empty-set case in the consensus loop is otherwise invisible.
            if (proofs.Count == 0 && newPeers.Count > 0)
            {
                CasterLogUtility.Log(
                    $"PROOFS-DIAG (legacy): allProofs=0 peersConsidered={newPeers.Count} " +
                    $"skippedNoPubKey={skippedNoPubKey} skippedNoState={skippedNoState} " +
                    $"skippedLowBalance={skippedLowBalance} skippedDuplicate={skippedDuplicate} " +
                    $"skippedExcluded={skippedExcluded} BlockCasters={Globals.BlockCasters.Count}",
                    "PROOFS-DIAG");
            }

            return proofs;
        }

        /// <summary>Deterministic path: validator snapshot (post-bootstrap).</summary>
        private static async Task<List<Proof>> GenerateProofsFromSnapshotAsync()
        {
            List<Proof> proofs = new List<Proof>();
            var blockHeight = Globals.LastBlock.Height + 1;
            var prevHash = Globals.LastBlock.Hash;
            var snapshot = ValidatorSnapshotService.GetSnapshotForHeight(blockHeight);

            // FIX: After liveness sweep, filter snapshot entries against NetworkValidators.
            // The snapshot reads from VBTCValidatorRegistry (all historical validators),
            // but NetworkValidators has been cleaned by the liveness sweep to contain only
            // confirmed-reachable validators. Use it as an allowlist.
            var useNetworkFilter = Globals.ValidatorLivenessSweepComplete && Globals.NetworkValidators.Count > 0;

            foreach (var entry in snapshot)
            {
                if (string.IsNullOrEmpty(entry.PublicKey))
                    continue;

                // Skip validators not confirmed reachable by liveness sweep
                if (useNetworkFilter && !Globals.NetworkValidators.ContainsKey(entry.Address))
                    continue;

                // VX-05 (follow-up): the same eligibility every other caster applies to this proof when it arrives.
                if (ProducerIneligibility(entry.Address, blockHeight) != null)
                    continue;

                var proof = await CreateProof(entry.Address, entry.PublicKey, blockHeight, prevHash);
                if (proof.Item1 != 0 && !string.IsNullOrEmpty(proof.Item2))
                {
                    proofs.Add(new Proof
                    {
                        Address = entry.Address,
                        BlockHeight = blockHeight,
                        PreviousBlockHash = prevHash,
                        ProofHash = proof.Item2,
                        PublicKey = entry.PublicKey,
                        VRFNumber = proof.Item1,
                        IPAddress = (entry.IPAddress ?? "").Replace("::ffff:", "")
                    });
                }
            }

            return proofs;
        }

        /// <summary>
        /// Checks if a wallet version string has a major version this node accepts at its current height
        /// (Globals.MinimumPeerMajorVersion: the previous release until this release's first fork height, then this one).
        /// Returns false for null/empty/malformed versions.
        /// </summary>
        internal static bool IsMajorVersionCurrent(string? walletVersion)
        {
            if (string.IsNullOrEmpty(walletVersion))
                return false;
            try
            {
                var parts = walletVersion!.Split('.');
                if (parts.Length < 1) return false;
                var major = Convert.ToInt32(parts[0]);
                return major >= Globals.MinimumPeerMajorVersion(Globals.LastBlock?.Height ?? 0);
            }
            catch { return false; }
        }

        public static async Task<List<Proof>> GenerateCasterProofs()
        {
            var all = await GetOrCreateAllProofsAsync();

            // FIX: Filter BlockCasters to only include peers with current major wallet version.
            // This prevents phantom casters on outdated versions from inflating the proof count
            // and potentially winning VRF elections they can't fulfil.
            //
            // HYDRATE: Newly-promoted casters (see CasterDiscoveryService.HandlePromotion) may
            // enter BlockCasters with an empty WalletVersion because the signed CasterInfo
            // payload doesn't carry a version. Without this hydration they'd be silently
            // filtered out here, producing casterProofs=0 and permanently blocking a newly
            // promoted node from casting blocks.
            //
            // For our own entry we always know the version. For peers with an IP we do a
            // best-effort HTTP fetch of /valapi/validator/GetWalletVersion (same endpoint
            // used by CasterDiscoveryService.CheckCandidateVersionDetailed). On success the
            // result is cached directly on the Peers object; on failure we skip this caster
            // for this round and try again next tick.
            foreach (var c in Globals.BlockCasters)
            {
                if (string.IsNullOrEmpty(c.ValidatorAddress))
                    continue;
                if (!string.IsNullOrEmpty(c.WalletVersion))
                    continue;

                if (c.ValidatorAddress == Globals.ValidatorAddress)
                {
                    c.WalletVersion = Globals.CLIVersion;
                    continue;
                }

                if (string.IsNullOrEmpty(c.PeerIP))
                    continue;

                try
                {
                    using var verClient = Globals.HttpClientFactory.CreateClient();
                    using var verCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var verUri = $"http://{c.PeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/GetWalletVersion";
                    var verResp = await verClient.GetAsync(verUri, verCts.Token);
                    if (verResp.IsSuccessStatusCode)
                    {
                        var ver = await verResp.Content.ReadAsStringAsync();
                        if (!string.IsNullOrEmpty(ver))
                        {
                            c.WalletVersion = ver.Trim();
                            CasterLogUtility.Log(
                                $"Hydrated WalletVersion for caster {c.ValidatorAddress} at {c.PeerIP}: '{c.WalletVersion}'",
                                "PROOFS-HYDRATE");
                        }
                    }
                }
                catch { /* best-effort — will retry next proof generation cycle */ }
            }

            var validCasters = Globals.BlockCasters
                .Where(c => !string.IsNullOrEmpty(c.ValidatorAddress))
                .Where(c => IsMajorVersionCurrent(c.WalletVersion))
                .ToList();
            
            var casterAddrs = new HashSet<string>(
                validCasters.Select(c => c.ValidatorAddress!),
                StringComparer.Ordinal);
            var list = all.Where(p => casterAddrs.Contains(p.Address)).ToList();

            // DIAGNOSTIC: Log detail when casterProofs=0 but allProofs exist, to identify pool/caster mismatch
            if (list.Count == 0 && all.Count > 0)
            {
                var allAddrs = string.Join(", ", all.Select(p => p.Address).Distinct().Take(10));
                var casterAddrList = string.Join(", ", casterAddrs.Take(10));
                var totalBlockCasters = Globals.BlockCasters.Count;
                var castersWithAddr = Globals.BlockCasters.Count(c => !string.IsNullOrEmpty(c.ValidatorAddress));
                var netValCount = Globals.NetworkValidators.Count;
                CasterLogUtility.Log(
                    $"casterProofs=0 DIAGNOSTIC: allProofs={all.Count} proofAddrs=[{allAddrs}] " +
                    $"casterAddrs=[{casterAddrList}] BlockCasters.Total={totalBlockCasters} " +
                    $"BlockCasters.WithAddr={castersWithAddr} NetworkValidators={netValCount}",
                    "PROOFS-DIAG");
            }

            // Snapshot / NetworkValidators often omit seed casters; build missing proofs from agreed BlockCasters (pubkey on peer).
            var blockHeight = Globals.LastBlock.Height + 1;
            var prevHash = Globals.LastBlock.Hash;
            foreach (var peer in validCasters)
            {
                if (string.IsNullOrEmpty(peer.ValidatorAddress))
                    continue;
                
                // Try to populate missing public key from NetworkValidators or via HTTP
                if (string.IsNullOrEmpty(peer.ValidatorPublicKey))
                {
                    if (Globals.NetworkValidators.TryGetValue(peer.ValidatorAddress, out var nv) && !string.IsNullOrEmpty(nv.PublicKey))
                    {
                        peer.ValidatorPublicKey = nv.PublicKey;
                    }
                    else
                    {
                        // Fetch public key from the remote caster's ValidatorInfo endpoint
                        try
                        {
                            if (!string.IsNullOrEmpty(peer.PeerIP))
                            {
                                using var client = Globals.HttpClientFactory.CreateClient();
                                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                                var uri = $"http://{peer.PeerIP.Replace("::ffff:", "")}:{Globals.ValAPIPort}/valapi/validator/ValidatorInfo";
                                var response = await client.GetAsync(uri, cts.Token);
                                if (response.IsSuccessStatusCode)
                                {
                                    var infoStr = await response.Content.ReadAsStringAsync();
                                    if (!string.IsNullOrEmpty(infoStr) && infoStr.Contains(","))
                                    {
                                        var parts = infoStr.Split(',');
                                        if (parts.Length >= 2)
                                        {
                                            var remoteAddress = parts[0].Trim();
                                            var remotePubKey = parts[1].Trim();
                                            if (!string.IsNullOrEmpty(remotePubKey))
                                            {
                                                peer.ValidatorPublicKey = remotePubKey;
                                                if (string.IsNullOrEmpty(peer.ValidatorAddress))
                                                    peer.ValidatorAddress = remoteAddress;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch { /* best-effort */ }
                        
                        if (string.IsNullOrEmpty(peer.ValidatorPublicKey))
                            continue;
                    }
                }
                
                if (list.Exists(p => p.Address == peer.ValidatorAddress))
                    continue;

                var stateAddress = StateData.GetSpecificAccountStateTrei(peer.ValidatorAddress);
                if (stateAddress == null || stateAddress.Balance < ValidatorService.ValidatorRequiredAmount())
                    continue;
                if (VrfSeed.Ineligibility(peer.ValidatorAddress, blockHeight) != null)
                    continue;

                var proofTuple = await CreateProof(peer.ValidatorAddress, peer.ValidatorPublicKey, blockHeight, prevHash);
                if (proofTuple.Item1 != 0 && !string.IsNullOrEmpty(proofTuple.Item2))
                {
                    list.Add(new Proof
                    {
                        Address = peer.ValidatorAddress,
                        BlockHeight = blockHeight,
                        PreviousBlockHash = prevHash,
                        ProofHash = proofTuple.Item2,
                        PublicKey = peer.ValidatorPublicKey,
                        VRFNumber = proofTuple.Item1,
                        IPAddress = (peer.PeerIP ?? "").Replace("::ffff:", "")
                    });
                }
            }

            return list;
        }
        /// <summary>
        /// The VRF: a deterministic function of public data. Every node computes the same (VRF number,
        /// proof hash) for (publicKey, height, prevHash); casters compute proofs for every eligible
        /// validator themselves. Shared by creation and verification so the two cannot drift.
        /// From Globals.DrawByKeyHeight one key is one draw, however it is written (<see cref="AccountData.KeyInSmallLetters"/>).
        /// </summary>
        public static (uint VrfNumber, string ProofHash) ComputeVrf(string publicKey, long blockHeight, string prevBlockHash)
        {
            // From VrfSeedHeight the parent's hash, which its producer could grind, no longer enters the VRF (VrfSeed).
            var third = VrfSeed.ThirdInput(blockHeight, prevBlockHash);
            if (third == null)
                return (0, "");
            string seed = (blockHeight >= Globals.DrawByKeyHeight ? AccountData.KeyInSmallLetters(publicKey) : publicKey) + blockHeight.ToString() + third;
            byte[] combinedBytes = Encoding.UTF8.GetBytes(seed);
            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] hashBytes = sha256.ComputeHash(combinedBytes);
                //Produces non-negative by shifting and masking
                int randomBytesAsInt = BitConverter.ToInt32(hashBytes, 0);
                uint vrfNum = (uint)(randomBytesAsInt & 0x7FFFFFFF);
                return (vrfNum, ProofUtility.CalculateSHA256Hash(seed + vrfNum.ToString()));
            }
        }

        public static async Task<(uint, string)> CreateProof(string address, string publicKey, long blockHeight, string prevBlockHash)
        {
            var (vrfNum, proof) = ComputeVrf(publicKey, blockHeight, prevBlockHash);
            return (vrfNum, proof);
        }

        /// <summary>
        /// VX-05: content binding. PublicKey must derive Address; VRFNumber and ProofHash must equal the
        /// recomputed VRF output. Pure — no round or eligibility checks (see ValidateIncomingProof).
        /// </summary>
        public static bool VerifyProofBinding(Proof proof)
        {
            if (proof == null || string.IsNullOrEmpty(proof.Address) || string.IsNullOrEmpty(proof.PublicKey) ||
                string.IsNullOrEmpty(proof.PreviousBlockHash) || string.IsNullOrEmpty(proof.ProofHash))
                return false;
            if (!ConsensusRequestAuth.PublicKeyMatchesAddress(proof.PublicKey, proof.Address))
                return false;
            var (vrf, hash) = ComputeVrf(proof.PublicKey, proof.BlockHeight, proof.PreviousBlockHash);
            return vrf == proof.VRFNumber && hash == proof.ProofHash;
        }

        /// <summary>
        /// VX-05: the check every proof arriving from the network must pass before it can influence a
        /// round. A wire proof is accepted only if this node could have generated the same proof itself:
        /// content binding (VerifyProofBinding), bound to the round being decided (next height, current
        /// parent hash), and for an address that is chain-eligible to produce (validator balance in the
        /// state trie, not blocklisted). The proof's IPAddress is replaced by the address's registered IP
        /// when known — it is not covered by the VRF, so a relayed copy could otherwise point the round at
        /// an attacker host. Registry trust is deliberately NOT required: casters' registry views diverge,
        /// and rejecting peers' winner proofs on local view would stall rounds.
        /// </summary>
        public static bool ValidateIncomingProof(Proof proof, long expectedHeight, string expectedPrevHash, out string reason)
        {
            reason = "";
            if (!VerifyProofBinding(proof)) { reason = "binding"; return false; }
            if (proof.BlockHeight != expectedHeight) { reason = "height"; return false; }
            if (!string.Equals(proof.PreviousBlockHash, expectedPrevHash, StringComparison.OrdinalIgnoreCase)) { reason = "prevhash"; return false; }
            var ineligible = ProducerIneligibility(proof.Address, expectedHeight);
            if (ineligible != null) { reason = ineligible; return false; }

            if (Globals.NetworkValidators.TryGetValue(proof.Address, out var nv) && !string.IsNullOrEmpty(nv.IPAddress))
                proof.IPAddress = nv.IPAddress.Replace("::ffff:", "");
            else
            {
                var caster = Globals.BlockCasters.FirstOrDefault(c => c.ValidatorAddress == proof.Address && !string.IsNullOrEmpty(c.PeerIP));
                if (caster != null)
                    proof.IPAddress = caster.PeerIP.Replace("::ffff:", "");
            }
            return true;
        }

        /// <summary>Producers whose block at a height was refused for a fault in its own contents: address → that height.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _refusedBlockProducers = new(StringComparer.Ordinal);
        private static int _refusedBlockProducersLoaded;

        /// <summary>Where the exclusions are kept, so a caster restarted at the height still holds them.</summary>
        public const string RefusedBlockProducersCollection = "rsrv_refused_block_producers";

        public sealed class RefusedBlockProducerRow
        {
            [LiteDB.BsonId] public string Address { get; set; } = "";
            public long Height { get; set; }
        }

        /// <summary>
        /// The producer of a block refused at <paramref name="height"/> for a transaction in it gets no proof at that height:
        /// left in, it is elected again every round there with the same block, and the chain does not advance. Its
        /// proofs at other heights are unaffected. Kept on disk too: a caster restarted at that height that let the
        /// producer back in would send a winning proof the other casters refuse.
        /// </summary>
        public static void ExcludeProducerAtHeight(string address, long height)
        {
            LoadRefusedBlockProducers();
            foreach (var stale in _refusedBlockProducers.Where(kv => kv.Value < height).Select(kv => kv.Key).ToList())
                _refusedBlockProducers.TryRemove(stale, out _);
            _refusedBlockProducers[address] = height;
            try
            {
                var col = DbContext.DB_Config.GetCollection<RefusedBlockProducerRow>(RefusedBlockProducersCollection);
                col.DeleteMany(x => x.Height < height);
                col.Upsert(new RefusedBlockProducerRow { Address = address, Height = height });
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Could not keep the refused-block exclusion of {address}: {ex.Message}", "ProofUtility.ExcludeProducerAtHeight"); }
            ClearProofGenerationCache();
        }

        private static readonly object RefusedBlockProducersLoadLock = new();

        /// <summary>
        /// The exclusions kept on disk, read once after a start. A caller that arrives while they are being read waits
        /// for them, so no eligibility answer is given from a half-read set.
        /// </summary>
        private static void LoadRefusedBlockProducers()
        {
            if (Volatile.Read(ref _refusedBlockProducersLoaded) == 1) return;
            lock (RefusedBlockProducersLoadLock)
            {
                if (_refusedBlockProducersLoaded == 1) return;
                try
                {
                    foreach (var row in DbContext.DB_Config.GetCollection<RefusedBlockProducerRow>(RefusedBlockProducersCollection).FindAll())
                        _refusedBlockProducers.TryAdd(row.Address, row.Height);
                    Volatile.Write(ref _refusedBlockProducersLoaded, 1); // only once they are all in
                }
                catch (Exception) { } // read again on the next call
            }
        }

        /// <summary>Test hook: forget the in-memory exclusions, as a restart does.</summary>
        internal static void ForgetRefusedBlockProducersInMemory()
        {
            lock (RefusedBlockProducersLoadLock)
            {
                _refusedBlockProducers.Clear();
                Volatile.Write(ref _refusedBlockProducersLoaded, 0);
            }
        }

        internal static bool ProducedARefusedBlockAt(string? address, long height)
        {
            if (string.IsNullOrEmpty(address)) return false;
            LoadRefusedBlockProducers();
            return _refusedBlockProducers.TryGetValue(address, out var h) && h == height;
        }

        /// <summary>
        /// VX-05 (follow-up): the one eligibility rule for a block producer's proof - not on the ABL, and holding the
        /// validator balance in committed state. Proofs this node generates (snapshot path) and proofs it receives must use
        /// the same rule: a snapshot validator that moved its coins out was elected locally on every caster but refused
        /// from every other, so the round sat under quorum at each height where it had the lowest VRF.
        /// From VrfSeedHeight a producer at <paramref name="height"/> must also be registered before its epoch's anchor
        /// (<see cref="VrfSeed.Ineligibility"/>). Returns null when eligible, else the reason ("abl", "not-eligible" or "vrf-epoch").
        /// </summary>
        public static string? ProducerIneligibility(string? address, long? height = null)
        {
            if (string.IsNullOrEmpty(address)) return "not-eligible";
            if (Globals.ABL.Exists(x => x == address)) return "abl";
            if (height is { } at && ProducedARefusedBlockAt(address, at)) return "refused-block-at-height";
            var state = StateData.GetSpecificAccountStateTrei(address);
            if (state == null || state.Balance < ValidatorService.ValidatorRequiredAmount()) return "not-eligible";
            return height is { } h ? VrfSeed.Ineligibility(address, h) : null;
        }

        /// <summary>
        /// Keeps a proof a peer sent for the next round, on a caster only. The proofs kept are read and cleared by the
        /// casting loop alone, so on a validator that is not a caster every one a peer sent stayed for good.
        /// </summary>
        public static bool KeepIncomingProof(Proof? proof) =>
            proof != null && Globals.IsBlockCaster && ValidateIncomingProofForNextRound(proof, out _) && KeepValidatedProof(proof);

        /// <summary>Keeps a proof already validated for the next round, on a caster only.</summary>
        public static bool KeepValidatedProof(Proof proof)
        {
            if (!Globals.IsBlockCaster) return false;
            Globals.Proofs.Add(proof);
            return true;
        }

        /// <summary>Round-bound validation against the local tip (next height, current hash).</summary>
        public static bool ValidateIncomingProofForNextRound(Proof proof, out string reason)
        {
            var tip = Globals.LastBlock;
            return ValidateIncomingProof(proof, tip.Height + 1, tip.Hash, out reason);
        }

        public static async Task<bool> VerifyProofAsync(string publicKey, long blockHeight, string prevBlockHash, string proofHash)
        {
            try
            {
                uint vrfNum = 0;
                var proof = "";
                // Random seed; from VrfSeedHeight the epoch seed stands for the parent's hash (VrfSeed).
                var third = VrfSeed.ThirdInput(blockHeight, prevBlockHash);
                if (third == null)
                    return false;
                string seed = publicKey + blockHeight.ToString() + third;
                //if (Globals.BlockHashes.Count >= 35)
                //{
                //    var height = blockHeight - 7;
                //    seed = seed + Globals.BlockHashes[height].ToString();
                //}

                // Convert the combined input to bytes (using UTF-8 encoding)
                byte[] combinedBytes = Encoding.UTF8.GetBytes(seed);

                // Calculate a hash using SHA256
                using (SHA256 sha256 = SHA256.Create())
                {
                    byte[] hashBytes = sha256.ComputeHash(combinedBytes);

                    //Produces non-negative by shifting and masking 
                    int randomBytesAsInt = BitConverter.ToInt32(hashBytes, 0);
                    uint nonNegativeRandomNumber = (uint)(randomBytesAsInt & 0x7FFFFFFF);

                    vrfNum = nonNegativeRandomNumber;
                    proof = ProofUtility.CalculateSHA256Hash(seed + vrfNum.ToString());

                    if (proof == proofHash)
                        return true;
                }

                return false;
            }
            catch { return false; }

        }

        public static bool VerifyProof(string publicKey, long blockHeight, string prevBlockHash, string proofHash)
        {
            try { return ComputeVrf(publicKey, blockHeight, prevBlockHash).ProofHash == proofHash; }
            catch { return false; }
        }

        /// <summary>
        /// HEIGHT-GATE: Checks a remote validator's block height via the GetBlockHeight HTTP endpoint.
        /// Returns the peer's reported height, or -1 on failure. Caches the result on the
        /// NetworkValidator entry so subsequent calls within HEIGHT_CACHE_TTL_SECONDS don't
        /// make redundant HTTP calls.
        /// </summary>
        public static async Task<long> CheckValidatorHeightAsync(string validatorAddress, string cleanIP)
            => (await CheckValidatorHeightDetailedAsync(validatorAddress, cleanIP)).height;

        /// <summary>
        /// Same as <see cref="CheckValidatorHeightAsync"/> but also reports whether the value came
        /// from the cache, and can bypass the cache. The gate uses this to re-query live before
        /// rejecting a candidate on a cached height that may be several blocks stale.
        /// </summary>
        public static async Task<(long height, bool fromCache)> CheckValidatorHeightDetailedAsync(string validatorAddress, string cleanIP, bool forceRefresh = false, CancellationToken ct = default)
        {
            // Check cache first
            var now = TimeUtil.GetTime();
            if (!forceRefresh
                && Globals.NetworkValidators.TryGetValue(validatorAddress, out var nv)
                && nv.LastHeightCheckTime > 0
                && (now - nv.LastHeightCheckTime) < HEIGHT_CACHE_TTL_SECONDS
                && nv.LastKnownHeight > 0)
            {
                return (nv.LastKnownHeight, true);
            }

            try
            {
                var hgTimeout = IsStalling ? 1500 : 2000;
                var heightUri = $"http://{cleanIP}:{Globals.ValAPIPort}/valapi/validator/GetBlockHeight";
                // A short answer within the timeout, body included; a longer one is not read further and counts as no answer.
                var heightStr = await NodeHttp.GetForShortReplyAsync(heightUri, ct, TimeSpan.FromMilliseconds(hgTimeout));

                if (heightStr != null)
                {
                    if (long.TryParse(heightStr.Trim(), out var peerHeight) && peerHeight > 0 && !ct.IsCancellationRequested)
                    {
                        // Cache on the NetworkValidator entry
                        if (Globals.NetworkValidators.TryGetValue(validatorAddress, out var nvUpdate))
                        {
                            nvUpdate.LastKnownHeight = peerHeight;
                            nvUpdate.LastHeightCheckTime = now;
                        }
                        return (peerHeight, false);
                    }
                }
            }
            catch
            {
                // Timeout or network error — can't determine height
            }

            return (-1, false);
        }

        /// <summary>
        /// HEIGHT-GATE: Checks whether a validator is close enough to chain tip to produce blocks.
        /// Returns true if at height or within HEIGHT_GATE_MAX_BEHIND blocks of chain tip.
        /// Returns true (pass) if height cannot be determined (fail-open to not break consensus
        /// for validators that don't have the endpoint yet).
        /// </summary>
        public static async Task<bool> IsValidatorAtHeight(string validatorAddress, string cleanIP, long chainTip, CancellationToken ct = default)
        {
            var (peerHeight, fromCache) = await CheckValidatorHeightDetailedAsync(validatorAddress, cleanIP, ct: ct);
            if (peerHeight < 0)
            {
                // Can't determine height — fail open so we don't break consensus for older nodes
                // that may not have the GetBlockHeight endpoint.
                CasterLogUtility.Log(
                    $"HeightGate: {validatorAddress} at {cleanIP} — height check unavailable (fail-open).",
                    "HEIGHTGATE");
                return true;
            }

            var behind = chainTip - peerHeight;
            if (!IsWithinHeightGate(chainTip, peerHeight) && fromCache)
            {
                // The cached height can be up to HEIGHT_CACHE_TTL_SECONDS (several blocks) old.
                // Re-query live once before rejecting so a healthy validator is not skipped on
                // stale data; only a confirmed lag rejects.
                var (liveHeight, _) = await CheckValidatorHeightDetailedAsync(validatorAddress, cleanIP, forceRefresh: true, ct: ct);
                if (liveHeight >= 0)
                {
                    CasterLogUtility.Log(
                        $"HeightGate: cached height {peerHeight} for {validatorAddress} looked behind tip {chainTip}; live recheck says {liveHeight}.",
                        "HEIGHTGATE");
                    peerHeight = liveHeight;
                    behind = chainTip - peerHeight;
                }
            }

            if (!IsWithinHeightGate(chainTip, peerHeight))
            {
                CasterLogUtility.Log(
                    $"HeightGate: REJECT {validatorAddress} at {cleanIP} — peerHeight={peerHeight} chainTip={chainTip} behind={behind} (max={HEIGHT_GATE_MAX_BEHIND}). Validator still syncing.",
                    "HEIGHTGATE");
                return false;
            }

            CasterLogUtility.Log(
                $"HeightGate: PASS {validatorAddress} at {cleanIP} — peerHeight={peerHeight} chainTip={chainTip} behind={behind}.",
                "HEIGHTGATE");
            return true;
        }

        /// <summary>The block a candidate served when it was checked this round: its producer and the block.</summary>
        private static (string Producer, Block Block)? _verifiedDraft;

        /// <summary>
        /// Whether the candidate can produce the next block, and the block it serves. The check ends with the same request,
        /// timeouts and checks the block fetch uses (<see cref="VerifyValAvailability"/>): a candidate that answered the
        /// check but served no block, or a block that is not its own hash or not its whole copy, passed the check, was
        /// elected, and was waited on for the whole fetch. The block is kept for the round, so the fetch takes it from here.
        /// With <paramref name="budgetMs"/> the check takes no longer than that.
        /// </summary>
        public static async Task<(bool, Block?)> VerifyWinnerAvailability(Proof winningProof, long nextBlock, int budgetMs = 0)
        {
            // The budget cancels the check itself: once it is spent no request is left running, and nothing the check
            // changes (a fail count, the proof cache, a cached height, a served block) is changed after it.
            using var budget = budgetMs > 0 ? new CancellationTokenSource(budgetMs) : null;
            var ct = budget?.Token ?? CancellationToken.None;
            _notTakenOnThisNodesAccount = null; // what an earlier check found says nothing about this one
            var result = await VerifyWinnerAvailabilityAtProducer(winningProof, nextBlock, ct);
            if (!result.Item1 && ct.IsCancellationRequested)
                CasterLogUtility.Log($"VERIFY: candidate {winningProof.Address} did not serve a block for {nextBlock} within {budgetMs}ms — candidate skipped.", "VERIFY");
            if (result.Item1 && result.Item2 != null)
                _verifiedDraft = (winningProof.Address, result.Item2);
            else if (_verifiedDraft is { } kept && kept.Producer == winningProof.Address)
                _verifiedDraft = null;
            return result;
        }

        /// <summary>
        /// The block <paramref name="producer"/> served when it was checked for <paramref name="height"/>, while that height
        /// is still the next one on this node's tip; otherwise null.
        /// </summary>
        public static Block? VerifiedDraftOf(string? producer, long height)
        {
            var tip = Globals.LastBlock;
            return _verifiedDraft is { } kept && kept.Producer == producer && kept.Block.Height == height
                && tip != null && tip.Height + 1 == height && kept.Block.PrevHash == tip.Hash ? kept.Block : null;
        }

        private static async Task<(bool, Block?)> VerifyWinnerAvailabilityAtProducer(Proof winningProof, long nextBlock, CancellationToken ct)
        {
            try
            {
                //skip call because current winner is our node (unless it cannot verify private-tx proofs yet, or is on
                //probation: the other casters pass it over then, and this one would vote for another winner than theirs).
                if (winningProof.Address == Globals.ValidatorAddress)
                {
                    return (Globals.ProofVerifierReady
                        && !(BlockValidatorService.GetProbationStatus().Active && PassedOverOnProbation(winningProof.Address)), null);
                }

                var cleanIP = winningProof.IPAddress.Replace("::ffff:", "");

                // FIX B: Version gate — reject validators on outdated versions.
                // Old nodes won't have the GetWalletVersion endpoint → 404 → rejected.
                // OPTIMIZATION: Skip the HTTP version gate if the winner is already a known
                // BlockCaster with a validated WalletVersion. GenerateCasterProofs already
                // filters by IsMajorVersionCurrent, so reaching here means the version was
                // already confirmed. This saves ~200ms per round.
                var skipVersionGate = Globals.BlockCasters.Any(c =>
                    c.ValidatorAddress == winningProof.Address &&
                    !string.IsNullOrEmpty(c.WalletVersion) &&
                    IsMajorVersionCurrent(c.WalletVersion));

                // FIX: Also skip VersionGate for recently-seen NetworkValidators (seen within 120s).
                // These validators just passed discovery checks recently and the HTTP call is
                // redundant — avoids timeout-induced exclusion for nodes under transient load.
                if (!skipVersionGate)
                {
                    var now = TimeUtil.GetTime();
                    skipVersionGate = Globals.NetworkValidators.TryGetValue(winningProof.Address, out var nvRecent)
                        && nvRecent.CheckFailCount <= 3
                        && nvRecent.LastSeen > 0
                        && (now - nvRecent.LastSeen) < 120;
                    if (skipVersionGate)
                        CasterLogUtility.Log($"VersionGate: Skipping for {winningProof.Address} — recently seen ({now - nvRecent!.LastSeen}s ago).", "VERSIONGATE");
                }

                if (skipVersionGate)
                {
                    // Version already confirmed by GenerateCasterProofs or recent liveness — skip HTTP call
                }
                else try
                {
                    var versionUri = $"http://{cleanIP}:{Globals.ValAPIPort}/valapi/validator/GetWalletVersion";
                    // STALL-HEAL: Use shorter timeout during stall conditions (1.5s vs 3s)
                    // to cycle through offline validators faster.
                    var vgTimeout = IsStalling ? 1500 : 3000;
                    // A short answer within the timeout, body included; a longer one is not read further.
                    var peerVersion = await NodeHttp.GetForShortReplyAsync(versionUri, ct, TimeSpan.FromMilliseconds(vgTimeout));
                    if (ct.IsCancellationRequested)
                        return (false, null);
                    if (peerVersion == null)
                    {
                        CasterLogUtility.Log($"VersionGate: Winner {winningProof.Address} at {cleanIP} — GetWalletVersion gave no short successful answer. Rejecting.", "VERSIONGATE");
                        // FIX: Hard-set CheckFailCount=4 for definitive HTTP failures (404, 500, etc.)
                        // These indicate a genuine version mismatch, not a transient issue.
                        if (Globals.NetworkValidators.TryGetValue(winningProof.Address, out var nvFail1))
                            nvFail1.CheckFailCount = 4;
                        // STALL-HEAL: Clear proof cache so this validator is immediately excluded from next round
                        ClearProofGenerationCache();
                        return (false, null);
                    }
                    if (string.IsNullOrEmpty(peerVersion) || !IsMajorVersionCurrent(peerVersion))
                    {
                        CasterLogUtility.Log($"VersionGate: Winner {winningProof.Address} at {cleanIP} reports version '{peerVersion}' — outdated (need major >= {Globals.MajorVer}). Rejecting.", "VERSIONGATE");
                        if (Globals.NetworkValidators.TryGetValue(winningProof.Address, out var nvFail2))
                            nvFail2.CheckFailCount = 4;
                        // STALL-HEAL: Clear proof cache so this validator is immediately excluded from next round
                        ClearProofGenerationCache();
                        return (false, null);
                    }
                }
                catch (Exception vex)
                {
                    if (ct.IsCancellationRequested)
                        return (false, null); // the budget ran out: not the candidate's failure to count
                    var isTimeout = vex is TimeoutException || vex is TaskCanceledException || vex is OperationCanceledException;
                    CasterLogUtility.Log($"VersionGate: Winner {winningProof.Address} at {cleanIP} — version check failed: {vex.Message}. Rejecting (timeout={isTimeout}).", "VERSIONGATE");
                    if (Globals.NetworkValidators.TryGetValue(winningProof.Address, out var nvFail3))
                    {
                        if (isTimeout && !IsStalling)
                        {
                            // Normal mode: Gradual increment — allows 3 timeouts before exclusion from proof generation
                            nvFail3.CheckFailCount = Math.Min(nvFail3.CheckFailCount + 1, 4);
                            CasterLogUtility.Log($"VersionGate: {winningProof.Address} CheckFailCount incremented to {nvFail3.CheckFailCount}/4.", "VERSIONGATE");
                        }
                        else
                        {
                            // STALL-HEAL: During stall, set CheckFailCount=4 immediately on ANY timeout.
                            // No point being gentle when the network is already stuck — every 3s timeout
                            // compounds the stall. Also handles definitive failures (DNS, connection refused).
                            nvFail3.CheckFailCount = 4;
                            if (isTimeout)
                                CasterLogUtility.Log($"VersionGate: {winningProof.Address} STALL-HEAL: CheckFailCount set to 4 immediately (stalling={IsStalling}).", "VERSIONGATE");
                        }
                    }
                    // STALL-HEAL: Clear proof cache so this validator is immediately excluded from next round
                    ClearProofGenerationCache();
                    return (false, null);
                }

                // HEIGHT-GATE: After version gate passes, check the validator's block height.
                // A validator running the right version but still syncing (far behind chain tip)
                // will pass the version gate but fail to produce blocks, wasting ~10s per round
                // on block fetch retries. This gate catches that case early.
                // NOTE: This is NOT skipped by the "recently seen" optimization — a validator
                // can be recently seen (version OK) but still syncing. The height check uses
                // its own cache (HEIGHT_CACHE_TTL_SECONDS) to avoid excessive HTTP calls.
                {
                    var chainTip = Globals.LastBlock.Height;
                    var heightOk = await IsValidatorAtHeight(winningProof.Address, cleanIP, chainTip, ct);
                    if (ct.IsCancellationRequested)
                        return (false, null);
                    if (!heightOk)
                    {
                        // Validator is still syncing — exclude from future proof rounds
                        if (Globals.NetworkValidators.TryGetValue(winningProof.Address, out var nvHeightFail))
                        {
                            nvHeightFail.CheckFailCount = 4;
                        }
                        ClearProofGenerationCache();
                        return (false, null);
                    }
                }

                // Wave 5 PRODUCER-READY GATE: a validator mid-recovery (fork recovery/reorg,
                // snapshot restore, resync, state probation) advertises ProducerReady=false —
                // skip it instead of wasting a round on a winner that can't produce. State-driven:
                // clears itself when its recovery completes. A 404 (pre-Wave-5 node) is treated
                // as ready; only an explicit "false" rejects.
                try
                {
                    var prUri = $"http://{cleanIP}:{Globals.ValAPIPort}/valapi/validator/ProducerReady?probation=true";
                    // A short answer within the timeout, body included; a longer one is not read further and counts as no answer.
                    var prBody = (await NodeHttp.GetForShortReplyAsync(prUri, ct, TimeSpan.FromMilliseconds(1500)))?.Trim().Trim('"').ToLowerInvariant();
                    if (prBody == "false" && !ct.IsCancellationRequested)
                    {
                        CasterLogUtility.Log($"ProducerReadyGate: Winner {winningProof.Address} at {cleanIP} reports NOT READY (recovering). Skipping this round.", "PRODUCER-READY");
                        ClearProofGenerationCache();
                        return (false, null);
                    }
                    if (prBody == OnProbationAnswer && !ct.IsCancellationRequested && PassedOverOnProbation(winningProof.Address))
                        return (false, null);
                }
                catch { /* unreachable/legacy — fall through to the block-fetch check */ }

                // The block itself, fetched as the block fetch fetches it: a candidate passes only by serving it.
                // Every refusal is logged there (BlockFetch reason), so a split vote stays explainable from the log.
                var served = await VerifyValAvailability(cleanIP, winningProof.Address, nextBlock, ct);
                return served.Item2 is { } draft && PassedOverForAnExit(winningProof.Address, draft) ? (false, null) : served;
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"[VERIFY] VerifyWinnerAvailability failed for {winningProof.Address}: {ex.Message}", "CONSENSUS");
            }

            return (false, null);
        }

        /// <summary>What a node held back by its state probation alone answers a caster that asks whether it is ready.</summary>
        public const string OnProbationAnswer = "probation";

        /// <summary>
        /// How many candidates on state probation a round passes over. Probation ends after so many blocks, so there must be
        /// blocks while it runs. A node or two on probation are left out. When one fault put many on it, leaving out each of
        /// them would cost every round the time to ask them all, and leave no candidate in the end.
        /// </summary>
        internal const int MaxPassedOverOnProbation = 2;

        /// <summary>
        /// How many candidates a round passes over for a bridge exit in their draft (<see cref="Bitcoin.FROST.SignedRequestCarry.DraftRefusal"/>), beside those on
        /// probation. Each costs the round one check, and all its checks share one window: where more nodes know nothing of the exit held here, the next draft is taken.
        /// </summary>
        internal const int MaxPassedOverForAnExit = 4;

        /// <summary>
        /// In how many rounds of a height candidates are passed over for an exit. Casters hold different exits: where as many vote for such a producer as for another, no round of
        /// theirs agrees, and each takes seconds. After this many the ones that hold it go along.
        /// </summary>
        internal const int RoundsPassingOverForAnExit = 2;

        /// <summary>The candidates this round passed over for their probation or for an exit in their draft, those of them for an exit, and whether they are taken now that no other is left.</summary>
        private static readonly HashSet<string> _passedOver = new(StringComparer.Ordinal);
        private static readonly HashSet<string> _passedOverForAnExit = new(StringComparer.Ordinal);
        private static bool _passedOverAreTaken;
        /// <summary>The tip the last search was made on, and how many there were on it.</summary>
        private static (string? Tip, int Searches) _searched;

        /// <summary>A round starts to look for a producer: nothing is passed over yet. Rounds do not add up, so casters that saw different candidates in one agree again in the next.</summary>
        internal static void StartOfSearch()
        {
            _passedOver.Clear();
            _passedOverForAnExit.Clear();
            _passedOverAreTaken = false;
            var tip = Globals.LastBlock?.Hash;
            _searched = (tip, _searched.Tip == tip ? _searched.Searches + 1 : 1);
        }

        /// <summary>
        /// Whether a candidate that is on state probation, and could produce but for that, is passed over. The first
        /// <see cref="MaxPassedOverOnProbation"/> of a round are; the next one is taken.
        /// </summary>
        private static bool PassedOverOnProbation(string producer)
        {
            var passedOver = !_passedOverAreTaken && _passedOver.Count - _passedOverForAnExit.Count < MaxPassedOverOnProbation && _passedOver.Add(producer);
            CasterLogUtility.Log($"ProducerReadyGate: {producer} is on state probation: {(passedOver ? "passed over this round" : "taken, too many are to leave them all out")}.", "PRODUCER-READY");
            return passedOver;
        }

        /// <summary>
        /// Whether a candidate is passed over for a bridge exit its draft carries, which this node takes into no block of its own. The first
        /// <see cref="MaxPassedOverForAnExit"/> of a round are, in a height's first <see cref="RoundsPassingOverForAnExit"/> rounds; the next one is taken.
        /// </summary>
        private static bool PassedOverForAnExit(string producer, Block draft)
        {
            if (_passedOverAreTaken || _passedOverForAnExit.Count >= MaxPassedOverForAnExit || _searched.Searches > RoundsPassingOverForAnExit
                || Bitcoin.FROST.SignedRequestCarry.DraftRefusal(draft) is not { } why || !_passedOver.Add(producer)) return false;
            _passedOverForAnExit.Add(producer);
            CasterLogUtility.Log($"BlockFetch reason: {producer} is passed over this round for its draft: {why}", "BLOCKFETCH");
            return true;
        }

        /// <summary>Whether this round passed <paramref name="producer"/> over for its probation or for an exit in its draft. It answered, so that is no failure to count against it.</summary>
        internal static bool WasPassedOver(string? producer) => producer != null && !_passedOverAreTaken && _passedOver.Contains(producer);

        /// <summary>
        /// The other casters' candidates this one may vote for: not a producer it passed over this round for an exit in its draft. They name that producer until their own search is over,
        /// and those that know nothing of the exit after it, so by their count this caster would vote for it after all. All of them when no other is left.
        /// </summary>
        internal static List<Proof> WithoutPassedOverForAnExit(List<Proof> candidates)
        {
            if (_passedOverAreTaken || _passedOverForAnExit.Count == 0) return candidates;
            var others = candidates.Where(p => p?.Address == null || !_passedOverForAnExit.Contains(p.Address)).ToList();
            return others.Count > 0 ? others : candidates;
        }

        /// <summary>No other candidate is left: the ones passed over, which are taken from now on. Empty when there are none, or when they were taken already.</summary>
        internal static IReadOnlyCollection<string> TakeThePassedOver()
        {
            if (_passedOverAreTaken) return Array.Empty<string>();
            _passedOverAreTaken = true;
            return _passedOver;
        }

        /// <summary>
        /// Whether a block is the one its producer signed: its hash is what its fields give, and its transactions are the ones
        /// its merkle root names. The producer signs the hash, which covers the root, not the transactions, so a copy passed on
        /// with transactions removed or swapped is still its own hash.
        /// </summary>
        internal static bool IsWholeCopy(Block? block, out string why)
        {
            why = "";
            if (block == null) { why = "is missing"; return false; }
            if (block.GetBlockHash() != block.Hash) { why = "is not its own hash"; return false; }
            if (block.Transactions == null || block.MerkleRootOf() != block.MerkleRoot) { why = "does not carry the transactions its merkle root names"; return false; }
            return true;
        }

        /// <summary>
        /// Why a block fetched for a round is not taken, or null. Each of these this node's validation refuses whatever the
        /// block's transactions say, and validation keeps none of them against the producer. A block that fails one counts
        /// as not served to this node, so the round elects the next producer:
        /// the number of transactions it states is the number it carries (the count is under the hash its producer signs);
        /// its producer's signature over its hash holds (the signature is outside the hash, so a copy passed on can lose it
        /// and stay the same block: that is seen on the copy fetched, and blames nobody);
        /// from the height attestations name their chain, it is one the signing guard signs for what it carries;
        /// it names a block before it (no block's hash is "0");
        /// the other casters can read it when this one offers it (HeldClaimResolver.CanBeOffered);
        /// it follows this node's tip, and it is not stamped ahead of this node's clock. These two depend on this node
        /// (<paramref name="dependsOnThisNode"/>), so they say nothing about the producer.
        /// </summary>
        internal static string? FetchedBlockRefusal(Block block, out bool dependsOnThisNode)
        {
            dependsOnThisNode = false;
            if (block.Transactions == null || block.NumOfTx != block.Transactions.Count)
                return "states another number of transactions than it carries";
            if (!SignatureService.VerifySignature(block.Validator, block.Hash, block.ValidatorSignature))
                return "is not signed by its producer";
            // From the height attestations name their chain, a caster signs only a block whose time its hash binds
            // (AttestationGuard.TimeIsBound, the signing guard's own check): no caster would sign any other, whatever it carries.
            if (ConsensusMessageFormatter.NamesTheChainAt(block.Height) && !AttestationGuard.TimeIsBound(block))
                return "is not one a caster signs: its time is not bound by its hash";
            if (block.PrevHash == "0")
                return "names no block before it";
            if (!HeldClaimResolver.CanBeOffered(block))
                return "the other casters could not read when this one offers it";
            dependsOnThisNode = true;
            var tip = Globals.LastBlock;
            if (tip != null && tip.Height + 1 == block.Height && block.PrevHash != tip.Hash)
                return "does not follow this node's tip";
            if (BlockValidatorService.IsAheadOfClock(block.Timestamp, TimeUtil.GetTime()))
                return "is stamped ahead of this node's clock";
            dependsOnThisNode = false;
            return null;
        }

        /// <summary>
        /// An election record is outside the block's hash, and a producer's draft carries none: a caster puts the election it
        /// holds on the block it certifies (VreeElection.AttachRecord), and only where the block has none. A copy got from
        /// another caster keeps the record it carries only when the record is valid for the block here and the block's
        /// certificate holds under it, as on a block that caster committed. Any other is taken off, so the block is
        /// certified and judged under the election this node holds.
        /// </summary>
        internal static void KeepOnlyACertifiedRecord(Block block)
        {
            if (block.MembershipRecord == null) return;
            try
            {
                if (VreeElection.JudgeCarried(block) == VreeElection.CarriedVerdict.Valid && ConsensusCertificateVerifier.HasValidCertificate(block))
                    return;
            }
            catch (Exception) { } // a record or certificate that cannot be read does not hold
            block.MembershipRecord = null;
        }

        /// <summary>The producer whose block the last fetch did not take for this node's tip, clock or records, and the height asked for.</summary>
        private static (string Producer, long Height)? _notTakenOnThisNodesAccount;

        /// <summary>
        /// Whether the block <paramref name="producer"/> last served for <paramref name="height"/> was not taken because of
        /// this node's tip, its clock or the membership records it holds. Such a fetch is no failure of the producer's: it is
        /// not counted against its reachability.
        /// </summary>
        internal static bool NotTakenOnThisNodesAccount(string? producer, long height) =>
            _notTakenOnThisNodesAccount is { } last && last.Producer == producer && last.Height == height;

        /// <summary>
        /// The copy of each recent block its producer served this node itself (fetched from the producer, or crafted here):
        /// hash → (height, fingerprint of the copy). Only a refusal of that exact copy is the producer's fault; a copy that came
        /// through anyone else may have been changed where the producer's signature does not reach.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Height, string Fingerprint)> _servedByProducer = new(StringComparer.Ordinal);
        private const long ServedByProducerKeptBlocks = 100;

        /// <summary>
        /// What a copy carries that makes it the block it is: its hash and root, every field the block hash is made from
        /// (written each as a separate value, so text cannot move between fields as it can in the hash's own preimage, nor
        /// between the signature entries of a carried membership run), and for each transaction the fields its own hash and
        /// signature are made from. Fields a node fills in while it validates (a transaction's height, its rating)
        /// are left out, so the copy reads the same before and after validation. Amounts are taken as they are spelled
        /// (0.00001 is not 0.000010): a transaction's hash covers the spelling, so a re-spelled amount is another copy.
        /// </summary>
        internal static string CopyFingerprint(Block block)
        {
            static string Value(decimal amount) => amount.ToString(System.Globalization.CultureInfo.InvariantCulture); // keeps its scale
            var text = new StringBuilder(JsonConvert.SerializeObject(new[] { block.Hash, block.MerkleRoot }));
            text.Append(JsonConvert.SerializeObject(new object?[]
            {
                block.Version, block.PrevHash, block.Timestamp, block.Validator, block.TotalValidators, block.ValidatorAnswer, block.ChainRefId,
                block.VrfProof, block.VrfMix,
            }));
            // Each carried membership record whole, its body too: the block hash covers a record's sequence, hash and
            // signatures only, and the contents check judges its body, so a copy with another body under the same hash is
            // another copy. Below the membership chain height a run is no part of the block (its hash does not cover one
            // and validation takes it off), so a copy is the same copy with or without one.
            text.Append(JsonConvert.SerializeObject(block.Height >= Globals.MembershipChainHeight ? block.MembershipRun : null));
            foreach (var t in block.Transactions ?? new List<Transaction>())
                text.Append(JsonConvert.SerializeObject(new object?[]
                {
                    t.Hash, t.Timestamp, t.FromAddress, t.ToAddress, Value(t.Amount), Value(t.Fee), t.Nonce, (int)t.TransactionType, t.Data, t.UnlockTime, t.Signature,
                }));
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
        }

        internal static void NoteServedByProducer(Block? block)
        {
            if (block == null || string.IsNullOrEmpty(block.Hash)) return;
            _servedByProducer[block.Hash] = (block.Height, CopyFingerprint(block));
            foreach (var stale in _servedByProducer.Where(kv => kv.Value.Height < block.Height - ServedByProducerKeptBlocks).Select(kv => kv.Key).ToList())
                _servedByProducer.TryRemove(stale, out _);
        }

        /// <summary>Whether the copy whose fingerprint (<see cref="CopyFingerprint"/>) is <paramref name="fingerprint"/> is the one its producer served this node.</summary>
        internal static bool WasServedByItsProducer(string? hash, long height, string? fingerprint) =>
            !string.IsNullOrEmpty(hash) && !string.IsNullOrEmpty(fingerprint) && _servedByProducer.TryGetValue(hash, out var served)
            && served.Height == height && served.Fingerprint == fingerprint;

        /// <summary>Whether <paramref name="block"/> is, byte for byte in what it carries, the copy its producer served this node.</summary>
        internal static bool WasServedByItsProducer(Block? block) =>
            block != null && !string.IsNullOrEmpty(block.Hash) && _servedByProducer.TryGetValue(block.Hash, out var served)
            && served.Height == block.Height && served.Fingerprint == CopyFingerprint(block);

        /// <summary>
        /// Why a text a producer served as its block is not built into one, or null: it is held to the shape and the list
        /// bounds a block posted to this node's validator API is held to (<see cref="BoundedJson.ValidatorApi"/>).
        /// </summary>
        internal static string? ServedBlockRefusal(string blockJson) =>
            BoundedJson.Refusal(blockJson, BoundedJson.ValidatorApi, typeof(Block));

        public static async Task<(bool, Block?)> VerifyValAvailability(string ip, string winningAddress, long nextBlock, CancellationToken ct = default)
        {
            using (var client = Globals.HttpClientFactory.CreateClient())
            {
                try
                {
                    //skip call because current winner is our node (unless it cannot verify private-tx proofs yet).
                    if (winningAddress == Globals.ValidatorAddress)
                    {
                        if (!Globals.ProofVerifierReady) return (false, null);
                        NoteServedByProducer(Globals.NextValidatorBlock);
                        return (true, Globals.NextValidatorBlock);
                    }

                    if (ct.IsCancellationRequested)
                        return (false, null);
                    _notTakenOnThisNodesAccount = null; // set again below only by the block this fetch is served
                    var cleanIP = ip.Replace("::ffff:", "");

                    // FIX C: Version gate for block-crafting validators too.
                    // FETCH-REASON (Sep 2026): every false return below is logged — "returned no block"
                    // alone could not distinguish a timeout from a producer that has no block to serve.
                    try
                    {
                        var versionUri = $"http://{cleanIP}:{Globals.ValAPIPort}/valapi/validator/GetWalletVersion";
                        // A short answer within the timeout, body included; a longer one is not read further.
                        var peerVersion = await NodeHttp.GetForShortReplyAsync(versionUri, ct, TimeSpan.FromMilliseconds(1500));
                        if (peerVersion == null)
                        {
                            CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — GetWalletVersion gave no short successful answer.", "BLOCKFETCH");
                            return (false, null);
                        }
                        if (string.IsNullOrEmpty(peerVersion) || !IsMajorVersionCurrent(peerVersion))
                        {
                            CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — version '{peerVersion}' outdated.", "BLOCKFETCH");
                            return (false, null);
                        }
                    }
                    catch (Exception vex)
                    {
                        CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — version check failed: {vex.GetType().Name} {vex.Message}", "BLOCKFETCH");
                        return (false, null);
                    }

                    var uri = $"http://{cleanIP}:{Globals.ValAPIPort}/valapi/validator/VerifyBlock/{nextBlock}/aaa";
                    // One deadline for the answer, body included, and no more of it read than a block can be.
                    using var fetch = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    fetch.CancelAfter(2000);
                    // Read to its headers only, so the answer is given back on every way out of here.
                    HttpResponseMessage? response = null;
                    string? blockJson = null;
                    try
                    {
                        response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, fetch.Token);
                        if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                        {
                            response.Dispose();
                            await Task.Delay(125, fetch.Token);
                            response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, fetch.Token);
                        }
                        if (response != null && response.IsSuccessStatusCode)
                        {
                            blockJson = await VerifiedXCore.Services.CasterDiscoveryService.ReadBodyBoundedAsync(response.Content, NodeHttp.MaxBlockAnswerBytes, fetch.Token);
                            if (blockJson == null)
                            {
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} answered with more than a block can be.", "BLOCKFETCH");
                                response.Dispose();
                                return (false, null);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        response?.Dispose();
                        throw new TimeoutException("no answer within 2000ms");
                    }
                    catch
                    {
                        response?.Dispose();
                        throw;
                    }
                    using var answered = response;

                    if (response != null)
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            if (string.IsNullOrWhiteSpace(blockJson) || blockJson == "0")
                            {
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} returned HTTP 200 with an empty body (producer has no block staged for this height).", "BLOCKFETCH");
                                return (false, null);
                            }

                            // Judged as text before any of it is built: a block of entries that are no transactions is
                            // three bytes each as sent and an object each once built.
                            if (ServedBlockRefusal(blockJson) is { } refusal)
                            {
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} served a text that is no block: {refusal}.", "BLOCKFETCH");
                                return (false, null);
                            }

                            var block = JsonConvert.DeserializeObject<Block>(blockJson, JsonSecurityHelper.PeerObjectSettings);
                            BlockStaging.TrimCertificate(block);   // kept in the round and served on: only the fields its height reads

                            if (block == null)
                            {
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} body did not deserialize to a block ({blockJson.Length} chars).", "BLOCKFETCH");
                                return (false, null);
                            }
                            // The round registers this draft's hash as the approval: only a block that is exactly that hash, and whose
                            // transactions are the ones its merkle root names. A producer that serves anything else has served no block.
                            if (!IsWholeCopy(block, out var notWhole))
                            {
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} served a block that {notWhole}.", "BLOCKFETCH");
                                return (false, null);
                            }
                            // Nor has one that serves another producer's block, or a block of another height: a round's block is
                            // its elected producer's own for the height, and what is kept about a block is kept for the producer it names.
                            if (block.Validator != winningAddress || block.Height != nextBlock)
                            {
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} served a block of height {block.Height} by {block.Validator}.", "BLOCKFETCH");
                                return (false, null);
                            }
                            // Nor has one that serves a block this node refuses before it reads a transaction (FetchedBlockRefusal).
                            var notTaken = FetchedBlockRefusal(block, out var thisNodes);
                            _notTakenOnThisNodesAccount = thisNodes ? (winningAddress, nextBlock) : null;
                            if (notTaken != null)
                            {
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} served a block that {notTaken}.", "BLOCKFETCH");
                                return (false, null);
                            }

                            // Nor is the block that starts the membership chain taken with a run this caster does not certify
                            // (MembershipChain.ActivationSigningRefusal): that goes by the records this node holds, and its
                            // producer may hold others, so nothing is kept or counted against it.
                            if (MembershipChain.ActivationSigningRefusal(block) is { } notCertified)
                            {
                                _notTakenOnThisNodesAccount = (winningAddress, nextBlock);
                                CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} served a block this caster does not certify: {notCertified}.", "BLOCKFETCH");
                                return (false, null);
                            }
                            // A producer's draft carries no election record: the casters put on the one they hold.
                            block.MembershipRecord = null;

                            if (ct.IsCancellationRequested)
                                return (false, null); // served after the budget: not recorded as served
                            NoteServedByProducer(block);
                            return (true, block);
                        }
                        CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} returned HTTP {(int)response.StatusCode}.", "BLOCKFETCH");
                    }
                    else
                    {
                        CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {cleanIP} — VerifyBlock {nextBlock} gave no response.", "BLOCKFETCH");
                    }
                }
                catch (Exception ex)
                {
                    CasterLogUtility.Log($"BlockFetch reason: {winningAddress} at {ip} — VerifyBlock {nextBlock} threw {ex.GetType().Name}: {ex.Message}", "BLOCKFETCH");
                }
            }

            return (false, null);
        }

        public static async Task<Proof?> SortProofs(List<Proof> proofs, bool isWinnerList = false)
        {
            try
            {
                var processHeight = Globals.LastBlock.Height + 1;

                var validProofs = proofs.Where(p =>
                    p.BlockHeight == processHeight &&
                    p.PreviousBlockHash == Globals.LastBlock.Hash &&
                    p.VerifyProof() &&
                    !Globals.ABL.Exists(x => x == p.Address)
                ).ToList();

                // Sort deterministically by VRF number with tiebreaking
                return SelectWinnerByVrfOrdering(validProofs);

            }
            catch { return null; }
        }

        /// <summary>
        /// Deterministic VRF-based winner selection. Pure ordering function — does NOT
        /// re-verify proof signatures or filter by height/prev-hash. Callers (notably
        /// <see cref="SortProofs"/>) are responsible for pre-filtering. Exposed so unit
        /// tests can exercise the tiebreak logic without needing to mint cryptographically
        /// valid <see cref="Proof.ProofHash"/> values for synthetic test fixtures.
        ///
        /// Order: lowest VRFNumber, then lowest ProofHash (ordinal), then lowest Address (ordinal).
        /// Returns null when the input collection is empty.
        /// </summary>
        public static Proof? SelectWinnerByVrfOrdering(IEnumerable<Proof> validProofs)
        {
            if (validProofs == null) return null;
            return validProofs
                .OrderBy(x => x.VRFNumber)                                  // Closest to zero wins
                .ThenBy(x => x.ProofHash, StringComparer.Ordinal)           // Tiebreak by proof hash
                .ThenBy(x => x.Address, StringComparer.Ordinal)             // Final tiebreak by address
                .FirstOrDefault();
        }

        public static void AddFailedProducer(string address)
        {
            var currentTime = TimeUtil.GetMillisecondTime();
            Globals.FailedBlockProducers.AddOrUpdate(
                address,
                (addr) => (1, currentTime),
                (addr, existing) => (existing.failCount + 1, currentTime)
            );

            ConsoleWriterService.OutputVal($"\r\nAddress: {address} added to failed block producers. (Globals.FailedBlockProducers)");
        }

        public static void PruneFailedProducers()
        {
            var currentTime = TimeUtil.GetMillisecondTime();
            foreach (var val in Globals.FailedBlockProducers)
            {
                var timeSinceFailure = currentTime - val.Value.lastFailTime;

                // Remove from exclusion list if enough time has passed
                if (timeSinceFailure > Globals.BlockTime * 100) // Exclude for 100 block times
                {
                    Globals.FailedBlockProducers.TryRemove(val.Key, out _);
                }
            }
        }

        // Add method to check and clean failed producers
        private static bool IsProducerExcluded(string address)
        {
            if (Globals.FailedBlockProducers.TryGetValue(address, out var failureInfo))
            {
                var currentTime = TimeUtil.GetMillisecondTime();
                var timeSinceFailure = currentTime - failureInfo.lastFailTime;

                // Remove from exclusion list if enough time has passed
                if (timeSinceFailure > Globals.BlockTime * 100) // Exclude for 100 block times
                {
                    Globals.FailedBlockProducers.TryRemove(address, out _);
                    return false;
                }

                // Exclude if they've failed multiple times recently
                return failureInfo.failCount >= 2;
            }
            return false;
        }

        public static string CalculateSHA256Hash(string input)
        {
            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] bytes = Encoding.UTF8.GetBytes(input);
                byte[] hashBytes = sha256.ComputeHash(bytes);
                return Convert.ToBase64String(hashBytes);
            }
        }
    }
}
