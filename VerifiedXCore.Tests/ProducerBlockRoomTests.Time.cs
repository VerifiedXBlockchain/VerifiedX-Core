using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        [Theory]
        [InlineData(false, -1)]
        [InlineData(true, -1)]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        public async Task SkippingOneSenderStillOffersTheNextSenderInOrder(bool registrations, int spendAfter)
        {
            try
            {
                await Start();
                var first = Funded().Address;
                var second = Funded().Address;
                var third = Funded().Address;
                Transaction Row(string sender, int i) => new()
                {
                    FromAddress = sender, TransactionType = registrations ? TransactionType.ADNR : TransactionType.NFT_TX,
                    Nonce = i, Hash = $"row{i}", Timestamp = Now - 10
                };
                var rows = new[] { Row(first, 0), Row(first, 1), Row(first, 2), Row(second, 3), Row(third, 4) };
                var time = new ProposalCheckTime(MempoolSizeUtility.Lane.Rest);
                void SpendShare() => time.Took(rows[0], CandidateFacts.Of(rows[0]), MempoolSizeUtility.ProposalTimeMs);
                if (spendAfter == 0) SpendShare();
                var open = rows.ToHashSet();
                var offers = new List<Transaction>();
                foreach (var turn in time.Order(rows.Select(t => (t, !registrations)), open.Contains, () => false, _ => { }))
                {
                    offers.Add(turn.Tx);
                    if (offers.Count == spendAfter) SpendShare();
                    if (turn.Tx != rows[0]) open.Remove(turn.Tx);
                }
                Assert.Equal(new[] { rows[0], rows[3], rows[4] }, offers);
                Assert.True(open.SetEquals(rows.Take(3)));
            }
            finally { RestoreLanes(); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneLongCheck_LeavesTheOtherKindsAndTheRemainingPaymentsTheirTurns(bool atDeadline)
        {
            var prior = MempoolSizeUtility.BlockTimeForProposals;
            try
            {
                await Start();
                MempoolSizeUtility.BlockTimeForProposals = () => 12_000;
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 16;
                var payments = await Payments(9); // eight fit their own part, the last uses shared time
                var first = AMintAt(10M);
                var another = AMintAt(1M);
                var reserve = AReserveRowWithNoData(Now - 20);
                var token = TokenUid(37);
                Token(token);
                var transfer = Transfer(Holder(token), token, AKey().Address, Now - 5);
                foreach (var row in new[] { first, another, reserve, transfer })
                    Assert.True(await PeerTakes(row));

                var deadline = MempoolSizeUtility.MostProposalMs - MempoolSizeUtility.RemovalMsPerBlock - MempoolSizeUtility.ClosingPassesMs;
                var elapsed = 0L;
                var checkedRows = new List<string>();
                TransactionData.ProposalMilliseconds = () => elapsed;
                TransactionData.FullCheckingForTests = tx =>
                {
                    checkedRows.Add(tx.Hash);
                    if (tx.Hash == first.Hash)
                        elapsed += atDeadline ? deadline : MempoolSizeUtility.ProposalTimeMs + 1;
                };
                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();
                Assert.Equal(first.Hash, checkedRows[8]);
                if (atDeadline)
                {
                    Assert.Equal(9, checkedRows.Count);
                    return;
                }
                Assert.All(payments, p => Assert.Contains(p.Hash, chosen));
                foreach (var row in new[] { first, reserve, transfer, another }) Assert.Contains(row.Hash, chosen);
                Assert.True(checkedRows.IndexOf(reserve.Hash) < checkedRows.IndexOf(another.Hash));
                Assert.True(checkedRows.IndexOf(transfer.Hash) < checkedRows.IndexOf(another.Hash));
            }
            finally
            {
                MempoolSizeUtility.BlockTimeForProposals = prior;
                RestoreLanes();
            }
        }

        // A larger reader has first use of shared room. When the other lanes leave too
        // little for it, a smaller reader can still use the space in the same proposal.
        [Theory]
        [InlineData(0)]
        [InlineData(820)]
        public async Task MeasuredTime_SmallerReaderFitsAfterTheLargerReaderHasItsTurn(int paymentsKb)
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            var priorSearch = TransactionData.FirstReadersSearchForTests;
            try
            {
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var large = AVaultCreation(440, 10M);
                var small = AMintAt(1M);
                Assert.True(await PeerTakes(large));
                Assert.True(await PeerTakes(small));
                Assert.Equal(large.Hash, TransactionData.BestPaidReadsFirst(new() { small, large })[0].Hash);
                Crowd(110, paymentsKb);
                var rest = MempoolSizeUtility.Lane.Rest;
                var part = MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, rest);
                var ms = MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, rest);
                var rows = TransactionData.GetPool().FindAll().ToList();
                var nonReaders = rows.Where(t => t.TransactionType == TransactionType.RESERVE).ToList();
                var sizes = rows.ToDictionary(t => t.Hash, t => CandidateFacts.Known(t)?.Bytes ?? MempoolSizeUtility.CandidateBytes(t));
                var occupied = nonReaders.Sum(MempoolSizeUtility.CandidateBytes);
                var total = rows.Sum(MempoolSizeUtility.CandidateBytes);
                Assert.True(occupied < part);
                Assert.True(occupied + PooledBytes(large) > part);
                Assert.Equal(paymentsKb == 0, total < MempoolSizeUtility.PriorityLaneBytes);
                Assert.True(total - PooledBytes(large) < MempoolSizeUtility.PriorityLaneBytes);

                long clock = 0;
                var readers = new List<string>();
                var checkedOthers = 0;
                TransactionData.ProposalMilliseconds = () => clock;
                TransactionData.FirstReadersSearchForTests = () => clock += ms / 4;
                TransactionData.FullCheckingForTests = tx =>
                {
                    if (tx.TransactionType == TransactionType.RESERVE && ++checkedOthers == nonReaders.Count)
                        clock += ms / 8;
                    if (tx.Hash == large.Hash || tx.Hash == small.Hash) readers.Add(tx.Hash);
                };
                var chosen = await Proposed();
                Assert.Equal(nonReaders.Count, checkedOthers);
                // Check the room the chosen rows really leave, with the same rounding as the producer.
                var approved = chosen.Select(t => t.Hash).ToHashSet();
                var room = new MempoolSizeUtility.LaneBudget();
                foreach (var tx in rows.Where(t => t.Hash != large.Hash && t.Hash != small.Hash))
                {
                    Assert.Contains(tx.Hash, approved);
                    room.Add(tx.TransactionType == TransactionType.RESERVE ? rest : MempoolSizeUtility.Lane.Payments, sizes[tx.Hash]);
                }
                var bigBytes = sizes[large.Hash];
                Assert.False(room.HasRoom(rest, bigBytes, ownPart: true));
                Assert.Equal(paymentsKb == 0, room.HasRoom(rest, bigBytes, ownPart: false));
                if (paymentsKb == 0) room.Add(rest, bigBytes);
                Assert.True(room.HasRoom(rest, sizes[small.Hash], ownPart: false));
                Assert.Contains(chosen, t => t.Hash == small.Hash);
                Assert.Equal(paymentsKb == 0, chosen.Any(t => t.Hash == large.Hash));
                Assert.Equal(paymentsKb == 0 ? new[] { large.Hash, small.Hash } : new[] { small.Hash }, readers);
            }
            finally
            {
                TransactionData.FirstReadersSearchForTests = priorSearch;
                Globals.VbtcVaultTxSizeHeight = priorSize;
                RestoreLanes();
            }
        }

        // None of these payments is classified as a code reader. Their costs are observed
        // only while proposing. They all have different senders and name different contracts.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MeasuredTime_DifferentContractsLeaveRoomForSmallerPayments(bool refused)
        {
            try
            {
                await Start();
                Globals.StoredBodyReadCountHeight = long.MaxValue;
                var slow = new HashSet<string>();
                for (var i = 0; i < 24; i++)
                {
                    var from = Funded();
                    var tx = Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = AKey().Address, Amount = 1.0M, TransactionType = TransactionType.TX,
                        Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = TokenUid(i) }),
                    }, from);
                    Assert.True(await PeerTakes(tx));
                    Assert.False(CandidateFacts.Of(tx).MayReadCode);
                    slow.Add(tx.Hash);
                }
                var plain = new List<Transaction>();
                for (var i = 0; i < 4; i++)
                {
                    var from = Funded();
                    var tx = Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = AKey().Address, Amount = 0.005M, TransactionType = TransactionType.TX,
                    }, from);
                    Assert.True(await PeerTakes(tx));
                    plain.Add(tx);
                }
                var lane = MempoolSizeUtility.Lane.Payments;
                var order = new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock.Hash).Order(lane);
                Assert.Equal(28, order.Count);
                Assert.All(order.Take(24), t => Assert.Equal(TransactionRating.A, t.TransactionRating));
                Assert.All(order.Skip(24), t => Assert.Equal(TransactionRating.C, t.TransactionRating));
                var share = MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 8;
                long elapsed = 0;
                var seen = new List<string>();
                TransactionData.ProposalMilliseconds = () => elapsed;
                TransactionData.FullCheckingForTests = tx =>
                {
                    seen.Add(tx.Hash);
                    if (slow.Contains(tx.Hash)) elapsed += share;
                };
                if (refused) TransactionData.FullCheckRefusalForTests = t => slow.Contains(t.Hash) ? "wait" : null;

                var block = await CraftAndRelay();

                Assert.Equal(order[0].Hash, seen[0]);
                Assert.Equal(order.Skip(24).Select(t => t.Hash), seen.Skip(1).Take(4));
                var included = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.All(plain, p => Assert.Contains(p.Hash, included));
                Assert.Equal(!refused, included.Overlaps(slow));
                Assert.True(seen.Count > 5);
            }
            finally { RestoreLanes(); }
        }
    }
}
