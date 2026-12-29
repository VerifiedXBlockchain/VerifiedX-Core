using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        // Script links are ordered by transaction ID. Each transaction belongs to a different vault
        // except for the selected hit, whose single output costs two more units.
        private void LinkedPayments(string vault, string script, int count, int hit)
        {
            using var write = StateWriteContext.WritingAt(Tip);
            for (var n = 1; n <= count; n++)
            {
                var payment = BookingPayment(n == hit ? vault : $"other{n}", n, n, Tip, (script, 2_000));
                payment.Dropped = n % 7 == 0;
                if (n % 5 == 0) payment.ClaimedByRef = "taken";
                BtcAttestStore.SavePayment(payment);
            }
        }

        private BtcWithdrawals.PartKeys NewKeyPart(string vault, (int Count, string Stamp) prefix, long reserved = 0)
        {
            var row = new VaultWithdrawalRow { MatchMark = new MatchMark { KeyRows = prefix.Count, KeyStamp = prefix.Stamp } };
            var part = new BtcWithdrawals.PartKeys(vault, new List<VaultWithdrawalRow> { row }, Tip + 1, null, reserved);
            Assert.Equal(part.All, part.Through(row.MatchMark));
            return part;
        }

        [Theory]
        [InlineData(0, 70)] // only misses
        [InlineData(68, 68)] // payment fits exactly, the next link does not
        [InlineData(69, 69)] // payment takes it one over
        [InlineData(70, 70)] // payment would take it two over
        [InlineData(71, 70)] // cannot read the hit after the last affordable link
        public async Task RekeyLinks_TheMarkStopsMidPageBeforeOpeningTheNextPayment(int hit, int reads)
        {
            var limit = BtcWithdrawals.MarkUnitsForTests;
            try
            {
                await Start();
                var vault = (await VaultOfKeys(1)).Uid;
                var prefix = BtcWithdrawals.KeyRowsOf(vault);
                await AddKey(vault);
                var counts = CountedAttestStore.Install();
                LinkedPayments(vault, BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, 150, hit);
                BtcWithdrawals.MarkUnitsForTests = 70;
                var part = NewKeyPart(vault, prefix);
                var before = part.Units;
                counts.Reset();
                Assert.Null(part.Paying(prefix));
                Assert.False(part.Recheck);
                Assert.Equal(before + 1 + 71, part.Units); // script and exactly one over
                Assert.Equal(reads, counts.Queries(BtcAttestStore.Payments));
                Assert.Equal(128, counts.Documents(KeyLinks));
                Assert.Equal(0, counts.OverlappingQueries);
            }
            finally { BtcWithdrawals.MarkUnitsForTests = limit; }
        }

        [Fact]
        public async Task RekeyLinks_TheNextPartReadsTheSameKeyWithoutAPartialAnswer()
        {
            await Start();
            var vault = (await VaultOfKeys(1)).Uid;
            var prefix = BtcWithdrawals.KeyRowsOf(vault);
            await AddKey(vault);
            var counts = CountedAttestStore.Install();
            LinkedPayments(vault, BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, 15, 3);
            // Ten units in this part. Opening the part and the key costs one each,
            // and the third link has a payment, so only six payment lookups fit.
            var shortPart = NewKeyPart(vault, prefix, BtcWithdrawals.PartShare - 5);
            counts.Reset();
            Assert.Null(shortPart.Paying(prefix));
            Assert.True(shortPart.Recheck);
            Assert.Equal(10, shortPart.Units);
            Assert.Equal(6, counts.Queries(BtcAttestStore.Payments));

            var next = NewKeyPart(vault, prefix);
            counts.Reset();
            Assert.Equal(3.ToString("x64"), Assert.Single(next.Paying(prefix)!).Txid);
            Assert.Equal(19, next.Units);
            Assert.Equal(15, counts.Queries(BtcAttestStore.Payments));
            Assert.False(next.Recheck);
        }

        [Fact]
        public async Task RekeyLinks_MarksAndChargesAgreeAfterReopeningRebuildingAndRestoring()
        {
            await Start();
            var vault = (await VaultOfKeys(1)).Uid;
            var first = BtcWithdrawals.KeyRowsOf(vault);
            await AddKey(vault);
            var second = BtcWithdrawals.KeyRowsOf(vault);
            await AddKey(vault);
            var script = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            var counts = CountedAttestStore.Install();
            LinkedPayments(vault, script, 150, 68);
            var height = Tip;

            (long Units, string Id) Check()
            {
                var rows = new[] { first, second }.Select(prefix => new VaultWithdrawalRow
                {
                    MatchMark = new MatchMark { KeyRows = prefix.Count, KeyStamp = prefix.Stamp }
                }).ToList();
                var part = new BtcWithdrawals.PartKeys(vault, rows, height + 1, null, 0);
                Assert.Equal(part.All, part.Through(rows[1].MatchMark!));
                var before = part.Units;
                counts.Reset();
                var hit = Assert.Single(part.Paying(second)!);
                Assert.Equal(68.ToString("x64"), hit.Txid);
                Assert.Equal(before + 1 + 150 + 2, part.Units);
                // The earlier mark adds one empty script and counts the remembered payment again.
                Assert.Equal(hit.Id, Assert.Single(part.Paying(first)!).Id);
                Assert.Equal(before + 1 + 150 + 2 + 1 + 2, part.Units);
                Assert.Equal(150, counts.Documents(KeyLinks));
                Assert.Equal(150, counts.Queries(BtcAttestStore.Payments));
                Assert.False(part.Recheck);
                return (part.Units, hit.Id);
            }

            var warm = Check();
            await StateSnapshotService.UpdateCycleAsync(height);
            var slot = StateSnapshotService.GetSlots().First(x => x.Height == height);
            BtcWithdrawals.ForgetNodeMemoryForTests();
            counts = CountedAttestStore.Install();
            Assert.Equal(warm, Check());
            BtcAttestStore.RebuildPaymentSizes();
            Assert.Equal(warm, Check());
            VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
            Assert.Equal(0, BtcAttestStore.Db.GetCollection(KeyLinks).Count());
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            BtcWithdrawals.ForgetNodeMemoryForTests();
            Assert.Equal(warm, Check());
        }

        [Fact]
        public async Task RekeyLinks_ABlockStopsAtTheRealMarkLimitWhenEveryLinkMisses()
        {
            var prior = DevnetMatchHeights();
            var large = BtcWithdrawals.LargeVaultUnitsForTests;
            var spent = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var vault = (await VaultOfKeys(1)).Uid;
                var prefix = BtcWithdrawals.KeyRowsOf(vault);
                await AddKey(vault);
                var key = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
                await MineAndReport(Pay(NBitcoin.Script.FromHex(key), 100_000_000));
                await ValidThenApply(Tip + 1, TransferTo(vault, 0.5M, Signers[0]));
                KeptAtHeight(vault, 1, Tip, "0014" + new string('d', 40), 5_000);
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                var request = RequestTo(Signers[0], vault, 100_000, 5, AnyAddress());
                await ValidThenApply(Next(retry: false), request);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var row = Row(request, vault);
                using (StateWriteContext.WritingAt(Tip))
                {
                    row.MatchMark = new MatchMark
                    {
                        Pass = Tip, Height = Tip, Since = Tip, Covered = true, ShortSats = long.MaxValue,
                        KeyRows = prefix.Count, KeyStamp = prefix.Stamp, UptoHeight = Tip - 1, UptoId = "z"
                    };
                    row.TurnKey = BtcAttestStore.TurnKeyOf(Tip, row);
                    BtcAttestStore.SaveWithdrawal(row, null, reasonOnly: true);
                }
                var counts = CountedAttestStore.Install();
                Assert.True(BtcAttestStore.Db.BeginTrans());
                try
                {
                    LinkedPayments(vault, key, 2_100, 0);
                    Assert.True(BtcAttestStore.Db.Commit());
                }
                catch
                {
                    DbContext.Rollback("test", "failed to seed rekey links");
                    throw;
                }
                counts.Reset();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await Apply(Tip + 1);
                clock.Stop();
                var read = counts.Documents(KeyLinks);
                Console.WriteLine($"Rekey with 2100 links in other vaults, block applied in {clock.Elapsed.TotalMilliseconds:F1} ms, {read} links fetched, part charged {BtcWithdrawals.PartCountedForTests}");
                Assert.Equal(2_048, read);
                Assert.Equal(32, counts.KeyPaymentQueries);
                Assert.True(BtcWithdrawals.PartCountedForTests >= (BtcWithdrawals.MarkUnits + 1) / BtcWithdrawals.PartUnitsPerCharge);
                Assert.Equal(0, counts.OverlappingQueries);
            }
            finally
            {
                BtcWithdrawals.LargeVaultUnitsForTests = large;
                BtcWithdrawals.PinBudgetStartsUsedForTests = spent;
                RestoreMatchHeights(prior);
            }
        }
    }
}
