using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// A block signed at a height that is not committed, finished after the casters stopped. A caster signs one block per
    /// height and keeps that claim across restarts (<see cref="AttestationGuard"/>). When every caster stopped after some of
    /// them signed a block and before it was committed, only the claim's hash was left: the next round picked a new block,
    /// the casters holding the claim refused it, and the height could never be certified (Marigold devnet, 1 and 2 December
    /// 2026). The claim now keeps its block.
    ///
    /// The casters ask each other what they signed at the height. Each answer carries its caster's signature over the block
    /// it names; one that does not verify counts as unknown. A held block that can still gather a certificate is signed again
    /// by its holders (the same block, which the guard allows) and committed; a caster that signed nothing signs it only when
    /// the round's new block can no longer win. No caster signs two blocks at one height, and no claim is given up.
    /// </summary>
    public static class HeldClaimResolver
    {
        /// <summary>
        /// A caster's answer: the hash it signed at the height (null: nothing), the block when it kept it, and its
        /// attestation signature over that block (the same statement a certificate carries).
        /// </summary>
        public sealed class Answer
        {
            public long Height { get; set; }
            public string? Hash { get; set; }
            public Block? Block { get; set; }
            [JsonBound(Bytes = 1024)]
            public string? Signature { get; set; }
        }

        public enum Step { None, Resume }

        /// <summary>What this caster does about the height.</summary>
        public sealed record Decision(Step Step, string? Hash);

        /// <summary>
        /// Pure: what this caster does at the height. <paramref name="claims"/> holds, for each committee member whose answer
        /// verified, the hash it signed (null: nothing); <paramref name="unknown"/> is how many members did not answer or did
        /// not prove what they signed. <paramref name="withBody"/> are the claimed hashes whose block is in hand and extends
        /// the tip.
        /// </summary>
        public static Decision Decide(string self, IReadOnlyDictionary<string, string?> claims, int unknown, int required, ISet<string> withBody)
        {
            var count = claims.Values.Where(h => !string.IsNullOrEmpty(h)).GroupBy(h => h!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            // Members that signed nothing here, or did not say: any of them could still sign any block.
            var open = claims.Values.Count(string.IsNullOrEmpty) + unknown;
            var target = count.Keys.Where(h => withBody.Contains(h) && count[h] + open >= required)
                .OrderByDescending(h => count[h]).ThenBy(h => h, StringComparer.Ordinal).FirstOrDefault();
            if (target == null) return new Decision(Step.None, null);

            claims.TryGetValue(self, out var mine);
            if (!string.IsNullOrEmpty(mine))
                return mine == target ? new Decision(Step.Resume, target) : new Decision(Step.None, null);
            // Signed nothing: help finish the held block only when too few members are free for the round's new block to win.
            return open < required ? new Decision(Step.Resume, target) : new Decision(Step.None, null);
        }

        /// <summary>Asks a caster what it signed at the height. Replaceable in tests.</summary>
        internal static Func<Peers, long, Task<Answer?>> AskPeer = AskPeerAsync;

        /// <summary>Commits a held block once its certificate is gathered. Replaceable in tests.</summary>
        internal static Func<Block, Task> Commit = Nodes.BlockcasterNode.CommitHeldBlockAsync;

        private static async Task<Answer?> AskPeerAsync(Peers peer, long height)
        {
            if (string.IsNullOrEmpty(peer.PeerIP)) return null;
            try
            {
                var ip = peer.PeerIP.Replace("::ffff:", "");
                var body = await NodeHttp.GetForShortReplyAsync($"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetSignedBlock/{height}",
                    default, TimeSpan.FromSeconds(3), NodeHttp.MaxBlockAnswerBytes);
                if (string.IsNullOrEmpty(body) || BoundedJson.Refusal(body, BoundedJson.ValidatorApi, typeof(Answer)) != null) return null;
                var answer = JsonConvert.DeserializeObject<Answer>(body);
                return answer != null && answer.Height == height ? answer : null;
            }
            catch { return null; }
        }

        /// <summary>The signature this node gave in its answer at a height, so a request does not cost a signature each time.</summary>
        private static (long Height, string Hash, string Signature) _ownSignature = (-1, "", "");
        private static readonly object OwnLock = new();

        /// <summary>This caster's own answer at the height: what it signed there, the block when it kept it, and its signature over it.</summary>
        public static Answer Own(long height)
        {
            var answer = new Answer { Height = height, Hash = AttestationGuard.SignedAt(height), Block = AttestationGuard.SignedBlockAt(height) };
            if (answer.Block == null || string.IsNullOrEmpty(answer.Hash)) return answer;
            lock (OwnLock)
            {
                if (_ownSignature.Height != height || _ownSignature.Hash != answer.Hash)
                {
                    var acc = AccountData.GetLocalValidator();
                    if (acc?.GetPrivKey == null) return answer;
                    var sig = SignatureService.CreateSignature(Message(answer.Block), acc.GetPrivKey, acc.PublicKey);
                    if (string.IsNullOrEmpty(sig) || sig == "ERROR") return answer;
                    _ownSignature = (height, answer.Hash, sig);
                }
                answer.Signature = _ownSignature.Signature;
            }
            return answer;
        }

        private static string Message(Block block) => ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash);

        /// <summary>A block in hand for the height that is the claimed hash, is its own hash, and extends this node's tip.</summary>
        internal static bool Extends(Block? block, string hash, long height, Block tip) =>
            block != null && block.Height == height && block.Hash == hash && block.PrevHash == tip.Hash && block.GetBlockHash() == hash;

        /// <summary>
        /// What <paramref name="member"/> proved it signed: the hash, when the answer carries the block and the member's
        /// signature over it; empty when it says it signed nothing; null (unknown) for no answer or an answer it did not prove.
        /// </summary>
        internal static string? Proven(string member, Answer? answer, long height, Block tip)
        {
            if (answer == null || answer.Height != height) return null;
            if (string.IsNullOrEmpty(answer.Hash)) return "";
            return Extends(answer.Block, answer.Hash, height, tip) && !string.IsNullOrEmpty(answer.Signature)
                && SignatureService.VerifySignature(member, Message(answer.Block!), answer.Signature) ? answer.Hash : null;
        }

        /// <summary>
        /// Runs at the height when this caster holds a claim there from before its restart, or its rounds there keep failing.
        /// Returns true when it committed a held block.
        /// </summary>
        public static async Task<bool> ResolveAsync(long height)
        {
            var tip = Globals.LastBlock;
            if (tip == null || height != tip.Height + 1 || string.IsNullOrEmpty(Globals.ValidatorAddress)) return false;
            var committee = ConsensusCertificateVerifier.AttestorSetForHeight(height);
            var required = ConsensusCertificateVerifier.RequiredAttestationsForHeight(height);
            var self = Globals.ValidatorAddress;
            if (committee.Count == 0 || required <= 0 || required == int.MaxValue || !committee.Contains(self)) return false;

            var answers = new Dictionary<string, Answer?>(StringComparer.Ordinal) { [self] = Own(height) };
            var peers = Globals.BlockCasters.ToList().Where(p => p.ValidatorAddress != null && p.ValidatorAddress != self && committee.Contains(p.ValidatorAddress))
                .GroupBy(p => p.ValidatorAddress!, StringComparer.Ordinal).Select(g => g.First()).ToList();
            foreach (var (address, answer) in await Task.WhenAll(peers.Select(async p => (p.ValidatorAddress!, await AskPeer(p, height)))))
                answers[address] = answer;

            var claims = new Dictionary<string, string?>(StringComparer.Ordinal);
            var bodies = new Dictionary<string, Block>(StringComparer.Ordinal);
            var unknown = 0;
            foreach (var member in committee)
            {
                answers.TryGetValue(member, out var answer);
                var proven = member == self ? answer?.Hash ?? "" : Proven(member, answer, height, tip);
                if (proven == null) { unknown++; continue; }
                claims[member] = proven;
                if (proven.Length > 0 && !bodies.ContainsKey(proven) && Extends(answer?.Block, proven, height, tip))
                    bodies[proven] = answer!.Block!;
            }

            var decision = Decide(self, claims, unknown, required, new HashSet<string>(bodies.Keys, StringComparer.Ordinal));
            if (decision.Step != Step.Resume) return false;
            var block = bodies[decision.Hash!];
            CasterLogUtility.Log($"HELD-CLAIM: h={height} offering again block {decision.Hash![..Math.Min(16, decision.Hash.Length)]} signed before the casters stopped.", "CERT");
            // Signed again (or for the first time) through the round's own certificate collector: the same checks, the same
            // one-block-per-height claim, and the casters' signatures gathered as for any round's block.
            if (!await ConsensusCertificateHelper.TryAttachCertificateAsync(block, block.Validator, maxPollRounds: 8)) return false;
            await Commit(block);
            return Globals.LastBlock.Height >= height;
        }
    }
}
