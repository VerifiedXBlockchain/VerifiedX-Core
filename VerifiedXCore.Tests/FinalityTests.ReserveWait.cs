using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A reserve's payment waits between two checkpoints the validators signed (Globals.SignedReserveWaitHeight), and they sign none that was dated long before it came. Blocks are
    /// applied and settled as a node does it (BlockValidatorService.ApplyAndSettleAsync), dated as their maker likes; two of the four seats vote when a validator's node votes
    /// (FinalityVoteService.VoteOnceAsync), one votes for whatever the committee makes, and one never does.
    /// </summary>
    public partial class FinalityTests
    {
        private const string ReserveAddress = "xRBXaReserveOfTheseTests", Payee = "RPayeeOfTheseTests";
        private const long Wait = 21 * 3_600 - 300, Hour = 3_600, Block10Minutes = 600;

        /// <summary>The validators' clock.</summary>
        private long _clock = 1_790_000_000;
        private readonly List<Block> _made = new();
        private bool _validatorsUp = true;

        private async Task AsAValidator(bool settleInTurns, Func<Task> act)
        {
            var prior = (Globals.SeatRollCallHeight, Globals.FinalityLeastVotesHeight, Globals.SignedReserveWaitHeight, Globals.ReserveSettlementHeight, Globals.IsChainSynced, FinalityVoteService.LocalKey, FinalityVoteService.Post);
            try
            {
                FinalityVoteRecord.UseMemoryForTests(true);
                SigningRecord.UseMemoryForTests(true);
                SigningRecord.ResetForTests();
                VreeElection.ForgetArrivalsFrom(0);
                Globals.IsChainSynced = true;
                Globals.SeatRollCallHeight = Globals.FinalityLeastVotesHeight = Globals.SignedReserveWaitHeight = 600;
                Globals.ReserveSettlementHeight = settleInTurns ? Globals.SignedReserveWaitHeight : long.MaxValue;
                FinalityVoteService.LocalKey = () => (_seats[0].Address, _seats[0].Key, _seats[0].Pub);
                FinalityVoteService.Post = (_, _) => Task.FromResult<string?>("held");
                OpenTheReserve();
                await act();
            }
            finally
            {
                (Globals.SeatRollCallHeight, Globals.FinalityLeastVotesHeight, Globals.SignedReserveWaitHeight, Globals.ReserveSettlementHeight, Globals.IsChainSynced, FinalityVoteService.LocalKey, FinalityVoteService.Post) = prior;
                FinalityVoteRecord.UseMemoryForTests(false);
                SigningRecord.UseMemoryForTests(false);
            }
        }

        private static void OpenTheReserve() => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = ReserveAddress, Balance = 1_000_000M, StateRoot = "root" });

        /// <summary>The next block, taken at the validators' clock and dated <paramref name="dated"/>, with the votes for a checkpoint thirteen blocks above it.</summary>
        private async Task Next(long dated, params Transaction[] txs)
        {
            var height = Globals.LastBlock.Height + 1;
            var carried = txs.ToList();
            if (height >= 623 && height % 10 == 3 && !txs.Any(tx => tx.TransactionType == TransactionType.FINALITY_VOTES))
            {
                var (source, target) = (Finality.LastJustified()!.Epoch, (height - 13) / 10);
                var signs = _validatorsUp && (await FinalityVoteService.VoteOnceAsync()).StartsWith(FinalityVote.Prefix);
                carried.Add(VotesTx((signs ? new[] { _seats[0], _seats[1], _seats[3] } : new[] { _seats[3] }).Select(s => Vote(s, source, target)).ToArray()));
            }
            var block = new Block { Height = height, Hash = Hex(height), PrevHash = Hex(height - 1), StateRoot = "root" + height, Timestamp = dated, Transactions = carried };
            foreach (var tx in txs) tx.Height = height;
            BlockchainData.GetBlocks().InsertSafe(block);
            _made.Add(block);
            Globals.LastBlock = block;
            VreeElection.NoteArrival(height, _clock, dated);
            Assert.True(await BlockValidatorService.ApplyAndSettleAsync(block));
        }

        /// <summary>A payment of the reserve that unlocks as soon as a block of that date allows.</summary>
        private static Transaction SentIn(long dated)
        {
            var tx = new Transaction { Timestamp = dated, FromAddress = ReserveAddress, ToAddress = Payee, Amount = 5M, Fee = 0.00001M, Nonce = 0, TransactionType = TransactionType.TX, UnlockTime = dated + Wait };
            Assert.Null(ClockRules.ReserveUnlockTimeRefusal(tx, dated));
            tx.UnlockTime--;
            Assert.NotNull(ClockRules.ReserveUnlockTimeRefusal(tx, dated));
            tx.UnlockTime++;
            tx.Nonce = StateData.GetSpecificAccountStateTrei(ReserveAddress)!.Nonce;
            tx.Build();
            tx.Signature = "signed";
            return tx;
        }

        private static bool Settled(Transaction payment) => ReserveTransactions.GetTransactions(payment.Hash)!.ReserveTransactionStatus == ReserveTransactionStatus.Confirmed;

        /// <summary>
        /// While the chain's dates stand a reserve's payment does not come any nearer to settling: below the height it settles by the date of the next block, and from it once the whole wait
        /// lies between two checkpoints the validators signed after it.
        /// </summary>
        [Theory]
        [InlineData(true, 130, false)]
        [InlineData(true, 130, true)]
        [InlineData(true, 700, false)]
        [InlineData(true, 700, true)]                                                                    // however many blocks they make in that time
        [InlineData(false, 130, false)]
        public async Task APaymentInBlocksDatedBackForItsWholeWait_StillWaits(bool rule, int blocks, bool settleInTurns) => await AsAValidator(settleInTurns, async () =>
        {
            if (!rule) Globals.ReserveSettlementHeight = Globals.SignedReserveWaitHeight = long.MaxValue;
            while (Globals.LastBlock.Height < 760) await Next(_clock += Block10Minutes);
            var stands = _clock;
            var payment = SentIn(stands);
            await Next(stands, payment);
            for (var i = 1; i <= blocks; i++)
            {
                _clock = stands + 22 * Hour * i / blocks;
                await Next(stands);
            }
            Assert.False(Settled(payment));
            var signed = Finality.LastJustified()!.Epoch;
            Assert.True(BlockchainData.GetBlockByHeight(FinalityVote.HeightOf(signed))!.Timestamp <= stands);

            await Next(_clock);
            Assert.Equal(!rule, Settled(payment));
            if (!rule) return;

            var right = _clock;
            while (!Settled(payment)) await Next(_clock += Block10Minutes);
            Assert.InRange(_clock - right, Wait, Wait + 2 * 10 * Block10Minutes + 13 * Block10Minutes);
            Assert.Equal(5M, StateData.GetSpecificAccountStateTrei(Payee)!.Balance);
        });

        /// <summary>
        /// Blocks are dated in any way the rules allow and come at any pace, while validators go down and come back. No payment settles before the validators
        /// had its block for the whole wait, but for what a date they sign may be behind. Each node finds the same after each block, one that applies the chain anew from its
        /// store included. Once the dates are right and the validators up, every payment settles.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(2, false)]
        [InlineData(2, true)]
        [InlineData(3, false)]
        [InlineData(3, true)]
        public async Task HoweverACommitteeDatesItsBlocks_APaymentWaitsAsLongAsTheValidatorsSay(int seed, bool settleInTurns) => await AsAValidator(settleInTurns, async () =>
        {
            var random = new Random(seed);
            var came = new Dictionary<string, (Transaction Payment, long At)>();
            var settledAt = new Dictionary<string, long>();
            var (dated, mood) = (_clock, 0);
            async Task Make(long on)
            {
                dated = on;
                var payment = random.Next(8) == 0 ? SentIn(dated) : null;
                if (payment != null) came[payment.Hash] = (payment, _clock);
                await Next(dated, payment == null ? Array.Empty<Transaction>() : new[] { payment });
                if (Globals.LastBlock.Height % 7 == 0) Assert.Equal(DateByEveryPair(), Finality.SignedDateBefore(Wait));
                foreach (var (hash, (tx, at)) in came.Where(c => !settledAt.ContainsKey(c.Key) && Settled(c.Value.Payment)).ToList())
                {
                    settledAt[hash] = Globals.LastBlock.Height;
                    Assert.True(_clock - at >= Wait - TermEnd.UnsignedSeconds, $"settled {_clock - at}s after it came");
                }
            }
            while (Globals.LastBlock.Height < 1_400)
            {
                if (random.Next(25) == 0) mood = random.Next(4);
                if (random.Next(_validatorsUp ? 150 : 40) == 0) _validatorsUp = !_validatorsUp;
                _clock += random.Next(10) == 0 ? random.Next(2 * (int)Hour) : random.Next(900);
                await Make(mood switch
                {
                    0 => _clock,                                                                   // right
                    1 => dated,                                                                    // held
                    2 => dated + Math.Min(1, _clock - dated),                                      // as good as held
                    _ => dated + (long)(random.NextDouble() * (_clock - dated)),
                });
            }
            Assert.NotEmpty(settledAt);
            Assert.True(settledAt.Count < came.Count);
            _validatorsUp = true;
            for (var end = _clock + Wait + 5 * Hour; _clock < end;) { _clock += Block10Minutes; await Next(_clock); }
            Assert.All(came.Values, c => Assert.True(Settled(c.Payment)));

            var live = Rows();
            await StartAnew();
            foreach (var block in _made)
            {
                Assert.True(await StateData.UpdateTreis(block));
                Assert.True(await ReserveService.SettleDue(block));
                if (block.Height % 7 == 0 || settledAt.ContainsValue(block.Height))
                    Assert.Equal(settledAt.Where(s => s.Value <= block.Height).Select(s => s.Key).OrderBy(h => h), settledAt.Keys.Where(h => came[h].Payment.Height <= block.Height && Settled(came[h].Payment)).OrderBy(h => h));
            }
            Assert.Equal(live, Rows());
        });

        /// <summary>The same date, by looking at every pair of signed checkpoints.</summary>
        private static long? DateByEveryPair()
        {
            var signed = DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).FindAll().Where(c => c.Justified && c.Epoch > 60)
                .Select(c => BlockchainData.GetBlockByHeight(FinalityVote.HeightOf(c.Epoch))!.Timestamp).ToList();
            return signed.Where(p => signed.Any(j => j - p >= Wait)).Select(p => (long?)p).Max();
        }

        private static string Rows() => string.Join("\n", ReserveTransactions.GetReserveTransactionsDb()!.FindAll().OrderBy(r => r.Hash, StringComparer.Ordinal).Select(r => $"{r.Hash} {r.ReserveTransactionStatus}")
            .Concat(new[] { ReserveAddress, Payee }.Select(a => StateData.GetSpecificAccountStateTrei(a)!).Select(a => $"{a.Key} {a.Balance} {a.LockedBalance} {a.Nonce}"))
            .Append($"{Finality.LastJustified()!.Epoch} {Finality.LastFinal()!.Epoch}"));

        /// <summary>A node with the same chain in its store and none of its state.</summary>
        private async Task StartAnew()
        {
            var tip = Globals.LastBlock;
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).FindAll().ToList();
            var bonds = _seats.Select(s => ValidatorBond.Row(s.Address)!).ToList();
            DbContext.CloseDB();
            Globals.CustomPath = Path.Combine(_tempRoot, "anew") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            DbContext.Initialize();
            foreach (var set in sets) DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(set);
            foreach (var bond in bonds) DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(bond);
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = Hex(0), Transactions = new List<Transaction>() });
            foreach (var block in _made) BlockchainData.GetBlocks().InsertSafe(block);
            Globals.LastBlock = tip;
            OpenTheReserve();
            await Task.CompletedTask;
        }

        /// <summary>
        /// A validator signs no checkpoint dated more than two hours before it came: by what it noted then, so a chain that stood still since makes no difference, or by its clock when it noted
        /// nothing. Below the height it signs whatever the date.
        /// </summary>
        [Theory]
        [InlineData(7_200, 0, true, 600, true, false)]
        [InlineData(7_200, 0, true, 600, true, true)]
        [InlineData(7_201, 0, true, 600, false, false)]
        [InlineData(7_201, 0, true, 600, false, true)]
        [InlineData(21 * 3_600, 0, true, 600, false, false)]
        [InlineData(21 * 3_600, 0, true, 600, false, true)]
        [InlineData(0, 30 * 3_600, true, 600, true, false)]
        [InlineData(0, 30 * 3_600, true, 600, true, true)]
        [InlineData(0, 7_100, false, 600, true, false)]
        [InlineData(0, 7_100, false, 600, true, true)]
        [InlineData(0, 7_300, false, 600, false, false)]
        [InlineData(0, 7_300, false, 600, false, true)]
        [InlineData(21 * 3_600, 0, true, 611, true, false)]
        [InlineData(21 * 3_600, 0, true, 611, true, true)]
        public async Task AValidatorSignsNoCheckpointDatedLongBeforeItCame(long back, long since, bool noted, long from, bool signs, bool settleInTurns) => await AsAValidator(settleInTurns, async () =>
        {
            Globals.SignedReserveWaitHeight = from;
            Globals.ReserveSettlementHeight = settleInTurns ? from : long.MaxValue;
            _clock = TimeUtil.GetTime() - since;
            while (Globals.LastBlock.Height < 622) await Next(_clock - back);
            if (!noted) VreeElection.ForgetArrivalsFrom(0);
            var vote = await FinalityVoteService.VoteOnceAsync();
            Assert.Equal(signs, vote.StartsWith(FinalityVote.Prefix));
            if (!signs) Assert.Equal("the checkpoint was dated long before it came", vote);
        });

        /// <summary>A node whose store lacks the block of a signed checkpoint cannot tell what settles, and says so instead of settling something else.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANodeWithoutTheBlockOfASignedCheckpoint_SettlesNothing_AndIsMarkedForRepair(bool settleInTurns) => await AsAValidator(settleInTurns, async () =>
        {
            var payment = SentIn(_clock);
            await Next(_clock, payment);
            while (_clock < payment.UnlockTime) await Next(_clock += Block10Minutes);
            var newest = FinalityVote.HeightOf(Finality.LastJustified()!.Epoch);
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == newest);
            var block = new Block { Height = Globals.LastBlock.Height + 1, Timestamp = _clock + Block10Minutes, Transactions = new List<Transaction>() };
            Assert.False(await ReserveService.SettleDue(block));
            Assert.True(StateTreiStatusService.GetStatus() is { IncompleteApply: true });
            Assert.False(Settled(payment));
        });
    }
}
