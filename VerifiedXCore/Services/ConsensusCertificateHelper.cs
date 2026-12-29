using System.Linq;
using System.Net.Http;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    public static class ConsensusCertificateHelper
    {
        /// <summary>
        /// Counts the attestations a peer served for a block at <paramref name="height"/> as
        /// <see cref="ConsensusCertificateVerifier.Count"/> does, and shows each one it counted (its signature verified) to the
        /// evidence watcher, which holds what this node heard from that caster there (node-local; nothing counted changes).
        /// </summary>
        private static void CountPolled(long height, List<CasterAttestation>? polled, HashSet<string> attestors, ConsensusCertificateVerifier.AttestationTarget target, int need,
            Dictionary<string, CasterAttestation> merged)
        {
            var had = new HashSet<string>(merged.Keys, StringComparer.Ordinal);
            ConsensusCertificateVerifier.Count(polled, attestors, target, need, merged);
            foreach (var counted in merged.Where(kv => !had.Contains(kv.Key)).Select(kv => kv.Value).ToList())
                EvidenceWatcher.SawPolled(height, counted);
        }

        /// <summary>
        /// The check run on a block before this node signs it: the validation a producer runs on its own block, at this
        /// node's tip, with nothing written. Replaceable in tests.
        /// </summary>
        internal static Func<Block, Task<bool>> TakesAtTip = block => BlockValidatorService.ValidateBlock(block, false, false, validateOnly: true);

        /// <summary>Blocks this node judged and would take: hash → height and the copy judged, so a retried attach of it does not validate again.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Height, string Copy)> _takenAtTip = new(StringComparer.Ordinal);
        private const long TakenAtTipKeptBlocks = 10;

        /// <summary>What a copy of a block is told apart by: what it carries, and its producer's signature.</summary>
        private static string CopyOf(Block block) => ProofUtility.CopyFingerprint(block) + block.ValidatorSignature;

        private static bool WasTaken(Block block)
        {
            try { return _takenAtTip.TryGetValue(block.Hash, out var taken) && taken == (block.Height, CopyOf(block)); }
            catch { return false; }   // a copy that cannot be read (a transaction missing) is judged like any new one
        }

        /// <summary>
        /// Why this node does not sign <paramref name="block"/>, or null when it does. It signs a block it has committed,
        /// and a block on its tip that its validation takes; nothing else, as it cannot tell whether it would take it. A
        /// refusal is not remembered, so a block refused for a fault of this node's own is judged again at the next try.
        /// The copy itself is judged, whatever other copy with its hash passed before: a block's hash does not cover its
        /// transactions' signatures, so one copy can be sound and another not. With <paramref name="thisCopy"/> it is validated in
        /// any case, and must be one the others can read when this caster offers it, as a copy fetched for a round is
        /// (HeldClaimResolver.CanBeOffered).
        /// </summary>
        internal static async Task<string?> WhyNotSign(Block block, bool thisCopy = false)
        {
            if (MembershipChain.ActivationSigningRefusal(block) is { } reverts)
                return reverts;
            var tip = Globals.LastBlock;
            if (tip != null && tip.Height == block.Height && tip.Hash == block.Hash)
                return null; // committed here, so validated here
            if (tip == null || block.Height != tip.Height + 1 || block.PrevHash != tip.Hash)
                return "it is not on this node's tip, so this node cannot judge it";
            if (string.IsNullOrEmpty(block.Hash))
                return "it has no hash";
            if (!thisCopy && WasTaken(block))
                return null;
            if (thisCopy && !HeldClaimResolver.CanBeOffered(block))
                return "the other casters could not read it when this one offers it";
            if (!await TakesAtTip(block))
                return "this node's validation refuses it";
            _takenAtTip[block.Hash] = (block.Height, CopyOf(block));
            foreach (var stale in _takenAtTip.Where(kv => kv.Value.Height < block.Height - TakenAtTipKeptBlocks).Select(kv => kv.Key).ToList())
                _takenAtTip.TryRemove(stale, out _);
            return null;
        }

        /// <summary>
        /// Adds to <paramref name="counted"/> the attestations of <paramref name="block"/> in hand that count for its certificate:
        /// those the caller holds, then those the casters pushed here. Each list on its own, as only a caster's first entry in
        /// a list is looked at.
        /// </summary>
        private static void CountInHand(Block block, IReadOnlyList<CasterAttestation>? held, HashSet<string> attestors,
            ConsensusCertificateVerifier.AttestationTarget target, int need, Dictionary<string, CasterAttestation> counted)
        {
            foreach (var list in new[] { held, ConsensusAttestationStore.GetForHeight(block.Height, block.Hash) })
                ConsensusCertificateVerifier.Count(list, attestors, target, need, counted);
        }

        /// <summary>
        /// Whether at least two other casters' attestations of <paramref name="block"/> are in hand (<see cref="CountInHand"/>)
        /// and only this caster's is missing: counted as the block's own certificate counts them, by its attestors. Never on
        /// one alone, however small the committee: a single caster would then choose the block the others sign.
        /// <paramref name="counted"/> are those counted: whoever signs on them holds on to them, as a caster can push its own
        /// out of the store again (it keeps a few blocks a caster).
        /// </summary>
        internal static bool LacksOnlyThisCaster(Block block, IReadOnlyList<CasterAttestation>? held, out IReadOnlyList<CasterAttestation> counted)
        {
            counted = Array.Empty<CasterAttestation>();
            int others;
            HashSet<string> attestors;
            using (ConsensusCertificateVerifier.JudgingFromV2(block))
            {
                others = ConsensusCertificateVerifier.RequiredAttestationsFor(block) - 1;
                attestors = new HashSet<string>(ConsensusCertificateVerifier.AttestorSetFor(block), StringComparer.Ordinal);
            }
            if (!attestors.Remove(Globals.ValidatorAddress ?? ""))
                return false;
            others = Math.Max(2, others);
            var byCaster = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            CountInHand(block, held, attestors, ConsensusCertificateVerifier.TargetFor(block), others, byCaster);
            counted = byCaster.Values.ToList();
            return counted.Count >= others;
        }

        /// <summary>
        /// A4: shared attestation-quorum check. Collects attestations for the exact
        /// (height, hash, winner, prevHash) tuple from the local store first, then from peer
        /// casters' GetAttestations endpoints. Every signature is verified against the canonical
        /// payload and signers must be current casters. Returns true only when a majority of the
        /// operational caster committee has attested this exact block. From the V2 height the attestors and the quorum are
        /// the block's own, as its verifier has them, and each attestation's carried text is read against the block.
        /// </summary>
        public static async Task<bool> TryGetMajorityAttestationsAsync(Block block, int maxPollRounds = 4)
        {
            var height = block.Height;
            var blockHash = block.Hash;
            var v2 = ConsensusMessageFormatter.NamesTheChainAt(height);
            // Wave 3/4: quorum basis + eligible signers come from the shared committee helpers. From the V2 height they are
            // read as the block's validation reads them (JudgingFromV2).
            int need;
            HashSet<string> attestorSet;
            using (ConsensusCertificateVerifier.JudgingFromV2(block))
            {
                need = v2 ? ConsensusCertificateVerifier.RequiredAttestationsFor(block) : ConsensusCertificateVerifier.RequiredAttestationsForHeight(height);
                if (need == int.MaxValue)
                    return false;
                attestorSet = v2 ? ConsensusCertificateVerifier.AttestorSetFor(block) : ConsensusCertificateVerifier.AttestorSetForHeight(height);
            }
            var target = ConsensusCertificateVerifier.TargetFor(block);
            var merged = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);

            void MergeVerified(IEnumerable<CasterAttestation>? list) =>
                ConsensusCertificateVerifier.Count(list, attestorSet, target, need, merged);

            MergeVerified(ConsensusAttestationStore.GetForHeight(height, blockHash));
            if (merged.Count >= need)
                return true;

            for (var i = 0; i < maxPollRounds && merged.Count < need; i++)
            {
                foreach (var peer in Globals.BlockCasters.ToList())
                {
                    if (string.IsNullOrEmpty(peer.PeerIP))
                        continue;
                    try
                    {
                        using var client = Globals.HttpClientFactory.CreateClient();
                        var ip = peer.PeerIP.Replace("::ffff:", "");
                        var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetAttestations/{height}?hash={Uri.EscapeDataString(blockHash)}";
                        using var resp = await client.GetAsync(uri).WaitAsync(TimeSpan.FromSeconds(3));
                        if (!resp.IsSuccessStatusCode)
                            continue;
                        var body = await resp.Content.ReadAsStringAsync();
                        CountPolled(height, JsonConvert.DeserializeObject<List<CasterAttestation>>(body), attestorSet, target, need, merged);
                    }
                    catch { }
                }

                if (merged.Count >= need)
                    break;
                await Task.Delay(250);
            }

            return merged.Count >= need;
        }

        /// <summary>
        /// Collect M-of-N attestations (eager polling) and set <see cref="Block.ConsensusCertificate"/> before P2P broadcast.
        /// Wave 4: returns true only when the attached certificate reached quorum (callers at
        /// enforced heights must HOLD the broadcast otherwise); runs during bootstrap too
        /// (reduced seed quorum via RequiredAttestationsForHeight). <paramref name="held"/>: attestations of the block the
        /// caller already holds, counted before any caster is asked, as are those pushed here.
        /// </summary>
        public static async Task<bool> TryAttachCertificateAsync(Block block, string? winnerAddress = null, int maxPollRounds = 15,
            IReadOnlyList<CasterAttestation>? held = null)
        {
            if (block == null || !ConsensusCertificateRules.SupportsConsensusCertificate(block.Version))
                return false;

            var winner = string.IsNullOrEmpty(winnerAddress) ? block.Validator : winnerAddress;
            if (winner != block.Validator)
                return false;

            VreeElection.AttachRecord(block);

            // A certificate the block already carries is complete only for the attestations in it that count: its entries
            // are not covered by the block's hash, and any number of them can come from made-up keys. And only when it
            // passes the check the commit makes on it (ConsensusCertificateVerifier.VerifyOrNotRequired): the certificate is
            // outside the block's hash as a whole, so one that counted as complete here and failed there would leave the
            // block neither signed nor committed. Where the entries that count are enough and the rest of it is not what
            // the commit takes (it names another block), the certificate is made again from those entries for this block.
            if (block.ConsensusCertificate?.Attestations?.Count > 0)
            {
                var carried = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
                bool enough;
                using (ConsensusCertificateVerifier.JudgingFromV2(block))
                {
                    var have = ConsensusCertificateVerifier.RequiredAttestationsFor(block);
                    ConsensusCertificateVerifier.Count(block.ConsensusCertificate.Attestations, ConsensusCertificateVerifier.AttestorSetFor(block),
                        ConsensusCertificateVerifier.TargetFor(block), have, carried);
                    enough = carried.Count >= have;
                }
                if (enough)
                {
                    if (ConsensusCertificateVerifier.VerifyOrNotRequired(block))
                        return true;
                    var asCarried = block.ConsensusCertificate;
                    block.ConsensusCertificate = new ConsensusCertificate
                    {
                        BlockHeight = block.Height,
                        BlockHash = block.Hash,
                        WinnerAddress = block.Validator,
                        PrevHash = block.PrevHash,
                        Attestations = carried.Values.ToList()
                    };
                    if (ConsensusCertificateVerifier.VerifyOrNotRequired(block))
                        return true;
                    block.ConsensusCertificate = asCarried; // not complete: collected below as for a block that carries none
                }
            }

            if (!Globals.IsBlockCaster)
                return false;

            // A caster that cannot verify private-tx proofs from the proof-rules height does not attest to a block.
            if (!Globals.ProofVerifierReady)
                return false;

            // Nor one whose block store misses blocks: it judges no block (BlockValidatorService.ValidateBlockOnce).
            if (Globals.DatabaseCorruptionDetected)
                return false;

            var acc = AccountData.GetLocalValidator();
            if (acc == null || acc.GetPrivKey == null)
                return false;

            if (!Globals.BlockCasters.Any(x => x.ValidatorAddress == acc.Address))
                return false;

            // A caster that lost the validators signs nothing: see VreeService.StandDownReason.
            if (VreeService.StandDownReason(block.Height) != null)
                return false;

            // Only a block this node takes at its tip is signed. Signing claims the height, and the claim is released by an
            // operator only: a block signed and then refused held every caster to it, and no other block at that height
            // could be certified.
            var notTaken = await WhyNotSign(block);

            // While this block was fetched, agreed and checked, others may have signed another one that lacks only this
            // caster's signature: that one is finished, as this one might never be (HeldClaimResolver.FinishInHandAsync). A
            // caller that holds attestations of this block is finishing it already.
            if (notTaken == null && held == null)
            {
                if (await HeldClaimResolver.FinishInHandAsync(block.Height, block))
                    return false;
                notTaken = await WhyNotSign(block);   // the tip can have moved while casters were asked
                LacksOnlyThisCaster(block, null, out held);   // those in hand now still count when their casters push them out
            }
            if (notTaken != null)
            {
                CasterLogUtility.Log($"ATTEST-JUDGE: not signing block {block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)]} at height {block.Height} — {notTaken}.", "CERT");
                return false;
            }

            // From the V2 height the guard signs and keeps the bytes it signed (AttestationGuard.SignFor); it logs a refusal.
            var stored = default(AttestationGuard.SignedAttestation);
            if (ConsensusMessageFormatter.NamesTheChainAt(block.Height))
            {
                stored = AttestationGuard.SignFor(block, out _);
                if (stored == null)
                    return false;
            }
            // One block per height: never sign a second, different block at a height this node already signed.
            else if (!AttestationGuard.TryClaim(block))
            {
                var signed = AttestationGuard.SignedAt(block.Height) ?? "";
                var why = signed.Length > 0
                    ? $"already signed {signed[..Math.Min(16, signed.Length)]} there"
                    : "the signed-height store could not be read or written";
                CasterLogUtility.Log($"ATTEST-GUARD: refusing to sign block {block.Hash?[..Math.Min(16, block.Hash?.Length ?? 0)]} at height {block.Height} — {why}.", "CERT");
                return false;
            }

            // What the peers' attestations are counted against; below the V2 height, also what this node signs.
            var target = ConsensusCertificateVerifier.TargetFor(block);
            var sig = stored?.Signature ?? SignatureService.CreateSignature(target.V1Text!, acc.GetPrivKey, acc.PublicKey);
            if (sig == "ERROR")
                return false;

            // Wave 4: store our OWN attestation locally too — previously the winner only pushed
            // to peers and polled them back, so its own signature wasn't in its local store.
            ConsensusAttestationStore.TryAdd(block.Height, acc.Address, block.Hash, new CasterAttestation
            {
                CasterAddress = acc.Address,
                Signature = sig,
                Timestamp = TimeUtil.GetTime(),
                Text = stored?.Text,
                Proof = stored?.Proof
            }, out _, ConsensusCertificateVerifier.ProofCountsFor(block));

            var submit = new SubmitAttestationRequest
            {
                BlockHeight = block.Height,
                BlockHash = block.Hash,
                WinnerAddress = block.Validator,
                PrevHash = block.PrevHash,
                CasterAddress = acc.Address,
                Signature = sig,
                Text = stored?.Text,
                Proof = stored?.Proof
            };
            var json = JsonConvert.SerializeObject(submit);

            // To all at once: one that does not answer must not keep this signature from the others.
            await Task.WhenAll(Globals.BlockCasters.ToList().Where(peer => !string.IsNullOrEmpty(peer.PeerIP)).Select(async peer =>
            {
                try
                {
                    using var client = Globals.HttpClientFactory.CreateClient();
                    var ip = peer.PeerIP.Replace("::ffff:", "");
                    var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/SubmitAttestation";
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");
                    using var _ = await client.PostAsync(uri, content).WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch { }
            }));

            int needCount;
            HashSet<string> attestors;
            using (ConsensusCertificateVerifier.JudgingFromV2(block))
            {
                needCount = ConsensusCertificateVerifier.RequiredAttestationsFor(block);
                attestors = ConsensusCertificateVerifier.AttestorSetFor(block);
            }
            var merged = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            var own = new CasterAttestation { CasterAddress = acc.Address, Signature = sig, Timestamp = TimeUtil.GetTime(), Text = stored?.Text, Proof = stored?.Proof };
            // From the V2 height this node's own entry counts only as a peer's would: its stored text must name the block as
            // the block's verifier reads it, by an attestor of the block.
            if (target.IsV2)
                ConsensusCertificateVerifier.Count(new[] { own }, attestors, target, needCount, merged);
            else
                merged[acc.Address] = own;
            CountInHand(block, held, attestors, target, needCount, merged);

            for (var i = 0; i < maxPollRounds && merged.Count < needCount; i++)
            {
                foreach (var peer in Globals.BlockCasters.ToList())
                {
                    if (string.IsNullOrEmpty(peer.PeerIP))
                        continue;
                    try
                    {
                        using var client = Globals.HttpClientFactory.CreateClient();
                        var ip = peer.PeerIP.Replace("::ffff:", "");
                        var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetAttestations/{block.Height}?hash={Uri.EscapeDataString(block.Hash ?? "")}";
                        using var resp = await client.GetAsync(uri).WaitAsync(TimeSpan.FromSeconds(3));
                        if (!resp.IsSuccessStatusCode)
                            continue;
                        var body = await resp.Content.ReadAsStringAsync();
                        CountPolled(block.Height, JsonConvert.DeserializeObject<List<CasterAttestation>>(body), attestors, target, needCount, merged);
                    }
                    catch { }
                }

                if (merged.Count >= needCount)
                    break;
                await Task.Delay(250);
            }

            if (merged.Count >= needCount)
            {
                block.ConsensusCertificate = new ConsensusCertificate
                {
                    BlockHeight = block.Height,
                    BlockHash = block.Hash,
                    WinnerAddress = block.Validator,
                    PrevHash = block.PrevHash,
                    Attestations = merged.Values.ToList()
                };
                return true;
            }
            return false;
        }

        /// <summary>
        /// Wave 4 receiver-side top-up: when a block arrives at an enforced height with a missing
        /// or sub-quorum certificate, try to complete it from the local attestation store + peer
        /// GetAttestations polls BEFORE validation. Best-effort — the verifier still enforces the
        /// quorum; this just converts transient attach failures into bounded retries, not stalls.
        /// </summary>
        public static async Task TryCompleteCertificateAsync(Block block)
        {
            try
            {
                if (block == null || block.Height < Globals.CertEnforceHeight
                    || !ConsensusCertificateRules.SupportsConsensusCertificate(block.Version))
                    return;

                int need;
                HashSet<string> attestorSet;
                using (ConsensusCertificateVerifier.JudgingFromV2(block))
                {
                    need = ConsensusCertificateVerifier.RequiredAttestationsFor(block);
                    attestorSet = ConsensusCertificateVerifier.AttestorSetFor(block);
                }
                var target = ConsensusCertificateVerifier.TargetFor(block);
                var merged = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);

                // The carried certificate is complete only for the attestations in it that count, not for its length, and
                // only when it passes the check validation makes on it: one that names another block is made again below
                // from the entries that count.
                ConsensusCertificateVerifier.Count(block.ConsensusCertificate?.Attestations, attestorSet, target, need, merged);
                if (merged.Count >= need && ConsensusCertificateVerifier.VerifyOrNotRequired(block))
                    return;

                ConsensusCertificateVerifier.Count(ConsensusAttestationStore.GetForHeight(block.Height, block.Hash), attestorSet, target, need, merged);

                if (merged.Count < need)
                {
                    foreach (var peer in Globals.BlockCasters.ToList())
                    {
                        if (merged.Count >= need) break;
                        if (string.IsNullOrEmpty(peer.PeerIP)) continue;
                        try
                        {
                            using var client = Globals.HttpClientFactory.CreateClient();
                            var ip = peer.PeerIP.Replace("::ffff:", "");
                            var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetAttestations/{block.Height}?hash={Uri.EscapeDataString(block.Hash ?? "")}";
                            using var resp = await client.GetAsync(uri).WaitAsync(TimeSpan.FromSeconds(3));
                            if (!resp.IsSuccessStatusCode) continue;
                            var body = await resp.Content.ReadAsStringAsync();
                            CountPolled(block.Height, JsonConvert.DeserializeObject<List<CasterAttestation>>(body), attestorSet, target, need, merged);
                        }
                        catch { }
                    }
                }

                if (merged.Count >= need)
                {
                    block.ConsensusCertificate = new ConsensusCertificate
                    {
                        BlockHeight = block.Height,
                        BlockHash = block.Hash,
                        WinnerAddress = block.Validator,
                        PrevHash = block.PrevHash,
                        Attestations = merged.Values.ToList()
                    };
                }
            }
            catch { /* verifier remains the enforcement point */ }
        }
    }
}
