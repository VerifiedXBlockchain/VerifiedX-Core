using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-X2: from SeatRolesHeight a Base burn pays out only once two thirds of the seats of P have each signed, from their
    /// own read of Base, what it was (burn, kind, amount, destination, burner, least payout, the seats' change point and the
    /// chain). The signatures ride in a sender-less VBTC_V2_BURN_ATTESTATION; the exit needs a matching one recorded first.
    /// The committee's votes stay, and no longer decide alone.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private sealed class SeatsInForce : IDisposable
        {
            private readonly (long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);
            public SeatsInForce(IEnumerable<V> seats, long rolesHeight)
            {
                Globals.SeatPopulationHeight = 1;
                Globals.SeatChangePointBlocks = 100_000;                     // one set, taken at block 1, for every height here
                Globals.SeatRolesHeight = rolesHeight;
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
                {
                    ChangePointHeight = 1, Members = seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = seats.Count(),
                });
                if (BlockchainData.GetBlockByHeight(0) == null)
                    BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 0, Hash = "genesis-of-the-exit-tests", Transactions = new List<VfxTx>() });
                ConsensusMessageFormatter.ForgetGenesisForTests();
                BurnAttestations.ResetReadsForTests();
            }
            public void Dispose()
            {
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = _prior;
                ConsensusMessageFormatter.ForgetGenesisForTests();
                BurnAttestations.AskSeat = BurnAttestationsAskSeatAsReleased;
            }
        }

        private static readonly Func<string, BurnAttestations.Claim, long, Task<BurnAttestations.SeatSignature?>> BurnAttestationsAskSeatAsReleased = BurnAttestations.AskSeat;
        private static readonly string SeatBurner = "0x" + new string('b', 40);

        private static BurnAttestations.SeatSignature SeatSigns(V seat, BurnAttestations.Claim c, long epoch) => new()
        {
            Signer = seat.Address,
            Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BurnAttestations.Message(c, epoch), seat.Key, seat.Pub),
        };

        private static VfxTx Attested(BurnAttestations.Claim c, IEnumerable<V> seats, long epoch = 1) =>
            BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, BurnAttestations.ToData(c, epoch, seats.Select(s => SeatSigns(s, c, epoch))));

        [Fact]
        public async Task FromTheRolesHeight_AnExitNeedsTwoThirdsOfTheSeatsToAttestItsBurn()
        {
            await Start();
            SeatTheCommittee();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);   // four seats: three must sign
            var exit = Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M));
            await RefusedInBlock(exit, "is not attested");

            var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
            await RefusedInBlock(Attested(claim, Signers.Take(2)), "it needs 3 of 4");
            await RefusedInBlock(Attested(claim, Signers.Take(2).Append(Unfunded)), "is not a seat");
            await RefusedInBlock(Attested(claim, Signers.Take(3), epoch: 2), "change point");
            var otherAmount = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_001, Destination = BtcDest, Burner = SeatBurner };
            var forged = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION,
                BurnAttestations.ToData(claim, 1, Signers.Take(2).Select(s => SeatSigns(s, claim, 1)).Append(SeatSigns(Signers[2], otherAmount, 1))));
            await RefusedInBlock(forged, "not over this burn");

            // Attested for another amount: recorded, but it does not match the exit.
            var other = NewBurn();
            await Mine(Attested(new BurnAttestations.Claim { BurnHash = other, BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner }, Signers.Take(3)));
            await RefusedInBlock(Exit(other, BtcDest, (lockId, vault.Uid, 0.004M)), "not 400000");

            // A refund and a pool unlock are held to the same record: the burner a refund pays, the address a pool unlock credits.
            var refundBurn = NewBurn();
            var burner = "0x" + new string('b', 40);
            await Mine(Attested(new BurnAttestations.Claim { BurnHash = refundBurn, BurnType = BurnAttestations.Refund, AmountSats = 5_000, Burner = burner }, Signers.Take(3)));
            Assert.Null(BurnAttestations.ExitRefusal(BurnAttestations.Refund, refundBurn, 5_000, null, null, burner, Tip + 1));
            Assert.Contains("not 0x", BurnAttestations.ExitRefusal(BurnAttestations.Refund, refundBurn, 5_000, null, null, "0x" + new string('c', 40), Tip + 1));
            Assert.Contains("is not attested", BurnAttestations.ExitRefusal(BurnAttestations.PoolExit, refundBurn, 5_000, Minter.Address, null, null, Tip + 1));

            // Nothing but what Base shows can be recorded first: no attestation without the burner, no least payout but on an
            // exit to Bitcoin. Otherwise a wrong record would hold the burn's one row against the right one.
            var noBurner = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest };
            await RefusedInBlock(Attested(noBurner, Signers.Take(3)), "names the burner");
            var poolWithMinimum = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.PoolExit, AmountSats = 400_000, Destination = Minter.Address, Burner = SeatBurner, MinPayoutSats = 1 };
            await RefusedInBlock(Attested(poolWithMinimum, Signers.Take(3)), "least payout");

            // One attestation of a burn waits in the mempool, however it is wrapped.
            Assert.True(await TransactionData.AddToPool(Attested(claim, Signers.Take(3))));
            Assert.False(await TransactionData.AddToPool(Attested(claim, Signers.Skip(1))));
            TransactionData.GetPool().DeleteAll();

            await Mine(Attested(claim, Signers.Take(3)));
            Assert.Equal(3, BurnAttestations.Row(burn, BurnAttestations.BtcExit)!.Signers.Count);
            await RefusedInBlock(Attested(claim, Signers.Skip(1)), "already attested");
            await Mine(exit);
        }

        [Fact]
        public async Task BelowTheRolesHeight_NothingChanges()
        {
            await Start();
            SeatTheCommittee();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1_000);
            var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
            await RefusedInBlock(Attested(claim, Signers.Take(3)), "roles height");
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
        }

        /// <summary>A seat signs only what its own read of Base shows, and only as a seat of the epoch it is asked for.</summary>
        [Fact]
        public async Task ASeat_SignsOnlyWhatItsOwnReadOfBaseShows()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var priorAddress = Globals.ValidatorAddress;
            var priorSeam = BaseBridgeService.BurnEventsForTests;
            Globals.ValidatorAddress = me.Address;
            var burn = NewBurn();
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "")
                : (false, null, "no such burn");
            try
            {
                var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
                var (signature, refusal) = await BurnAttestations.SignAsync(claim, 1);
                Assert.True(signature != null, refusal);
                Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(me.Address, BurnAttestations.Message(claim, 1), signature!.Signature));

                Assert.Contains("another destination", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = "bc1qelsewhere", Burner = SeatBurner }, 1)).Refusal);
                Assert.Contains("sats burned", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner }, 1)).Refusal);
                Assert.Contains("change point", (await BurnAttestations.SignAsync(claim, 2)).Refusal);
                Assert.Contains("names the burner", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest }, 1)).Refusal);
                Assert.Contains("another burner", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = "0x" + new string('c', 40) }, 1)).Refusal);
                Assert.Contains("one spelling", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = "not-a-burn", BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, 1)).Refusal);

                // A burn Base does not show yet is not asked for again at each request.
                var reads = 0;
                var unknown = NewBurn();
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => { reads++; return (false, null, BaseBridgeService.NotYetOnBase + ": no receipt"); };
                var unknownClaim = new BurnAttestations.Claim { BurnHash = unknown, BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner };
                await BurnAttestations.SignAsync(unknownClaim, 1);
                await BurnAttestations.SignAsync(unknownClaim, 1);
                Assert.Equal(1, reads);

                Globals.ValidatorAddress = Unfunded.Address;
                Assert.Contains("not a seat", (await BurnAttestations.SignAsync(claim, 1)).Refusal);
            }
            finally
            {
                Globals.ValidatorAddress = priorAddress;
                BaseBridgeService.BurnEventsForTests = priorSeam;
            }
        }

        /// <summary>The committee asks every seat, keeps the signatures that check, and has an attestation once two thirds sign.</summary>
        [Fact]
        public async Task TheCommittee_CollectsTheSeatsSignatures_IntoAnAttestationTheChainTakes()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var burn = NewBurn();
            var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.PoolExit, AmountSats = 300_000, Destination = Minter.Address, Burner = SeatBurner };
            BurnAttestations.AskSeat = (seat, c, epoch) =>
            {
                var v = Signers.FirstOrDefault(s => s.Address == seat);
                if (v == null || v == Signers[3]) return Task.FromResult<BurnAttestations.SeatSignature?>(null);   // one seat does not answer
                if (v == Signers[2]) return Task.FromResult<BurnAttestations.SeatSignature?>(SeatSigns(Signers[0], c, epoch)); // one answers with another's
                return Task.FromResult<BurnAttestations.SeatSignature?>(SeatSigns(v, c, epoch));
            };
            Assert.Null(await BurnAttestations.CollectAsync(claim));                       // two good of four: not enough
            BurnAttestations.AskSeat = (seat, c, epoch) => Task.FromResult<BurnAttestations.SeatSignature?>(SeatSigns(Signers.First(s => s.Address == seat), c, epoch));
            var data = await BurnAttestations.CollectAsync(claim);
            Assert.NotNull(data);
            var tx = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, data!);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
        }
    }
}
