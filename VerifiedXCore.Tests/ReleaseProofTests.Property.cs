using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Rule D spec 7.2 test 3: honest casters running the real resolver decision (HeldClaimResolver.WitnessedDead and
    /// Decide), the release (AttestationGuard.Release) and the guard (AttestationGuard.SignFor), each with its own claim
    /// store and key, beside Byzantine casters. Three blocks at one height on one parent, with times drawn so that ties
    /// occur; delivery is arbitrary and old texts are delivered again. After every step:
    /// I-1, no honest caster has two texts the evidence predicate (spec 4.1) calls slashable;
    /// I-10, no honest caster has more than five texts at the height;
    /// I-2 (with the release proof required), whenever two blocks have certificates that count at quorum on the production
    /// fork-choice count, some member has a slashable pair.
    /// Most runs give the Byzantine members the strategy that is never slashable (true times, every block it signed named,
    /// only texts that count: the shapes of the model's M-2 and of the fallback gap), so I-2 holds only if the certificate
    /// refuses them; the rest sign any parseable text. Honest entries carry the proof they stored; a Byzantine entry carries
    /// lists drawn from every text signed so far, unfiltered. The controls run the same casters against a certificate
    /// count known to be wrong (the fallback, and the release proof one witness short) and require the I-2 check to fire.
    /// </summary>
    public partial class ReleaseProofTests
    {
        private const int Runs = 9;
        private const int Steps = 30;

        /// <summary>The certificate count a run's forks are judged on.</summary>
        public enum Count
        {
            /// <summary>Production: ForkChoiceUtility.CountValidCertWeight with the release proof required.</summary>
            Production,
            /// <summary>Control: below ReleaseProofHeight (the fallback, spec 6), where I-2 is known to fail.</summary>
            Fallback,
            /// <summary>Control: the production count with the release proof's quorum one short.</summary>
            ProofOneShort,
        }

        [Theory]
        [InlineData(3, 1, Count.Production)]
        [InlineData(3, 2, Count.Production)]
        [InlineData(4, 1, Count.Production)]
        [InlineData(4, 2, Count.Production)]
        [InlineData(5, 1, Count.Production)]
        [InlineData(5, 2, Count.Production)]
        [InlineData(3, 1, Count.Fallback)]
        [InlineData(5, 2, Count.Fallback)]
        [InlineData(3, 1, Count.ProofOneShort)]
        [InlineData(5, 2, Count.ProofOneShort)]
        public async Task HonestCastersFollowingTheResolver_SignNoSlashablePair_AndEveryCountedForkHasOne(int size, int byzantine, Count count)
        {
            await StartTheChain(size);
            if (count == Count.Fallback) Globals.ReleaseProofHeight = long.MaxValue;
            InsertAccounts();
            var (releases, resigns, forks, unaccountable) = (0, 0, 0, 0);
            for (var run = 0; run < Runs; run++)
            {
                var rng = new Random(20261209 + 1000 * size + 100 * byzantine + 10 * run + (int)count);
                _stores.Clear();
                var byz = _members.OrderBy(_ => rng.Next()).Take(byzantine).ToHashSet();
                var unslashable = count != Count.Production || run % 3 != 2;
                var blocks = Enumerable.Range(0, 3).Select(_ => At(1 + rng.Next(3), variant: true)).ToList();
                var signed = new List<SignedText>();
                var counted = new Dictionary<string, bool>(StringComparer.Ordinal);
                var forked = false;
                for (var step = 0; step < Steps; step++)
                {
                    // Each member first signs once, so the height starts split; then the members act in random order.
                    var m = step < size ? _members[step] : _members[rng.Next(size)];
                    if (byz.Contains(m))
                    {
                        var text = unslashable ? UnslashableText(m, blocks, signed, rng) : RandomText(m, blocks, rng);
                        if (text != null) signed.Add(text);
                    }
                    else
                    {
                        var released = ReleasesAt(blocks[0].Height, m);
                        if (step < size) SignAs(m, blocks[rng.Next(blocks.Count)], signed);
                        else HonestStep(m, blocks, signed, rng);
                        releases += ReleasesAt(blocks[0].Height, m) - released;
                    }
                    var where = $"committee of {size}, {byzantine} Byzantine ({(unslashable ? "unslashable" : "random")}), {count}, run {run}, step {step}";
                    foreach (var honest in _members.Where(x => !byz.Contains(x)))
                    {
                        var own = signed.Where(t => t.Signer == honest).ToList();
                        Assert.True(own.Count <= AttestationV2.MaxGaveUp + 1, $"I-10 {where}: {own.Count} texts");
                        Assert.True(!TemporarySlashableSigners(own).Any(), $"I-1 {where}: honest {honest.Address} signed a slashable pair:\n" + Dump(own));
                    }
                    if (forked) continue;
                    var certified = blocks.Where(b => Certified(b, signed, byz, counted, count, rng)).ToList();
                    if (certified.Count < 2) continue;
                    forks++;
                    forked = true;     // the run's fork is judged once; what follows only adds texts to it
                    if (TemporarySlashableSigners(signed).Any()) continue;
                    unaccountable++;
                    Assert.True(count != Count.Production, $"I-2 {where}: {certified.Count} blocks certified and nobody is slashable:\n" + Dump(signed));
                }
                resigns += signed.Count(t => t.Honest && t.Fields.GaveUp.Count > 0);
            }
            // Not vacuous: honest casters gave blocks up and signed later ones in every configuration.
            Assert.True(releases > 0 && resigns > 0, $"releases {releases}, honest re-signs {resigns}, forks {forks}");
            if (count == Count.Production && byzantine == 2) Assert.True(forks > 0, $"no certified fork was reached with two Byzantine members (releases {releases}, honest re-signs {resigns})");
            // The controls: the I-2 check fires when the certificate count is known to be wrong.
            if (count != Count.Production) Assert.True(unaccountable > 0, $"{count}: the I-2 check never fired ({forks} forks, releases {releases})");
        }

        /// <summary>How many blocks <paramref name="m"/> has given up at the height: its claims there less the last, and the last when released.</summary>
        private int ReleasesAt(long height, V m)
        {
            if (!_stores.TryGetValue(m.Address, out var store)) return 0;
            var claims = store.Load()?.SingleOrDefault(r => r.Id == height)?.Claims;
            return claims == null ? 0 : claims.Count - 1 + (claims[^1].Released ? 1 : 0);
        }

        /// <summary>
        /// An honest caster's step: either the round offers it a block (it signs whatever the guard lets it), or it runs the
        /// resolver's decision on a random part of what has been signed, gives its block up when that says so, and signs
        /// the block it resumes.
        /// </summary>
        private void HonestStep(V m, List<VfxBlock> blocks, List<SignedText> signed, Random rng)
        {
            if (rng.Next(3) == 0)
            {
                SignAs(m, blocks[rng.Next(blocks.Count)], signed);
                return;
            }
            var delivered = signed.Where(_ => rng.NextDouble() < 0.75)
                .Select(t => new AttestationWitness { CasterAddress = t.Signer.Address, Text = t.Text, Signature = t.Signature }).ToList();
            // Each member's answer: one of its delivered texts that names its block as made (an old one as often as not), or none.
            string? ClaimOf(V member)
            {
                var answers = signed.Where(t => t.Signer == member && NamesItsBlock(t.Fields, blocks) && delivered.Any(w => w.Text == t.Text)).ToList();
                return answers.Count == 0 ? null : answers[rng.Next(answers.Count)].Fields.Block;
            }
            var decision = Resolve(m, blocks, signed, delivered, ClaimOf);
            if (decision.Step == HeldClaimResolver.Step.Resume)
                SignAs(m, blocks.Single(b => b.Hash == decision.Hash), signed);
        }

        /// <summary>
        /// A Byzantine caster's text: any of the blocks, at its own time or (as a witness only) any other; naming any of the
        /// other blocks at its true time or any other, within what parses (an entry's time is below the text's own).
        /// </summary>
        private SignedText RandomText(V m, List<VfxBlock> blocks, Random rng)
        {
            var b = blocks[rng.Next(blocks.Count)];
            if (rng.Next(2) == 0) return Byzantine(m, b, b.Timestamp);                  // a plain second signature
            var time = rng.Next(3) == 0 ? _base + rng.Next(0, 5) : b.Timestamp;
            var gaveUp = blocks.Where(x => x != b && rng.Next(2) == 0)
                .Select(x => (x.Hash, Time: rng.Next(2) == 0 ? x.Timestamp : _base + rng.Next(-1, 4)))
                .Where(e => e.Time > 0 && e.Time < time).ToArray();
            return Byzantine(m, b, time, gaveUp);
        }

        /// <summary>
        /// A Byzantine caster that is never slashable (the model's M-2 and fallback shapes): its first text is over any block,
        /// and each later one over a block made after every block it signed, naming each of them at its true time, with no
        /// release. Every text it signs names its block as made, so each would count. Null when no such block is left.
        /// </summary>
        private SignedText? UnslashableText(V m, List<VfxBlock> blocks, List<SignedText> signed, Random rng)
        {
            var mine = blocks.Where(b => signed.Any(t => t.Signer == m && t.Fields.Block == b.Hash)).ToList();
            var later = blocks.Where(b => mine.All(x => x.Timestamp < b.Timestamp)).ToList();
            if (later.Count == 0 || mine.Count > AttestationV2.MaxGaveUp) return null;
            var b = later[rng.Next(later.Count)];
            return Byzantine(m, b, b.Timestamp, mine.Select(x => (x.Hash, x.Timestamp)).ToArray());
        }

        /// <summary>
        /// Whether <paramref name="b"/> can be given a certificate that counts at quorum from what has been signed: for each
        /// member, the first of its texts naming the block as made that the count takes alone. An honest member's text carries
        /// the proof its guard stored with it; a Byzantine member's named text is tried with lists drawn from every text signed
        /// so far (its own, texts over the given-up block or naming it, forged ones), in any order and of any length, never
        /// filtered by the rule under test. The whole certificate is then counted as <paramref name="count"/> says.
        /// </summary>
        private bool Certified(VfxBlock b, List<SignedText> signed, ISet<V> byz, Dictionary<string, bool> counted, Count count, Random rng)
        {
            var q = Quorum;
            var entries = new List<CasterAttestation>();
            foreach (var m in _members)
            {
                foreach (var t in signed.Where(t => t.Signer == m && t.Fields.Block == b.Hash && NamesItsBlock(t.Fields, new[] { b })))
                {
                    var proofs = t.Fields.GaveUp.Count == 0 || !byz.Contains(m)
                        ? new List<List<AttestationWitness>?> { t.Proof }
                        : Enumerable.Range(0, 3).Select(_ => (List<AttestationWitness>?)AdversarialProof(t, signed, rng)).ToList();
                    CasterAttestation? taken = null;
                    foreach (var proof in proofs)
                    {
                        var entry = EntryOf(t, proof);
                        var key = b.Hash + "|" + t.Text + "|" + string.Join(",", entry.Proof?.Select(w => w.CasterAddress + ":" + w.Text + ":" + w.Signature) ?? Array.Empty<string>());
                        if (!counted.TryGetValue(count + key, out var ok))
                        {
                            Certify(b, new[] { entry });
                            counted[count + key] = ok = Weight(b, count) == 1;
                        }
                        if (ok) { taken = entry; break; }
                    }
                    if (taken == null) continue;
                    entries.Add(taken);
                    break;
                }
            }
            if (entries.Count < q) return false;
            Certify(b, entries);
            return Weight(b, count) >= q;
        }

        /// <summary>A proof an adversary could attach: texts drawn from all signed at the height, shuffled, of any length up to past what is read, at times with a forged one.</summary>
        private List<AttestationWitness> AdversarialProof(SignedText t, List<SignedText> signed, Random rng)
        {
            var pool = signed.Select(w => new AttestationWitness { CasterAddress = w.Signer.Address, Text = w.Text, Signature = w.Signature }).ToList();
            if (rng.Next(4) == 0)
            {
                var victim = _members[rng.Next(_members.Count)];
                pool.Add(new AttestationWitness { CasterAddress = victim.Address, Text = signed[rng.Next(signed.Count)].Text, Signature = t.Signature });
            }
            var read = AttestationV2.MaxGaveUp * (_members.Count - 1);
            return pool.OrderBy(_ => rng.Next()).Take(rng.Next(1, read + 4)).ToList();
        }

        /// <summary>
        /// The certificate weight of <paramref name="b"/> on the count under test: production fork choice, or (control) the
        /// production count with the judges' quorum one short. The fallback is production fork choice below the gate.
        /// </summary>
        private static int Weight(VfxBlock b, Count count)
        {
            if (count != Count.ProofOneShort) return ForkChoiceUtility.CountValidCertWeight(b);
            var v2 = new Dictionary<string, CasterAttestation>(StringComparer.Ordinal);
            using (ConsensusCertificateVerifier.JudgingFromV2(b))
            {
                var expected = AttestationV2.ExpectedFor(b);
                var judges = ReleaseProof.JudgesAt(b, expected?.Committee);
                ConsensusCertificateVerifier.CountV2(b.ConsensusCertificate!.Attestations, ConsensusCertificateVerifier.AttestorSetFor(b), expected,
                    judges == null ? null : judges with { Required = judges.Required - 1 }, int.MaxValue, v2);
            }
            return v2.Count;
        }

        private string Dump(IEnumerable<SignedText> signed) => string.Join("\n", signed.Select(t =>
            $"{(t.Honest ? "honest" : "byzantine")} {_members.IndexOf(t.Signer)}: block {t.Fields.Block[..8]} time {t.Fields.Time - _base} gave up [" +
            string.Join(",", t.Fields.GaveUp.Select(g => $"{g.Hash[..8]}@{g.Time - _base}")) + "]"));
    }
}
