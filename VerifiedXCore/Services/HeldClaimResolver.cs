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
    /// the round's new block can no longer win, or when the others' signatures in hand lack only its own.
    ///
    /// That last case does not wait for a restart or a third round (<see cref="FinishInHandAsync"/>). A block's hash does not
    /// cover its transactions' signatures, so its producer can give some casters a sound copy and others one they refuse. With
    /// a caster silent, neither that block nor the next producer's could gather a certificate, and the height waited for it.
    ///
    /// A height split across blocks none of which can gather a certificate is unstuck without risking two certified blocks.
    /// A caster never signs a block made before, or at the same time as, one it signed there (<see cref="AttestationGuard"/>),
    /// so a member proven to have signed a block made after B, or another block made at B's time, will never sign B. When
    /// a quorum of members has, B can never be certified (<see cref="DeadClaims"/>): its holders give it up and may sign a
    /// block made after it, a held one that can still win or the round's new one. Two certified blocks at the height would
    /// then need as many members signing two blocks as they need without this.
    ///
    /// From Globals.SlashableMessageV2Height a block is given up only on what every node can check (rule D spec 3.2): the
    /// members' signed texts in hand pass <see cref="ReleaseProof.CheckEntry"/> against the block's own committee record,
    /// with no threshold of this node's own. Those texts are kept with the claim and carried by the next block it signs.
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
            /// <summary>From Globals.SlashableMessageV2Height: the exact text the signature is over, as stored when it was signed.</summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            [JsonBound(Bytes = 1024)]
            public string? Text { get; set; }
            /// <summary>The witnesses stored with that text (none: absent).</summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<AttestationWitness>? Proof { get; set; }
        }

        public enum Step { None, Resume }

        /// <summary>What this caster does about the height; <paramref name="ReleaseOwn"/>: its own block was proven never to be certified.</summary>
        public sealed record Decision(Step Step, string? Hash, bool ReleaseOwn = false);

        /// <summary>
        /// Below the V2 height, who judges a block's certificate: its attestors and how many it needs (as the certificate
        /// verifier has them for that block), and how many proven members against it this node asks for before giving it up
        /// (at least that, and at least the quorum of every caster this node knows of, so a committee view smaller than the
        /// real one never lowers it).
        /// </summary>
        public sealed record Verifier(ISet<string> Members, int Required, int AgainstNeeded);

        /// <summary>
        /// The claimed blocks that can never gather a certificate. For each, members of its attestors, at least
        /// <see cref="Verifier.AgainstNeeded"/> of them, proved they signed another block made at its time or later, which the
        /// guard never lets them follow with it, and the attestors left are too few to certify it. <paramref name="claims"/>
        /// holds each member's proven claim (empty: nothing signed); <paramref name="stamps"/> the time of each claimed block in
        /// hand. A block whose time is not known, or whose judges are not known (<paramref name="verifierFor"/> null), is never
        /// counted dead.
        /// </summary>
        public static HashSet<string> DeadClaims(IReadOnlyDictionary<string, string?> claims, IReadOnlyDictionary<string, long> stamps,
            Func<string, Verifier?> verifierFor)
        {
            var dead = new HashSet<string>(StringComparer.Ordinal);
            foreach (var hash in claims.Values.Where(h => !string.IsNullOrEmpty(h)).Distinct(StringComparer.Ordinal))
            {
                if (!stamps.TryGetValue(hash!, out var time) || time <= 0) continue;
                if (verifierFor(hash!) is not { } v || v.Required <= 0 || v.Required == int.MaxValue || v.Members.Count == 0) continue;
                var against = claims.Count(kv => v.Members.Contains(kv.Key) && !string.IsNullOrEmpty(kv.Value)
                    && !string.Equals(kv.Value, hash, StringComparison.Ordinal) && stamps.TryGetValue(kv.Value!, out var other) && other >= time);
                if (against >= Math.Max(v.Required, v.AgainstNeeded) && v.Members.Count - against < v.Required) dead.Add(hash!);
            }
            return dead;
        }

        /// <summary>One committee judging every block: the members answered for plus <paramref name="unknown"/> more.</summary>
        public static Func<string, Verifier?> OneCommittee(IReadOnlyDictionary<string, string?> claims, int unknown, int required)
        {
            var members = new HashSet<string>(claims.Keys, StringComparer.Ordinal);
            for (var i = 0; i < unknown; i++) members.Add("\u0000unknown-" + i);
            var verifier = new Verifier(members, required, required);
            return _ => verifier;
        }

        /// <summary>
        /// Pure: what this caster does at the height. <paramref name="claims"/> holds, for each committee member whose answer
        /// verified, the hash it signed (null: nothing); <paramref name="unknown"/> is how many members did not answer or did
        /// not prove what they signed. <paramref name="withBody"/> are the claimed hashes whose block is in hand and extends
        /// the tip; <paramref name="stamps"/> their times (none: no claim is ever counted given up). <paramref name="witnessed"/>,
        /// from the V2 height, are the blocks proven never to be certified by witnesses in hand (<see cref="WitnessedDead"/>):
        /// then this only chooses the target, and <see cref="DeadClaims"/> decides nothing. <paramref name="lacksOnlyThis"/> are the
        /// blocks whose certificate lacks only this caster's signature, by the others' in hand
        /// (<see cref="ConsensusCertificateHelper.LacksOnlyThisCaster"/>): what the counts here say is no proof of it.
        /// </summary>
        public static Decision Decide(string self, IReadOnlyDictionary<string, string?> claims, int unknown, int required, ISet<string> withBody,
            IReadOnlyDictionary<string, long>? stamps = null, Func<string, Verifier?>? verifierFor = null, ISet<string>? witnessed = null,
            ISet<string>? lacksOnlyThis = null)
        {
            stamps ??= new Dictionary<string, long>(StringComparer.Ordinal);
            var dead = witnessed ?? DeadClaims(claims, stamps, verifierFor ?? OneCommittee(claims, unknown, required));
            claims.TryGetValue(self, out var mine);
            var releaseOwn = !string.IsNullOrEmpty(mine) && dead.Contains(mine);

            var count = claims.Values.Where(h => !string.IsNullOrEmpty(h) && !dead.Contains(h!)).GroupBy(h => h!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            // Members that signed nothing here, or did not say: any of them could still sign any block.
            var open = claims.Values.Count(string.IsNullOrEmpty) + unknown;
            // Members whose block can never be certified may sign a block made after theirs.
            int ReleasedFor(string target) => claims.Values.Count(h => !string.IsNullOrEmpty(h) && dead.Contains(h!) && stamps[h!] < stamps.GetValueOrDefault(target));
            var target = count.Keys.Where(h => withBody.Contains(h) && count[h] + open + ReleasedFor(h) >= required)
                .OrderByDescending(h => count[h]).ThenBy(h => h, StringComparer.Ordinal).FirstOrDefault();
            if (target == null) return new Decision(Step.None, null, releaseOwn);

            if (!string.IsNullOrEmpty(mine) && !releaseOwn)
                return mine == target ? new Decision(Step.Resume, target) : new Decision(Step.None, null);
            // A given-up block's holder signs only a block made after it.
            if (releaseOwn && stamps[mine!] >= stamps.GetValueOrDefault(target))
                return new Decision(Step.None, null, true);
            // Signed nothing, and the others' signatures in hand lack only its own: its signature finishes the block at once,
            // and nobody can leave it half signed by taking one back.
            if (string.IsNullOrEmpty(mine) && lacksOnlyThis?.Contains(target) == true) return new Decision(Step.Resume, target);
            // Free (signed nothing, or gave its block up): help finish the held block only when too few members are free for
            // the round's new block to win.
            var free = open + claims.Values.Count(h => !string.IsNullOrEmpty(h) && dead.Contains(h!));
            return free < required ? new Decision(Step.Resume, target, releaseOwn) : new Decision(Step.None, null, releaseOwn);
        }

        /// <summary>
        /// From the V2 height: the claimed blocks in hand that <paramref name="candidates"/> (members' signed texts) prove can
        /// never be certified, each judged by its own committee record as its certificate is (<see cref="ReleaseProof.Select"/>),
        /// and the witnesses that prove this caster's own block, when it is one: the ones it keeps and later carries, chosen
        /// by what they say. Only the caster's own block excludes its own texts. Nothing is given up in bootstrap.
        /// </summary>
        internal static (HashSet<string> Dead, List<AttestationWitness>? Own) WitnessedDead(string self, IReadOnlyDictionary<string, string?> claims,
            IReadOnlyDictionary<string, Block> bodies, IEnumerable<AttestationWitness> candidates, long height)
        {
            var dead = new HashSet<string>(StringComparer.Ordinal);
            if (Globals.IsBootstrapMode) return (dead, null);
            List<AttestationWitness>? own = null;
            var chain = ConsensusMessageFormatter.ChainIdAt(height);
            var pool = candidates.ToList();
            claims.TryGetValue(self, out var mine);
            foreach (var hash in claims.Values.Where(h => !string.IsNullOrEmpty(h)).Select(h => h!).Distinct(StringComparer.Ordinal))
            {
                if (!bodies.TryGetValue(hash, out var block)) continue;
                ReleaseProof.Judges? judges;
                using (ConsensusCertificateVerifier.JudgingFromV2(block))
                    judges = AttestationV2.ExpectedFor(block) is { } expected ? ReleaseProof.JudgesFor(block, expected.Committee) : null;
                if (judges == null) continue;
                var ownBlock = hash == mine;
                if (ReleaseProof.Select(chain, height, ownBlock ? self : "", new GaveUpEntry(hash, block.Timestamp), pool, judges) is not { } chosen) continue;
                dead.Add(hash);
                if (ownBlock) own = chosen;
            }
            return (dead, own);
        }

        /// <summary>A member's answer as witnesses: the text it signed, and those its text carries (at most as many as an entry keeps).</summary>
        private static IEnumerable<AttestationWitness> WitnessesIn(string member, Answer answer)
        {
            if (!string.IsNullOrEmpty(answer.Text) && !string.IsNullOrEmpty(answer.Signature))
                yield return new AttestationWitness { CasterAddress = member, Text = answer.Text, Signature = answer.Signature };
            foreach (var w in ConsensusCertificateVerifier.KeptWitnesses(answer.Proof))
                yield return w;
        }

        /// <summary>Asks a caster what it signed at the height. Replaceable in tests.</summary>
        internal static Func<Peers, long, TimeSpan, Task<Answer?>> AskPeer = AskPeerAsync;

        /// <summary>Commits a held block once its certificate is gathered. Replaceable in tests.</summary>
        internal static Func<Block, Task> Commit = Nodes.BlockcasterNode.CommitHeldBlockAsync;

        private static async Task<Answer?> AskPeerAsync(Peers peer, long height, TimeSpan within)
        {
            if (string.IsNullOrEmpty(peer.PeerIP)) return null;
            try
            {
                var ip = peer.PeerIP.Replace("::ffff:", "");
                var body = await NodeHttp.GetForShortReplyAsync($"http://{ip}:{Globals.ValAPIPort}/valapi/validator/GetSignedBlock/{height}",
                    default, within, NodeHttp.MaxBlockAnswerBytes);
                return Read(body, height);
            }
            catch { return null; }
        }

        /// <summary>A caster's answer at the height as this node reads it; null when the text is none, or holds more than one may.</summary>
        private static Answer? Read(string? body, long height)
        {
            if (string.IsNullOrEmpty(body) || BoundedJson.Refusal(body, BoundedJson.ValidatorApi, typeof(Answer)) != null) return null;
            var answer = JsonConvert.DeserializeObject<Answer>(body, JsonSecurityHelper.PeerObjectSettings);
            return answer != null && answer.Height == height ? answer : null;
        }

        /// <summary>
        /// Whether the other casters read <paramref name="block"/> as the same copy when this caster offers it. A copy got from
        /// another node is written again for that, and its producer wrote it at will: a text as long as a reader takes can be
        /// three times as long, and a whole number is spelled another way. A caster takes and signs no other copy: the block it
        /// signed could be had from nobody. Its size is measured without what the casters fill in or add to a block, so every
        /// caster's copy measures the same; that goes in the room a reader leaves beside the largest block. It is measured as it
        /// is stored too (<see cref="Block.SetTextsOutsideTheHash"/>): a caster that is behind is given the copy that was committed.
        /// </summary>
        internal static bool CanBeOffered(Block block)
        {
            try
            {
                if (BlockStaging.LocalSize(block, NodeHttp.MaxBlockAnswerBytes) > NodeHttp.MaxBlockAnswerBytes) return false;
                var read = Read(JsonConvert.SerializeObject(new Answer { Height = block.Height, Hash = block.Hash, Block = block }), block.Height)?.Block;
                if (read == null || ProofUtility.CopyFingerprint(read) != ProofUtility.CopyFingerprint(block)) return false;
                read.Transactions = read.Transactions.Select(TransactionValidatorService.AsCarriedInABlock).ToList();
                (read.MembershipRecord, read.ConsensusCertificate) = (null, null);
                if (BlockStaging.LocalSize(read) > PeerReplyLimits.MaxBlockBytes) return false;
                read.SetTextsOutsideTheHash();
                return BlockStaging.LocalSize(read) <= PeerReplyLimits.MaxBlockBytes;
            }
            catch { return false; }   // one that cannot be written, or read again
        }

        /// <summary>The signature this node gave in its answer at a height, so a request does not cost a signature each time.</summary>
        private static (long Height, string Hash, string Signature) _ownSignature = (-1, "", "");
        private static readonly object OwnLock = new();

        /// <summary>The last answer with a block that was given to a caller, and its text.</summary>
        private static (Answer Answer, byte[] Text)? _given;
        private static readonly object Giving = new();

        /// <summary>
        /// <see cref="Own"/> as UTF-8 text, for whoever asks. Anyone may, and a block can be long: while this caster's answer is the
        /// one given last, that text is given again, and one caller at a time makes it.
        /// </summary>
        public static byte[] OwnText(long height)
        {
            lock (Giving)
            {
                if (_given is { } given && given.Answer.Height == height && given.Answer.Hash == AttestationGuard.SignedAt(height))
                {
                    var now = WithSignature(new Answer { Height = height, Hash = given.Answer.Hash, Block = given.Answer.Block });
                    if (now.Text == given.Answer.Text && now.Signature == given.Answer.Signature) return given.Text;
                }
                var answer = Own(height);
                var text = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(answer));
                if (answer.Block != null) _given = (answer, text);
                return text;
            }
        }

        /// <summary>
        /// This caster's own answer at the height: what it signed there, the block when it kept it, and its signature over it.
        /// Without a certificate its producer put on the block: whoever finishes the block makes that. With
        /// <paramref name="asKept"/>, for this caster itself, the block is as it was kept: one whose certificate is complete is
        /// committed with it again, when the chain lost the block, and no caster has to sign it a second time.
        /// </summary>
        public static Answer Own(long height, bool asKept = false)
        {
            var block = AttestationGuard.SignedBlockAt(height);
            if (block != null && !asKept) block.ConsensusCertificate = null;
            return WithSignature(new Answer { Height = height, Hash = AttestationGuard.SignedAt(height), Block = block });
        }

        private static Answer WithSignature(Answer answer)
        {
            var height = answer.Height;
            if (answer.Block == null || string.IsNullOrEmpty(answer.Hash)) return answer;
            if (ConsensusMessageFormatter.NamesTheChainAt(height))
            {
                // The bytes stored when the block was signed, never a new text.
                if (AttestationGuard.SignFor(answer.Block, out _) is { } stored)
                    (answer.Text, answer.Signature, answer.Proof) = (stored.Text, stored.Signature, stored.Proof);
                return answer;
            }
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

        private static string Message(Block block) => ConsensusMessageFormatter.FormatAttestation(block.Height, block.Hash, block.Validator, block.PrevHash);

        /// <summary>
        /// A block in hand for the height that is the claimed hash, is its own hash with its time bound by it
        /// (<see cref="AttestationGuard.TimeIsBound"/>: the time decides what a block's signers may sign later), and extends
        /// this node's tip.
        /// </summary>
        internal static bool Extends(Block? block, string hash, long height, Block tip) =>
            block != null && block.Height == height && block.Hash == hash && block.PrevHash == tip.Hash && AttestationGuard.TimeIsBound(block);

        /// <summary>
        /// What <paramref name="member"/> proved it signed: the hash, when the answer carries the block and the member's
        /// signature over it; empty when it says it signed nothing; null (unknown) for no answer or an answer it did not prove.
        /// </summary>
        internal static string? Proven(string member, Answer? answer, long height, Block tip)
        {
            if (answer == null || answer.Height != height) return null;
            if (string.IsNullOrEmpty(answer.Hash)) return "";
            // A peer's answer that cannot be read counts as unknown; it never ends this caster's round.
            try
            {
                return Extends(answer.Block, answer.Hash, height, tip) && !string.IsNullOrEmpty(answer.Signature)
                    && SignedBy(member, answer) ? answer.Hash : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Whether the answer's signature is <paramref name="member"/>'s over the block it names. From the V2 height that is the
        /// text the answer carries, counted as a certificate of that block counts it (<see cref="ConsensusCertificateVerifier.CountV2"/>,
        /// with the block's attestors in its own judging): a member the block's certificate would not count proves nothing.
        /// Never a text rebuilt here.
        /// </summary>
        private static bool SignedBy(string member, Answer answer)
        {
            if (!ConsensusMessageFormatter.NamesTheChainAt(answer.Block!.Height))
                return SignatureService.VerifySignature(member, Message(answer.Block), answer.Signature!);
            var counted = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            var target = ConsensusCertificateVerifier.TargetFor(answer.Block);
            HashSet<string> attestors;
            using (ConsensusCertificateVerifier.JudgingFromV2(answer.Block))
                attestors = ConsensusCertificateVerifier.AttestorSetFor(answer.Block);
            ConsensusCertificateVerifier.CountV2(new[] { new CasterAttestation { CasterAddress = member, Signature = answer.Signature!, Text = answer.Text, Proof = answer.Proof } },
                attestors, target.Expected, target.Judges, 1, counted);
            return counted.Count == 1;
        }

        /// <summary>
        /// Who judges each claimed block's certificate, for giving a block up: the block's own attestors and quorum as the
        /// certificate verifier has them. None (nothing is given up) without a committee record for the height or a committee
        /// the block carries, or in bootstrap: a caster set made up from this node's peers is not what verifies the block.
        /// And never fewer members against it than a quorum of every caster this node knows of.
        /// </summary>
        private static Func<string, Verifier?> VerifierOf(IReadOnlyDictionary<string, Block> bodies, long height)
        {
            var known = ConsensusCertificateVerifier.BuildCasterAddressSet();
            known.UnionWith(ConsensusCertificateVerifier.AttestorSetForHeight(height));
            var recordEra = CasterMembershipStore.GetCommitteeForHeight(height) != null && !Globals.IsBootstrapMode;
            return hash =>
            {
                if (!bodies.TryGetValue(hash, out var block)) return null;
                try
                {
                    var carried = VreeElection.CarriedCommittee(block) != null;
                    if (!carried && !recordEra) return null;
                    // The committee and quorum the verifier reads for this block (one judging context from the V2 height).
                    using (ConsensusCertificateVerifier.JudgingFromV2(block))
                    {
                        var members = ConsensusCertificateVerifier.AttestorSetFor(block);
                        var all = new HashSet<string>(known, StringComparer.Ordinal);
                        all.UnionWith(members);
                        return new Verifier(members, ConsensusCertificateVerifier.RequiredAttestationsFor(block), ConsensusQuorum.Required(all.Count));
                    }
                }
                catch { return null; }   // a peer's block this node cannot judge: nothing is given up on it
            };
        }

        /// <summary>The signers <see cref="FinishInHandAsync"/> asked, at which height and when: not asked again there for a while.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Height, long At)> _asked = new(StringComparer.Ordinal);
        private const int AskAgainAfterMs = 30_000;
        internal static void ForgetWhoWasAskedForTests() => _asked.Clear();

        /// <summary>
        /// Finishes a block at the height that at least two other casters signed and that lacks only this caster's signature:
        /// taken from its signers until a copy passes this node's full check, then signed and committed. The others' signatures
        /// are in hand before this caster makes its own. For a caster that signed nothing at the height, or that block; not for
        /// one that may not sign there yet after a restart. Runs at the start of each round, and before a signature on
        /// <paramref name="about"/>: that block goes first when it is such a one itself. Returns whether the height was committed.
        ///
        /// The signers are asked at once, for as long as a round's own block may take (<see cref="CasterBlockFetch.RequestTimeout"/>),
        /// and each copy is judged as it comes. The round waits for that, so a signer whose answer did not finish the block, or
        /// that gave none, is left alone for the next <see cref="AskAgainAfterMs"/>: the round's own block may pass without it.
        /// </summary>
        public static async Task<bool> FinishInHandAsync(long height, Block? about = null)
        {
            var tip = Globals.LastBlock;
            var self = Globals.ValidatorAddress;
            // Without a certificate to gather, no height waits for a signature.
            if (tip == null || height != tip.Height + 1 || height < Globals.CertEnforceHeight || string.IsNullOrEmpty(self)) return false;
            try
            {
                var mine = AttestationGuard.SignedAt(height);
                if (mine == null ? SigningRecord.Refusal(height) != null : about != null) return false;
                var waiting = ConsensusAttestationStore.SignersByBlock(height)
                    .Where(b => b.Key != about?.Hash && (mine == null || mine == b.Key) && b.Value.Count(s => s != self) >= 2)
                    .ToDictionary(b => b.Key, b => b.Value, StringComparer.Ordinal);
                if (waiting.Count == 0 || (about != null && ConsensusCertificateHelper.LacksOnlyThisCaster(about, null, out _))) return false;
                if (mine != null && await FinishAsync(AttestationGuard.SignedBlockAt(height), mine, height, tip, own: true, Array.Empty<CasterAttestation>())) return true;

                var now = Environment.TickCount64;
                var signers = waiting.Values.SelectMany(s => s).Where(s => s != self
                    && !(_asked.TryGetValue(s, out var last) && last.Height == height && now - last.At < AskAgainAfterMs)).ToHashSet(StringComparer.Ordinal);
                var asks = Globals.BlockCasters.ToList().Where(p => p.ValidatorAddress != null && signers.Remove(p.ValidatorAddress)).Select(async p =>
                {
                    _asked[p.ValidatorAddress!] = (height, now);
                    return (Signer: p.ValidatorAddress!, Answer: await AskPeer(p, height, CasterBlockFetch.RequestTimeout));
                }).ToList();
                while (asks.Count > 0 && Globals.LastBlock.Height < height)   // (the block can arrive from elsewhere meanwhile)
                {
                    await Task.WhenAny(asks.Append<Task>(Task.Delay(250)));
                    foreach (var ask in asks.Where(a => a.IsCompleted).ToList())
                    {
                        asks.Remove(ask);
                        var (signer, answer) = await ask;
                        if (answer?.Hash != null && waiting.ContainsKey(answer.Hash)
                            && await FinishAsync(answer.Block, answer.Hash, height, tip, own: false, new[] { AttestationIn(signer, answer) })) return true;
                    }
                }
            }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"HELD-CLAIM: h={height} not finished from the signatures in hand: {ex.GetType().Name}: {ex.Message}", "CERT");
            }
            return Globals.LastBlock.Height >= height;
        }

        /// <summary>A caster's answer as the certificate entry its signature is.</summary>
        private static CasterAttestation AttestationIn(string member, Answer answer) =>
            new() { CasterAddress = member, Signature = answer.Signature ?? "", Text = answer.Text, Proof = answer.Proof, Timestamp = TimeUtil.GetTime() };

        /// <summary>
        /// Signs and commits one copy of a block whose certificate then is complete with the attestations in hand; false when
        /// this copy is not one (another caster's may be). A copy from another caster is judged itself, not by its hash.
        /// </summary>
        private static async Task<bool> FinishAsync(Block? copy, string hash, long height, Block tip, bool own, IReadOnlyList<CasterAttestation> held)
        {
            try
            {
                if (!Extends(copy, hash, height, tip) || !ConsensusCertificateHelper.LacksOnlyThisCaster(copy!, held, out var others)) return false;
                if (await ConsensusCertificateHelper.WhyNotSign(copy!, thisCopy: !own) is { } why)
                {
                    CasterLogUtility.Log($"HELD-CLAIM: h={height} a copy of block {hash[..Math.Min(16, hash.Length)]}, signed by others, is not signed here: {why}.", "CERT");
                    return false;
                }
                CasterLogUtility.Log($"HELD-CLAIM: h={height} finishing block {hash[..Math.Min(16, hash.Length)]}: it lacks only this caster's signature.", "CERT");
                if (!await ConsensusCertificateHelper.TryAttachCertificateAsync(copy!, copy!.Validator, maxPollRounds: 4, others)) return false;
                await Commit(copy);
                return Globals.LastBlock.Height >= height;
            }
            catch (Exception ex)   // a peer's copy this node cannot read; the next signer's may be sound
            {
                CasterLogUtility.Log($"HELD-CLAIM: h={height} a copy of block {hash[..Math.Min(16, hash.Length)]} could not be judged: {ex.GetType().Name}: {ex.Message}", "CERT");
                return false;
            }
        }

        /// <summary>
        /// Runs at the height when this caster holds a claim there from before its restart, or its rounds there keep failing.
        /// Returns true when it committed a held block.
        /// </summary>
        public static async Task<bool> ResolveAsync(long height)
        {
            // The casters' answers are peers' data: whatever they hold, the round that asked goes on.
            try { return await ResolveOnceAsync(height); }
            catch (Exception ex)
            {
                CasterLogUtility.Log($"HELD-CLAIM: h={height} not resolved: {ex.GetType().Name}: {ex.Message}", "CERT");
                return false;
            }
        }

        private static async Task<bool> ResolveOnceAsync(long height)
        {
            var tip = Globals.LastBlock;
            if (tip == null || height != tip.Height + 1 || string.IsNullOrEmpty(Globals.ValidatorAddress)) return false;
            var committee = ConsensusCertificateVerifier.AttestorSetForHeight(height);
            var required = ConsensusCertificateVerifier.RequiredAttestationsForHeight(height);
            var self = Globals.ValidatorAddress;
            if (committee.Count == 0 || required <= 0 || required == int.MaxValue || !committee.Contains(self)) return false;

            var answers = new Dictionary<string, Answer?>(StringComparer.Ordinal) { [self] = Own(height, asKept: true) };
            var peers = Globals.BlockCasters.ToList().Where(p => p.ValidatorAddress != null && p.ValidatorAddress != self && committee.Contains(p.ValidatorAddress))
                .GroupBy(p => p.ValidatorAddress!, StringComparer.Ordinal).Select(g => g.First()).ToList();
            foreach (var (address, answer) in await Task.WhenAll(peers.Select(async p => (p.ValidatorAddress!, await AskPeer(p, height, TimeSpan.FromSeconds(3))))))
                answers[address] = answer;

            var claims = new Dictionary<string, string?>(StringComparer.Ordinal);
            var bodies = new Dictionary<string, Block>(StringComparer.Ordinal);
            // Every signer's copy of a block (this caster's own first), with the attestation it came with.
            var copies = new Dictionary<string, List<(string Member, Block Block)>>(StringComparer.Ordinal);
            var unknown = 0;
            foreach (var member in committee)
            {
                answers.TryGetValue(member, out var answer);
                var proven = member == self ? answer?.Hash ?? "" : Proven(member, answer, height, tip);
                if (proven == null) { unknown++; continue; }
                claims[member] = proven;
                if (proven.Length == 0 || !Extends(answer?.Block, proven, height, tip)) continue;
                bodies.TryAdd(proven, answer!.Block!);
                if (!copies.TryGetValue(proven, out var of)) copies[proven] = of = new();
                of.Insert(member == self ? 0 : of.Count, (member, answer.Block!));
            }

            // A block's time is known only from the block itself, in hand: every other member's claim counted above came with its.
            var stamps = bodies.ToDictionary(kv => kv.Key, kv => kv.Value.Timestamp, StringComparer.Ordinal);
            // From the V2 height a block is given up on the members' signed texts alone, as its certificate would judge them.
            HashSet<string>? witnessed = null;
            List<AttestationWitness>? ownWitnesses = null;
            if (ConsensusMessageFormatter.NamesTheChainAt(height))
                (witnessed, ownWitnesses) = WitnessedDead(self, claims, bodies,
                    answers.Where(kv => kv.Value != null && committee.Contains(kv.Key)).SelectMany(kv => WitnessesIn(kv.Key, kv.Value!)), height);
            var heard = copies.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<CasterAttestation>)kv.Value.Where(c => c.Member != self)
                .Select(c => AttestationIn(c.Member, answers[c.Member]!)).ToList(), StringComparer.Ordinal);
            // The same rule as FinishInHandAsync, for signatures whose push did not arrive: they came with the answers.
            var others = SigningRecord.Refusal(height) != null ? new() : copies.Select(kv => (Hash: kv.Key, Counted: LacksOnlyThis(kv.Value, heard[kv.Key])))
                .Where(b => b.Counted != null).ToDictionary(b => b.Hash, b => b.Counted!, StringComparer.Ordinal);
            var decision = Decide(self, claims, unknown, required, new HashSet<string>(bodies.Keys, StringComparer.Ordinal), stamps,
                witnessed == null ? VerifierOf(bodies, height) : null, witnessed, others.Keys.ToHashSet(StringComparer.Ordinal));
            if (decision.ReleaseOwn && claims.TryGetValue(self, out var mine) && !string.IsNullOrEmpty(mine))
                AttestationGuard.Release(height, mine, ownWitnesses);
            if (decision.Step != Step.Resume) return false;
            CasterLogUtility.Log($"HELD-CLAIM: h={height} offering again block {decision.Hash![..Math.Min(16, decision.Hash.Length)]} signed before the casters stopped.", "CERT");
            // Signed again (or for the first time) through the round's own certificate collector: the same checks, the same
            // one-block-per-height claim, and the casters' signatures gathered as for any round's block. A copy this node's
            // check refuses leaves the next signer's to try; without enough signatures no other copy helps.
            var held = others.GetValueOrDefault(decision.Hash!) ?? heard[decision.Hash!];
            foreach (var (member, block) in copies[decision.Hash!])
            {
                if (await ConsensusCertificateHelper.WhyNotSign(block, thisCopy: member != self) != null) continue;
                if (!await ConsensusCertificateHelper.TryAttachCertificateAsync(block, block.Validator, maxPollRounds: 8, held)) break;
                await Commit(block);
                break;
            }
            return Globals.LastBlock.Height >= height;
        }

        /// <summary>The others' attestations in hand when a block, by one of its copies, lacks only this caster's; else null.</summary>
        private static IReadOnlyList<CasterAttestation>? LacksOnlyThis(List<(string Member, Block Block)> copies, IReadOnlyList<CasterAttestation> heard)
        {
            foreach (var (_, block) in copies)
            {
                try { if (ConsensusCertificateHelper.LacksOnlyThisCaster(block, heard, out var counted)) return counted; }
                catch { }   // a peer's copy this node cannot judge
            }
            return null;
        }
    }
}
