using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a node does on a new chain at the launch values the launch check accepts (CustomTestNetHeightsTests.LaunchExample), and at those
    /// it refuses: the first validator starts, block 1 is signed, and the founders produce and prove from the first seeded block.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private static long Launch(string name) => CustomTestNetHeightsTests.LaunchExample[name];

        /// <summary>The rules of a chain at its genesis block, put back at the end.</summary>
        private sealed class LaunchRules : IDisposable
        {
            private readonly (long, long, long, long, long, bool, bool) _prior = (Globals.V4Height, Globals.SlashableMessageV2Height, Globals.VrfSeedHeight,
                Globals.VrfMixHeight, Globals.SeatRollCallHeight, Globals.IsChainSynced, Globals.IsResyncing);

            public LaunchRules()
            {
                Globals.V4Height = Launch(nameof(Globals.V4Height));
                Globals.SlashableMessageV2Height = Launch(nameof(Globals.SlashableMessageV2Height));
                Globals.VrfSeedHeight = Launch(nameof(Globals.VrfSeedHeight));
                Globals.VrfMixHeight = Launch(nameof(Globals.VrfMixHeight));
                Globals.SeatRollCallHeight = Launch(nameof(Globals.SeatPopulationHeight)); // it follows the seats
                VrfSeed.ClearCacheForTests();
            }

            public void Dispose()
            {
                (Globals.V4Height, Globals.SlashableMessageV2Height, Globals.VrfSeedHeight, Globals.VrfMixHeight, Globals.SeatRollCallHeight,
                    Globals.IsChainSynced, Globals.IsResyncing) = _prior;
                SigningRecord.ResetForTests();
                AttestationGuard.ResetForTests();
                VrfSeed.ClearCacheForTests();
            }
        }

        /// <summary>The first validator of a chain has no other to connect to. Only on the block before V4Height it needs none.</summary>
        [Theory]
        [InlineData(1, true)]
        [InlineData(0, false)]
        [InlineData(2, false)]
        public async Task LaunchValues_TheFirstValidatorStartsOnTheGenesisBlock(long v4, bool starts)
        {
            using var rules = new LaunchRules();
            Assert.Equal(starts, v4 == Launch(nameof(Globals.V4Height)));
            Globals.V4Height = v4;
            Globals.LastBlock = new Block { Height = 0 };
            // Without an account nothing is started. The answer tells which of the two ways the start took.
            var answer = await ValidatorService.StartValidating(null!);
            Assert.Equal(starts, answer.StartsWith("Account found and activated", StringComparison.Ordinal));
        }

        /// <summary>Every node of a new chain has just started, so all are held by the restart floor at once wherever texts of the second form are signed.</summary>
        [Theory]
        [InlineData(1, 14)]
        [InlineData(13, 14)]
        [InlineData(14, 1)]
        [InlineData(500, 1)]
        public void LaunchValues_NodesStartedOnTheGenesisBlockSignTheNextOne(long v2, long firstSigned)
        {
            using var rules = new LaunchRules();
            Globals.SlashableMessageV2Height = v2;
            AttestationGuard.UseDatabaseStoreForTests();
            SigningRecord.ResetForTests();
            Globals.LastBlock = new Block { Height = 0 };
            Globals.IsResyncing = false;
            SigningRecord.OnStart(recordExisted: false, _tempRoot, tipAtOpen: -1);
            Globals.IsChainSynced = true;
            SigningRecord.OnSynced(0);

            var heights = Enumerable.Range(1, 20).Select(h => (long)h).Append(500).ToList();
            var refused = heights.Where(h => SigningRecord.Refusal(h) != null).ToList();
            Assert.Equal(heights.Where(h => h >= v2 && h <= SigningRecord.RestartFloorBlocks), refused);
            // The first block from which none is held back again.
            Assert.Equal(firstSigned, refused.Count == 0 ? 1 : refused.Max() + 1);
        }

        /// <summary>
        /// The founders register as late as they may, in the founders' block itself, naming no height, so that block counts. They produce from
        /// the seed's start only when its anchor lies above it, and nobody does while the anchor is a block the chain never had.
        /// </summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(1, false)]
        [InlineData(101, false)]
        [InlineData(500, false)]
        [InlineData(501, true)]
        [InlineData(600, true)]
        public async Task LaunchValues_TheFoundersProduceFromTheFirstSeededBlock(long seed, bool produce)
        {
            using var rules = new LaunchRules();
            Globals.VrfSeedHeight = Globals.VrfMixHeight = seed;
            var later = _late[0];
            await FoundersRegisterInTheirBlock(later);
            var height = Math.Max(seed, Launch(nameof(Globals.VrfSeedHeight)));
            if (height > 501) { await Apply(501); await Apply(height - 1); }

            Assert.All(_old, v => Assert.Equal(produce ? null : VrfSeed.IneligibleReason, VrfSeed.Ineligibility(v.Address, height)));
            if (!produce) return;
            // One who registered after the anchor waits for the next epoch's.
            Assert.Equal(VrfSeed.AnchorHeight(height) > LaterRegisters ? null : VrfSeed.IneligibleReason, VrfSeed.Ineligibility(later.Address, height));

            var previous = BlockchainData.GetBlockByHeight(height - 1)!;
            var founder = _old[0];
            var block = new Block { Height = height, PrevHash = previous.Hash, Validator = founder.Address, Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            Assert.True(BlockVrf.Attach(block, previous, founder.Key.secret.ToString("x")));
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, founder.Key, founder.Pub);
            Assert.False(string.IsNullOrEmpty(block.VrfProof));
            Assert.Null(BlockVrf.Refusal(block, BlockVrf.PreviousOf(block)));
        }

        /// <summary>The seats start inside the first epoch, whose anchor is older than they are, and the next epoch reads them at its own.</summary>
        [Fact]
        public async Task LaunchValues_TheFoundersGoOnProducingOnceTheSeatsHaveStarted()
        {
            using var rules = new LaunchRules();
            var later = _late[0];
            await FoundersRegisterInTheirBlock(later);
            await Apply(501);
            await Apply(600);
            Assert.Equal(10, Members(600).Count);
            foreach (var height in new long[] { 600, 601, 9_140 })
                Assert.All(_old, v => Assert.Null(VrfSeed.Ineligibility(v.Address, height)));

            var next = Launch(nameof(Globals.VrfSeedHeight)) + Globals.VrfEpochBlocks;
            await Apply(7_700, Heartbeats(_old.Append(later)));
            await Apply(7_800);
            await Apply(9_000, Heartbeats(_old.Append(later)));
            await Apply(VrfSeed.AnchorHeight(next));
            Assert.All(_old.Append(later), v => Assert.Null(VrfSeed.Ineligibility(v.Address, next)));
        }

        /// <summary>With the proofs from block 1 on, the first block is neither made nor taken: its seed has no anchor.</summary>
        [Fact]
        public async Task LaunchValues_ProofsFromTheFirstBlockLeaveNoFirstBlock()
        {
            using var rules = new LaunchRules();
            Globals.VrfSeedHeight = Globals.VrfMixHeight = 1;
            ResetForFirstSeats();
            await Apply(0);
            var genesis = BlockchainData.GetBlockByHeight(0)!;
            var founder = _old[0];
            var block = new Block { Height = 1, PrevHash = genesis.Hash, Validator = founder.Address, Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            Assert.NotNull(BlockVrf.PreviousMix(genesis));
            Assert.False(BlockVrf.Attach(block, genesis, founder.Key.secret.ToString("x")));
            (block.VrfProof, block.VrfMix) = ("00", "00");
            Assert.Equal("the seed of its height is not known", BlockVrf.Refusal(block, genesis));
        }

        /// <summary>
        /// A release that pins the anchor and does not ship it runs for a while and then takes no block, unless some producer holds the
        /// record. With the record shipped the first block carries it, and with one that no block may carry there is no first block.
        /// </summary>
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public void LaunchValues_TheChainStartsFromTheAnchorItsReleaseShips(bool shipped, bool casters)
        {
            using var anchored = new AnchoredFromTheStart();
            var anchor = casters ? CasterMembershipStore.BuildGenesisRecord(CasterMembershipStore.GenesisBoundaryMargin) : CustomTestNetHeightsTests.Anchor(32);
            anchored.Pin(anchor, shipped);

            static Block Made(long height)
            {
                var block = new Block { Height = height, Transactions = new List<Transaction>() };
                MembershipChain.AttachPending(block); // as a producer that holds no record itself
                return block;
            }
            var (first, last) = (Made(1), Made(1 + MembershipChain.StartWindowBlocks));
            var carried = shipped && casters;
            Assert.Equal(carried ? anchor.RecordHash : null, first.MembershipRun?.Single().RecordHash);
            Assert.Equal(!shipped || carried, MembershipChain.RunRefusal(first) == null);
            Assert.Equal(!shipped || carried, MembershipChain.RunRefusal(last) == null);
            Assert.Equal(carried, MembershipChain.RunRefusal(Made(last.Height + 1)) == null);
        }

        /// <summary>
        /// The record that replaces a committee extends the chain's, and a node stores it only on the one it holds itself. The casters hold the record
        /// the seeds made at block 0; where the chain began with another one that names the same casters, they hold that one after the first block.
        /// What replaces it takes effect after it, so a first record from a height far ahead leaves the committee as it is until then.
        /// </summary>
        [Theory]
        [InlineData(32, true)]
        [InlineData(33, true)] // the next try's
        [InlineData(1, true)]
        [InlineData(7_841_361, false)]
        public async Task LaunchValues_TheCommitteeCanBeReplaced_WhicheverFirstRecordTheSeedsHeld(long effective, bool atOnce)
        {
            using var anchored = new AnchoredFromTheStart();
            ResetForFirstSeats();
            await Apply(0);
            var seeds = _old.Take(CasterMembershipStore.GenesisMinSeedSignatures).ToList();
            foreach (var seed in seeds) Globals.BootstrapCasterAddresses.Add(seed.Address); // keys of the test's own that may sign as seeds
            try
            {
                CasterMembershipRecord Signed(CasterMembershipRecord record)
                {
                    record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
                    var text = CasterMembershipStore.CanonicalPayload(record);
                    record.Signatures = seeds.Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(text, s.Key, s.Pub) }).ToList();
                    return record;
                }
                var made = Signed(CasterMembershipStore.BuildGenesisRecord(CasterMembershipStore.GenesisBoundaryMargin));
                Assert.True(CasterMembershipStore.TryAppend(made, out var notTaken), notTaken);

                var anchor = CasterMembershipStore.BuildGenesisRecord(effective);
                anchored.Pin(anchor, shipped: true);
                var first = new Block { Height = 1, Hash = $"b1-{Guid.NewGuid():N}", Transactions = new List<Transaction>() };
                MembershipChain.AttachPending(first);
                Assert.Null(MembershipChain.RunRefusal(first));
                Assert.Equal(anchor.RecordHash, first.MembershipRun!.Single().RecordHash);
                MembershipChain.WriteRow(first);
                BlockchainData.GetBlocks().Insert(first);
                Globals.LastBlock = first;

                CasterMembershipStore.FollowChain(MembershipChain.ChainAt(2)!, 2);
                var held = CasterMembershipStore.GetCurrent()!;
                Assert.Equal(anchor.RecordHash, held.RecordHash);
                Assert.Equal(MembershipChain.RecordFor(2)!.RecordHash, held.RecordHash);
                Assert.Equal(1, Globals.CertEnforceHeight); // the casters wait for a certificate wherever a block needs one

                await Apply(39);
                Globals.LastBlock.Timestamp -= 2 * CasterMembershipStore.BootstrapResetMinStallSeconds; // a stall the seeds may end
                var chains = CasterMembershipStore.HeadToExtend()!;
                Assert.Equal(anchor.RecordHash, chains.RecordHash);
                var reset = Signed(new CasterMembershipRecord // as Services.BootstrapResetService makes it
                {
                    RecordSeq = chains.RecordSeq + 1, EffectiveFromHeight = Math.Max(chains.EffectiveFromHeight + 1, 40), PrevRecordHash = chains.RecordHash,
                    ChangeType = CasterMembershipStore.BootstrapResetChangeType, Casters = made.Casters,
                });
                Assert.True(CasterMembershipStore.TryAppend(reset, out var refused), refused);

                var next = new Block { Height = 40, PrevHash = Globals.LastBlock.Hash, Transactions = new List<Transaction>() };
                VreeElection.AttachRecord(next); // as the caster that certifies the block
                Assert.Equal(atOnce ? reset.RecordHash : null, next.MembershipRecord?.RecordHash);
                Assert.Equal(atOnce ? VreeElection.CarriedVerdict.Valid : VreeElection.CarriedVerdict.None, VreeElection.JudgeCarried(next));
            }
            finally
            {
                foreach (var seed in seeds) Globals.BootstrapCasterAddresses.Remove(seed.Address);
                CasterMembershipStore.ClearAllForOperatorReset();
            }
        }

        /// <summary>The membership chain from block 1, as on a new chain, put back at the end.</summary>
        private sealed class AnchoredFromTheStart : IDisposable
        {
            private readonly (long, long, long, long, string, string, long, long) _prior = (Globals.MembershipChainHeight, Globals.MembershipChainStartRequiredHeight,
                Globals.ReportV3RemainderRulesHeight, Globals.MembershipRunFormHeight, Globals.MembershipAnchorRecordHash, Globals.MembershipAnchorRecordJson,
                Globals.VreeActivationHeight, Globals.CertEnforceHeight);

            public AnchoredFromTheStart()
            {
                Globals.MembershipChainHeight = Globals.MembershipChainStartRequiredHeight = Globals.ReportV3RemainderRulesHeight = Globals.MembershipRunFormHeight = 1;
                Globals.VreeActivationHeight = 1;
                Forget();
            }

            private static void Forget()
            {
                MembershipChain.ResetForTests();
                typeof(CasterMembershipStore).GetField("_armed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, false); // as in a node that has just started
                CasterMembershipStore.InvalidateCache();
            }

            /// <summary>A node that starts with a release that pins <paramref name="anchor"/>, and the records it held.</summary>
            public void Pin(CasterMembershipRecord anchor, bool shipped)
            {
                (Globals.MembershipAnchorRecordHash, Globals.MembershipAnchorRecordJson) = (anchor.RecordHash, shipped ? Newtonsoft.Json.JsonConvert.SerializeObject(anchor) : "");
                Forget();
            }

            public void Dispose()
            {
                (Globals.MembershipChainHeight, Globals.MembershipChainStartRequiredHeight, Globals.ReportV3RemainderRulesHeight, Globals.MembershipRunFormHeight,
                    Globals.MembershipAnchorRecordHash, Globals.MembershipAnchorRecordJson, Globals.VreeActivationHeight, Globals.CertEnforceHeight) = _prior;
                Forget();
            }
        }

        private const long LaterRegisters = 480;

        /// <summary>The first 500 blocks at the launch values, the founders registered in block 400 and <paramref name="later"/> in block 480.</summary>
        private async Task FoundersRegisterInTheirBlock(V later)
        {
            ResetForFirstSeats();
            var founders = Launch(nameof(Globals.ValidatorBondGrandfatherHeight));
            Globals.ValidatorBondGrandfatherHeight = founders;
            Globals.SeatAnchorHeight = Launch(nameof(Globals.SeatAnchorHeight));
            Globals.ValidatorBondHeight = Launch(nameof(Globals.ValidatorBondHeight));
            Globals.SeatPopulationHeight = Globals.SeatRolesHeight = Launch(nameof(Globals.SeatPopulationHeight));
            await Apply(0);
            await Apply(1);
            await Apply(founders, _old.Select(v => LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)).ToArray());
            await Apply(founders + 1);
            await Apply(LaterRegisters, LifecycleTx(later, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            await Apply(Globals.ValidatorBondHeight);
        }
    }
}
