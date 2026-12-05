using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What a caster signed at a height that is not committed, and what becomes of it. A caster signs one block per height
    /// and keeps that claim across restarts (<see cref="AttestationGuard"/>). When every caster stops after some of them
    /// signed a block and before it was committed, the next round picks a new block, and the casters holding the earlier
    /// claim refuse it: with enough of them the height could never be certified (Marigold devnet, 1 and 2 December 2026).
    ///
    /// The casters ask each other what they signed at the height. A signed block that can still gather a certificate is
    /// signed again by its holders (the same block, so the guard allows it), offered to the casters that signed nothing,
    /// and committed. A claim on a block that cannot gather one, even if every caster that signed nothing or did not answer
    /// signed it, is given up, so its holder can sign the round's block. No caster ever signs two blocks at one height.
    /// </summary>
    public static class HeldClaimResolver
    {
        /// <summary>A caster's answer: the hash it signed at the height (null: nothing) and the block, when it kept it.</summary>
        public sealed class Answer
        {
            public long Height { get; set; }
            public string? Hash { get; set; }
            public Block? Block { get; set; }
        }

        public enum Step { None, Resume, Release }

        /// <summary>What this caster does about the height, from every committee member's answer.</summary>
        public sealed record Decision(Step Step, string? Hash);

        /// <summary>
        /// Pure: what this caster does at the height. <paramref name="answers"/> holds one entry per committee member,
        /// itself included; null for a member that did not answer. <paramref name="withBody"/> are the claimed hashes whose
        /// block is in hand and extends the tip.
        /// </summary>
        public static Decision Decide(string self, IReadOnlyDictionary<string, Answer?> answers, int required, ISet<string> withBody)
        {
            var claims = answers.Values.Where(a => a != null && !string.IsNullOrEmpty(a.Hash)).GroupBy(a => a!.Hash!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            // Members that signed nothing here, or did not say: any of them could still sign any block.
            var open = answers.Values.Count(a => a == null || string.IsNullOrEmpty(a.Hash));
            bool CanStillWin(string hash) => claims.GetValueOrDefault(hash) + open >= required;

            answers.TryGetValue(self, out var mine);
            var myHash = mine?.Hash;

            // The block to finish: one that can still win and is in hand, most claimed first.
            var target = claims.Keys.Where(h => withBody.Contains(h) && CanStillWin(h))
                .OrderByDescending(h => claims[h]).ThenBy(h => h, StringComparer.Ordinal).FirstOrDefault();

            if (!string.IsNullOrEmpty(myHash))
            {
                if (myHash == target) return new Decision(Step.Resume, myHash);
                // A block that cannot gather a certificate, whatever the rest sign, holds the height for nothing.
                if (!CanStillWin(myHash)) return new Decision(Step.Release, myHash);
                return new Decision(Step.None, null);
            }
            // Signed nothing: help finish a held block only when the round's new block could not win (too few members
            // are free to sign it).
            if (target != null && open < required) return new Decision(Step.Resume, target);
            return new Decision(Step.None, null);
        }

        /// <summary>Asks a caster what it signed at the height. Replaceable in tests.</summary>
        internal static Func<Peers, long, Task<Answer?>> AskPeer = AskPeerAsync;

        /// <summary>Signs, certifies and commits a held block. Replaceable in tests.</summary>
        internal static Func<Block, Task<bool>> Finish = FinishAsync;

        /// <summary>Signs the block again (or for the first time), gathers its certificate, and commits it as an agreed round's block.</summary>
        private static async Task<bool> FinishAsync(Block block)
        {
            if (!await ConsensusCertificateHelper.TryAttachCertificateAsync(block, block.Validator, maxPollRounds: 8)) return false;
            await Nodes.BlockcasterNode.CommitHeldBlockAsync(block);
            return Globals.LastBlock.Height >= block.Height;
        }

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

        /// <summary>This caster's own answer at the height: what it signed there, and the block when it kept it.</summary>
        public static Answer Own(long height) =>
            new() { Height = height, Hash = AttestationGuard.SignedAt(height), Block = AttestationGuard.SignedBlockAt(height) };

        /// <summary>A block in hand for the height that is the claimed hash and extends this node's tip.</summary>
        internal static bool Extends(Block? block, string hash, long height, Block tip) =>
            block != null && block.Height == height && block.Hash == hash && block.PrevHash == tip.Hash && block.GetBlockHash() == hash;

        /// <summary>
        /// Runs at the height when this caster holds a claim there from before its restart, or its rounds there keep failing.
        /// Returns true when it took a step (a held block finished, or a claim given up).
        /// </summary>
        public static async Task<bool> ResolveAsync(long height)
        {
            var tip = Globals.LastBlock;
            if (tip == null || height != tip.Height + 1 || string.IsNullOrEmpty(Globals.ValidatorAddress)) return false;
            var committee = ConsensusCertificateVerifier.AttestorSetForHeight(height);
            var required = ConsensusCertificateVerifier.RequiredAttestationsForHeight(height);
            if (committee.Count == 0 || required <= 0 || required == int.MaxValue || !committee.Contains(Globals.ValidatorAddress)) return false;

            var self = Globals.ValidatorAddress;
            var answers = new Dictionary<string, Answer?>(StringComparer.Ordinal) { [self] = Own(height) };
            var peers = Globals.BlockCasters.ToList().Where(p => p.ValidatorAddress != null && p.ValidatorAddress != self && committee.Contains(p.ValidatorAddress))
                .GroupBy(p => p.ValidatorAddress!, StringComparer.Ordinal).Select(g => g.First()).ToList();
            var asked = await Task.WhenAll(peers.Select(async p => (p.ValidatorAddress!, await AskPeer(p, height))));
            foreach (var (address, answer) in asked) answers[address] = answer;
            foreach (var member in committee) answers.TryAdd(member, null);           // no address known: did not answer

            var bodies = new Dictionary<string, Block>(StringComparer.Ordinal);
            foreach (var a in answers.Values)
                if (a?.Hash != null && !bodies.ContainsKey(a.Hash) && Extends(a.Block, a.Hash, height, tip))
                    bodies[a.Hash] = a.Block!;

            var decision = Decide(self, answers, required, new HashSet<string>(bodies.Keys, StringComparer.Ordinal));
            switch (decision.Step)
            {
                case Step.Release:
                    return AttestationGuard.Release(height, decision.Hash!);
                case Step.Resume:
                    var block = bodies[decision.Hash!];
                    CasterLogUtility.Log($"HELD-CLAIM: h={height} offering again block {decision.Hash![..Math.Min(16, decision.Hash.Length)]} signed before the casters stopped.", "CERT");
                    return await Finish(block);
                default:
                    return false;
            }
        }
    }
}
