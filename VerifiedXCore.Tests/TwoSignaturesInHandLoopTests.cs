using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The node's own casting loop, run by the casters of one committee over one height. A producer can give some casters a
    /// sound copy of its block and others a copy they refuse, under one hash. A height at which two casters signed a block
    /// does not wait for a silent caster: one that signed nothing takes their block, checks it, signs it, and all end on it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TwoSignaturesInHandLoopTests : ClusterGround
    {
        private static readonly long NextHeight = Tip + 1;
        private readonly ITestOutputHelper _out;
        public TwoSignaturesInHandLoopTests(ITestOutputHelper output) => _out = output;

        private string _sound = "", _damaged = "";
        private VfxBlock _block = null!;
        private List<string?> _others = new();

        /// <summary>The first producer's block in a sound copy and a damaged one, and a plain block of each producer after it.</summary>
        private async Task<ClusterSetup> Blocks(bool namesTheChain = true, int casters = 5, bool asWritten = false)
        {
            var setup = await NewSetup(producers: 3, namesTheChain, casters, asWritten);
            var now = TimeUtil.GetTime();
            _block = BlockBy(Producers[0], now, null, Payment(Casters[0].Address));
            (_sound, _damaged) = (JsonConvert.SerializeObject(_block), JsonConvert.SerializeObject(Damaged(_block)));
            _others = Producers.Skip(1).Select((p, i) => (string?)JsonConvert.SerializeObject(BlockBy(p, now + 1 + i, null))).ToList();
            return setup;
        }

        /// <summary>Runs the casters that are up until all of <paramref name="until"/> have the height; the first producer serves <paramref name="first"/> by caster.</summary>
        private async Task<bool> Reach(CasterCluster cluster, Func<int, string> first, int seconds, params int[] until)
        {
            cluster.Serves = (producer, caster) => producer == 0 ? first(caster) : _others[producer - 1];
            cluster.Cast();
            var watch = Stopwatch.StartNew();
            var passed = await cluster.Reaches(NextHeight, TimeSpan.FromSeconds(seconds), until);
            _out.WriteLine($"{(passed ? "passed" : "held")} after {watch.Elapsed.TotalSeconds:0.0} s");
            foreach (var i in cluster.Up) _out.WriteLine($"caster {i}: tip {cluster.At(i).Height} {cluster.At(i).Hash[..8]}, signed {cluster.SignedAt(i, NextHeight)?[..8] ?? "nothing"}");
            ClusterLogs.Write(cluster);
            return passed;
        }

        /// <summary>The two that signed the first block cannot sign another: the height ends on it, whatever the others' round had chosen.</summary>
        private void AllOnTheFirstBlock(CasterCluster cluster, params int[] casters) =>
            Assert.All(casters, i => Assert.Equal((NextHeight, _block.Hash), cluster.At(i)));

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TwoSoundCopiesTwoDamagedOnes_AndASilentCaster_TheHeightPasses(bool namesTheChain)
        {
            var setup = await Blocks(namesTheChain);
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            Assert.True(await Reach(cluster, caster => caster < 2 ? _sound : _damaged, 60, 0, 1, 2, 3), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1, 2, 3);
        }

        /// <summary>
        /// From the height a block commits to its transactions as they are written, a round takes the first producer's block, a full one too,
        /// where every caster is served it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhereABlockCommitsToItsTransactionsAsWritten_TheFirstProducersIsTaken(bool full)
        {
            var setup = await Blocks(asWritten: true);
            if (full) _sound = JsonConvert.SerializeObject(_block = LargestBlock());
            Assert.True(_block.HasItsRoot());
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            Assert.True(await Reach(cluster, _ => _sound, 60, 0, 1, 2, 3), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1, 2, 3);
        }

        /// <summary>
        /// A copy that does not have its block's root is not taken from the producer that serves it: two casters are without the block,
        /// and the height passes all the same, on one block, for as many casters as a certificate needs. The fourth can have named another
        /// winner in the round that passed: it is then without that round's block until it downloads it, which these casters don't.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TwoSoundCopiesTwoWithoutTheirRoot_AndASilentCaster_TheHeightPasses(bool asWritten)
        {
            var setup = await Blocks(asWritten: asWritten);
            var copy = JsonConvert.DeserializeObject<VfxBlock>(_damaged)!;
            if (!asWritten) copy.Transactions.Last().Hash = new string('a', 64);
            Assert.False(copy.HasItsRoot());
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            var other = JsonConvert.SerializeObject(copy);
            cluster.Serves = (producer, caster) => producer > 0 ? _others[producer - 1] : caster < 2 ? _sound : other;
            cluster.Cast();
            List<string> Taken() => cluster.Up.Select(i => cluster.At(i)).Where(at => at.Height >= NextHeight).Select(at => at.Hash).ToList();
            for (var i = 0; i < 600 && Taken().Count < 3; i++) await Task.Delay(100);
            ClusterLogs.Write(cluster);
            var taken = Taken();
            Assert.True(taken.Count >= 3, "the height is held");
            Assert.Single(taken.Distinct());
        }

        /// <summary>
        /// No other producer's block can be had, so the two that refused their copy have nothing else to sign, and the signers'
        /// answers come without a signature: only a round that begins with the signatures pushed before finishes the block.
        /// </summary>
        [Fact]
        public async Task NoOtherBlockCanBeHad_ARoundBeginsWithTheSignedOne()
        {
            var setup = await Blocks();
            _others = new() { null, null };
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            cluster.Answers = async (_, _, path, itself) =>
            {
                var (status, body) = await itself();
                if (!path.Contains("GetSignedBlock") || JsonConvert.DeserializeObject<HeldClaimResolver.Answer>(body) is not { } answer) return (status, body);
                (answer.Signature, answer.Text) = (null, null);
                return (status, JsonConvert.SerializeObject(answer));
            };
            Assert.True(await Reach(cluster, caster => caster < 2 ? _sound : _damaged, 60, 0, 1, 2, 3), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1, 2, 3);
        }

        /// <summary>One signature is not two: a caster that alone shows its signature on a block does not keep the others from the round's.</summary>
        [Fact]
        public async Task ABlockOnlyOneCasterSigned_DoesNotKeepTheOthersFromTheRoundsBlock()
        {
            var setup = await Blocks();
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            Assert.True(await Reach(cluster, caster => caster == 3 ? _sound : _damaged, 60, 0, 1, 2), "the height is held");
            var taken = Assert.Single(new[] { 0, 1, 2 }.Select(i => cluster.At(i).Hash).Distinct());
            Assert.Contains(taken, _others.Select(b => JsonConvert.DeserializeObject<VfxBlock>(b!)!.Hash));
        }

        /// <summary>The copy one signer passes on is damaged; the other signer's is sound.</summary>
        [Fact]
        public async Task ASignerThatPassesOnADamagedCopy_TheOtherSignersIsTaken()
        {
            var setup = await Blocks();
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            string Spoiled(string body) => body.Replace(_block.Transactions.Last().Signature, JsonConvert.DeserializeObject<VfxBlock>(_damaged)!.Transactions.Last().Signature);
            cluster.Answers = async (_, to, path, itself) =>
            {
                var (status, body) = await itself();
                return (status, to == 0 && (path.Contains("GetSignedBlock") || path.Contains("RequestBlock")) ? Spoiled(body) : body);
            };
            Assert.True(await Reach(cluster, caster => caster < 2 ? _sound : _damaged, 60, 1, 2, 3), "the height is held");
            AllOnTheFirstBlock(cluster, 1, 2, 3);
        }

        /// <summary>
        /// A block as large, as it is served, as a block may be: a node fills in its transactions' heights when it checks it, and
        /// the copy its signers could then give would be read by nobody. No caster signs it, and the next producer's block is taken.
        /// </summary>
        [Fact]
        public async Task ABlockServedAtTheSizeLimit_IsSignedByNobody_TheNextProducersBlockIsTaken()
        {
            var setup = await Blocks();
            _block = LargestBlock(asServed: true);
            (_sound, _damaged) = (JsonConvert.SerializeObject(_block), JsonConvert.SerializeObject(Damaged(_block)));
            Assert.Equal(PeerReplyLimits.MaxBlockBytes, System.Text.Encoding.UTF8.GetByteCount(_sound));
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            Assert.True(await Reach(cluster, caster => caster < 2 ? _sound : _damaged, 60, 0, 1, 2, 3), "the height is held");
            var taken = Assert.Single(new[] { 0, 1, 2, 3 }.Select(i => cluster.At(i).Hash).Distinct());
            Assert.Contains(taken, _others.Select(b => JsonConvert.DeserializeObject<VfxBlock>(b!)!.Hash));
        }

        /// <summary>With the caster log on, a round is shown on the screen as it goes; a caster without one takes part all the same.</summary>
        [Fact]
        public async Task CastersThatShowTheirRounds_WithoutAConsole_TheHeightPasses()
        {
            var setup = await Blocks();
            setup.ShowsItsRounds = true;
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2);
            Assert.True(await Reach(cluster, _ => _sound, 60, 0, 1, 2), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1, 2);
        }

        /// <summary>The largest block that is taken, in the copy its signers fill in and pass on.</summary>
        [Fact]
        public async Task TheLargestBlockThatIsTaken_IsTakenFromItsSignersToo()
        {
            var setup = await Blocks();
            _block = LargestBlock();
            (_sound, _damaged) = (JsonConvert.SerializeObject(_block), JsonConvert.SerializeObject(Damaged(_block)));
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            Assert.True(await Reach(cluster, caster => caster < 2 ? _sound : _damaged, 60, 0, 1, 2, 3), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1, 2, 3);
        }

        /// <summary>
        /// A block of the reward alone, whose producer chose a text in it: a space at the end of the reward's hash, which the block's
        /// hash covers, is passed on with the block.
        /// </summary>
        [Fact]
        public async Task ASoundCopyWithASpaceAtTheEndOfAText_IsPassedOnAsItIs()
        {
            var setup = await Blocks();
            _block.Transactions = _block.Transactions.Take(1).ToList();
            _block.NumOfTx = 1;
            _block.Transactions[0].Hash += " ";
            _block.MerkleRoot = _block.MerkleRootOf();
            _block.Hash = _block.GetBlockHash();
            _block.ValidatorSignature = SignatureService.CreateSignature(_block.Hash, Producers[0].Key, Producers[0].Pub);
            var damaged = Relayed(_block);
            damaged.Transactions[0].Amount = 1M;   // no reward is paid at this height
            (_sound, _damaged) = (JsonConvert.SerializeObject(_block), JsonConvert.SerializeObject(damaged));
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            Assert.True(await Reach(cluster, caster => caster < 2 ? _sound : _damaged, 60, 0, 1, 2, 3), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1, 2, 3);
        }

        /// <summary>A copy that is longer when it is written again than any caster reads is signed by nobody: the next producer's block is taken.</summary>
        [Fact]
        public async Task ASoundCopyThatGrowsWhenItIsPassedOn_TheNextProducersBlockIsTaken()
        {
            var setup = await Blocks();
            var copy = JsonConvert.DeserializeObject<VfxBlock>(_sound)!;
            copy.StateRoot = "@@long@@";
            var sound = JsonConvert.SerializeObject(copy).Replace("@@long@@", "x" + new string('\u0085', 32_700) + "x");
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3);
            Assert.True(await Reach(cluster, caster => caster < 2 ? sound : _damaged, 60, 0, 1, 2, 3), "the height is held");
            var taken = Assert.Single(new[] { 0, 1, 2, 3 }.Select(i => cluster.At(i).Hash).Distinct());
            Assert.Contains(taken, _others.Select(b => JsonConvert.DeserializeObject<VfxBlock>(b!)!.Hash));
        }

        /// <summary>All five answer; one helped two others to agree on the block, then the other two on the next, and shows no signature.</summary>
        [Fact]
        public async Task ACasterThatAgreesWithEverybodyAndShowsNoSignature_TheHeightPasses()
        {
            var setup = await Blocks();
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2, 3, 4);
            cluster.Answers = async (from, to, path, itself) =>
                from != 4 && to != 4 ? await itself()
                : path.Contains("SubmitAttestation") ? (200, "") : path.Contains("GetAttestations") ? (200, "[]")
                : to == 4 && path.Contains("GetSignedBlock") ? (200, JsonConvert.SerializeObject(new HeldClaimResolver.Answer { Height = NextHeight })) : await itself();
            Assert.True(await Reach(cluster, caster => caster is 0 or 1 or 4 ? _sound : _damaged, 60, 0, 1, 2, 3), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1, 2, 3);
        }

        /// <summary>
        /// Three casters, two signatures needed: one of them signs a block of its own choice and shows it to the others. Were its
        /// signature alone enough for them to add theirs, it would choose every block. The elected producer's block is taken.
        /// </summary>
        [Fact]
        public async Task ThreeCasters_OneSignsABlockOfItsChoice_TheElectedOneIsTaken()
        {
            var setup = await Blocks(casters: 3);
            var chosen = JsonConvert.SerializeObject(BlockBy(Producers[2], TimeUtil.GetTime(), null, Payment(Casters[2].Address, 2.5M)));
            using var cluster = await CasterCluster.Start(setup, 0, 1, 2);
            cluster.Signs(2, chosen);
            var signed = JsonConvert.DeserializeObject<HeldClaimResolver.Answer>((await cluster.Ask(2, "GET", $"/valapi/validator/GetSignedBlock/{NextHeight}")).Body)!;
            var push = JsonConvert.SerializeObject(new SubmitAttestationRequest
            {
                BlockHeight = NextHeight, BlockHash = signed.Hash!, WinnerAddress = signed.Block!.Validator, PrevHash = signed.Block.PrevHash,
                CasterAddress = Casters[2].Address, Signature = signed.Signature!, Text = signed.Text,
            });
            foreach (var to in new[] { 0, 1 }) Assert.Equal(200, (await cluster.Ask(to, "POST", "/valapi/validator/SubmitAttestation", push)).Status);

            Assert.True(await Reach(cluster, _ => _sound, 60, 0, 1), "the height is held");
            AllOnTheFirstBlock(cluster, 0, 1);
        }
    }
}
