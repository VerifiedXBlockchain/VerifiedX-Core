using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight a slashed validator signs no Bitcoin report. A member of an epoch's stored signer set slashed by a
    /// block below the one carrying a report (read as of that block's parent) counts for nothing, while the two thirds the
    /// report needs stay those of the whole stored set; and an epoch's set, drawn at its first block from the active validators
    /// or from the seats, leaves out an address slashed below that block. Below the gate a slash changes none of it. Reports
    /// are judged by TransactionValidatorService.VerifyTX and applied by StateData.UpdateTreis, which also stores the sets.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcReportSlashedSignerTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly (long Burn, long SeatPopulation, long SeatRoles, long ChangePoint) _prior =
            (Globals.SlashBurnHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);

        public BtcReportSlashedSignerTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
        }

        public override void Dispose()
        {
            (Globals.SlashBurnHeight, Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = _prior;
            base.Dispose();
        }

        private static AttestationMetaRow Meta => BtcAttestStore.GetMeta()!;

        private BtcReport Forward(long block) =>
            Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(block), block, _btc.HeaderHexes(Meta.TipHeight + 1, _btc.Tip), 0));

        /// <summary>The bond of <paramref name="v"/> slashed by the block at <paramref name="height"/>, as the burn writes it.</summary>
        private static void SlashedBy(V v, long height)
        {
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                .Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            ValidatorBond.MarkSlashed(v.Address, height, null);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASlashedSignersSignature_CountsForNothingFromTheBlockAfterItsSlash_AndTheTwoThirdsStayTheSets(bool gateSet)
        {
            Globals.SlashBurnHeight = gateSet ? H1 : long.MaxValue;
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Pay(vault.Script, 50_000));
            _btc.MineEmpty(3);
            Assert.Equal(4, BtcAttestStore.SignerSet(0)!.Addresses.Count);
            Assert.Equal(3, BtcAttestRules.RequiredSignatures(4));

            var slashed = Signers[0];
            SlashedBy(slashed, H1 + 2);
            var withSlashed = Signed(Forward(at), new[] { Signers[0], Signers[1], Signers[2] });
            var everyone = Signed(Forward(at), Signers);
            var without = Signed(Forward(at), new[] { Signers[1], Signers[2], Signers[3] });

            // The slash's own block judges the report against its parent: the signature still counts.
            var (ownBlock, ownWhy) = await Verify(withSlashed, H1 + 2);
            Assert.True(ownBlock, ownWhy);

            // From the block after it, under the gate, it counts for nothing; the report still needs three of the four.
            var (after, afterWhy) = await Verify(withSlashed, H1 + 3);
            Assert.Equal(!gateSet, after);
            if (gateSet) Assert.Contains("2 signature(s) count, and 1 more from slashed signers count for nothing; 3 of 4 are required", afterWhy);
            var (all, allWhy) = await Verify(everyone, H1 + 3);
            Assert.True(all, allWhy);                                                   // three that count
            var (others, othersWhy) = await Verify(without, H1 + 3);
            Assert.True(others, othersWhy);

            // Two of the four slashed: no report of this epoch can pass, however many sign; in the slash's own block it still can.
            if (gateSet)
            {
                SlashedBy(Signers[1], H1 + 5);
                var (two, twoWhy) = await Verify(everyone, H1 + 6);
                Assert.False(two);
                Assert.Contains("2 signature(s) count, and 2 more from slashed signers count for nothing; 3 of 4 are required", twoWhy);
                var (atSlash, atSlashWhy) = await Verify(everyone, H1 + 5);
                Assert.True(atSlash, atSlashWhy);
            }

            // Applied as judged: the refused report moves nothing, the other one is taken.
            await Apply(H1 + 3, withSlashed);
            Assert.Equal(gateSet ? Checkpoint : _btc.Tip, Meta.TipHeight);
            if (gateSet)
            {
                await Apply(H1 + 4, without);
                Assert.Equal(_btc.Tip, Meta.TipHeight);
            }
            Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).HeldSats);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnEpochsSigners_DrawnFromTheActiveValidators_LeaveOutOneSlashedBelowItsFirstBlock(bool gateSet)
        {
            Globals.SlashBurnHeight = gateSet ? H1 : long.MaxValue;
            await Start();
            var next = H1 + BtcAttestRules.EpochBlocks;
            SlashedBy(Signers[3], next - 1);
            await Apply(next);
            var set = BtcAttestStore.SignerSet(1)!.Addresses;
            Assert.Equal(gateSet, !set.Contains(Signers[3].Address));
            Assert.Equal(gateSet ? 3 : 4, set.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnEpochsSigners_DrawnFromTheSeats_LeaveOutASeatSlashedBelowItsFirstBlock_BeforeAnyChangePointEjectsIt(bool gateSet)
        {
            var next = H1 + BtcAttestRules.EpochBlocks;
            Globals.SeatPopulationHeight = H1;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatRolesHeight = next;
            Globals.SlashBurnHeight = gateSet ? H1 : long.MaxValue;
            await Start();

            var seats = Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = ValidatorSeats.ChangePointAtOrBelow(next - 1), Members = seats, Reference = 4 });
            var slashed = Signers[2];
            SlashedBy(slashed, next - 1);
            await Apply(next);

            var set = BtcAttestStore.SignerSet(1)!.Addresses;
            Assert.Equal(gateSet ? seats.Where(a => a != slashed.Address).ToList() : seats, set);
        }
    }
}
