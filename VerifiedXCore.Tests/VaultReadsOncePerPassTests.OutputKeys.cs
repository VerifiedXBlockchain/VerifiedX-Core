using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task OutputKeys_OneReadOfEachScriptAcrossVaults_AndAnotherAfterAKeyWrite()
        {
            await Start();
            var (first, _) = await VaultOfKeys(5);
            var (second, _, _) = await CreateVault(Tip + 1, keyHolders: _pool, isS3C: true);
            var key = BtcAttestStore.ScriptRowForVault(first)!;
            var next = new string('a', 66);
            var outputs = new[]
            {
                new BtcTxOutput { ScriptHex = "0014", Sats = 1 },
                new BtcTxOutput { ScriptHex = key.ScriptHex.ToUpperInvariant(), Sats = 3 },
                new BtcTxOutput { ScriptHex = next, Sats = 2 }
            };
            using var scope = VaultKeyCheckReads.Open();
            var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            var rows = BtcAttestStore.ScriptRowCallsForTests;
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(4, BtcWithdrawals.LeftTheVault(first, 7, outputs, null));
                Assert.Equal(3, BtcWithdrawals.ChangeToItsVault(first, outputs, outputs[0], null, out var charged));
                Assert.Equal(1, charged);
                Assert.Equal(7, BtcWithdrawals.LeftTheVault(second, 7, outputs, null));
            }
            Assert.InRange(BtcAttestStore.ScriptRowCallsForTests - rows, 1, 3);
            Assert.Equal(lists, BtcAttestStore.ScriptRowsForVaultCallsForTests);
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = next, SmartContractUID = first, Generation = 10 });
            Assert.Equal(2, BtcWithdrawals.LeftTheVault(first, 7, outputs, null));
            Assert.Equal(5, BtcWithdrawals.ChangeToItsVault(first, outputs, outputs[0], null, out var now));
            Assert.Equal(2, now);
        }

        [Fact]
        public async Task OutputKeys_AnOlderRequestAsksForJustItsProducer()
        {
            await Start();
            var (uid, _) = await VaultOfKeys(4);
            var request = Request(uid, 10_000, 2);
            var holders = LedgerIntegrityRules.WithdrawalKeyHolders(request);
            Assert.NotEmpty(holders);
            var index = BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db);
            Assert.Same(index, BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db));
            var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            foreach (var who in holders.Append("someone else"))
            {
                Assert.Equal(holders.Contains(who), LedgerIntegrityRules.HoldsWithdrawalKey(request, who));
                var answer = LedgerIntegrityRules.AgedWithdrawalRequestRefusal(request, long.MaxValue, request.Timestamp + 7200, who);
                Assert.Equal(holders.Contains(who), answer != LedgerIntegrityRules.AgedRequestProducerMessage);
            }
            Assert.Equal(lists, BtcAttestStore.ScriptRowsForVaultCallsForTests);
        }

        [Fact]
        public async Task OutputKeys_EachSpellingCountsAsBefore_WithOrWithoutAList()
        {
            await Start();
            var random = new Random(720);
            var db = BtcAttestStore.Db;
            var names = new[] { "vault-a", "VAULT-A", "vault-b", "vault-c", "", null! };
            var scripts = new List<string> { "", null!, "11" };
            foreach (var vault in new[] { "vault-a", "vault-b" })
            {
                for (var i = 0; i < (vault == "vault-a" ? 14 : 1); i++)
                {
                    var script = BookingAddress(0xab00 + scripts.Count);
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = script, SmartContractUID = vault, Generation = i });
                    scripts.Add(script);
                    scripts.Add(script.ToUpperInvariant());
                }
            }
            for (var i = 0; i < 120; i++)
            {
                var vault = names[random.Next(names.Length)];
                var outputs = Enumerable.Range(0, random.Next(1, 10)).Select(_ => new BtcTxOutput
                {
                    ScriptHex = scripts[random.Next(scripts.Count)], Sats = random.Next(1, 2500)
                }).ToList();
                var paid = outputs[random.Next(outputs.Count)];
                var own = BtcAttestStore.ScriptRowsForVault(vault).Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var candidates = outputs.Where(o => o != paid && (string.IsNullOrEmpty(vault) || own.Contains(o.ScriptHex ?? ""))).ToArray();
                var charged = candidates.Select(o => o.ScriptHex ?? "").Distinct(StringComparer.Ordinal).Count();
                var change = candidates.Where(o => BtcAttestStore.ScriptRow(o.ScriptHex)?.SmartContractUID == vault).Sum(o => o.Sats);
                var left = Math.Max(0, 10_000 - outputs.Where(o => own.Contains(o.ScriptHex ?? "")).Sum(o => o.Sats));
                void Check()
                {
                    Assert.Equal(left, BtcWithdrawals.LeftTheVault(vault, 10_000, outputs, null));
                    Assert.Equal(change, BtcWithdrawals.ChangeToItsVault(vault, outputs, paid, null, out var lookups));
                    Assert.Equal(charged, lookups);
                }
                Check();
                using var pass = VaultKeyCheckReads.Open();
                Check();
                var report = new BtcWithdrawals.ReportOpenRows(vault, db, Tip);
                Assert.Equal(left, BtcWithdrawals.LeftTheVault(vault, 10_000, outputs, db, report.ScriptsFor(outputs)));
                VaultKeyCheckReads.Rows(vault);
                Check();
            }
        }

        [Fact]
        public async Task OutputKeys_TheHolderOfAnyGenerationCounts_AlsoDuringAWriteAndAfterRollback()
        {
            await Start();
            var (vault, _) = await VaultOfKeys(2);
            var db = BtcAttestStore.Db;
            var random = new Random(702);
            var names = _pool.Select(k => k.Address).Concat(new[] { "former", "FORMER", "other", new string('x', 500) }).ToArray();
            void Check()
            {
                foreach (var uid in new[] { vault, vault.ToUpperInvariant(), "second", "SECOND", "missing" })
                {
                    var expected = BtcAttestStore.ScriptRowsForVault(uid).SelectMany(BtcVaultKeys.Holders).ToHashSet(StringComparer.Ordinal);
                    foreach (var address in names)
                        Assert.Equal(expected.Contains(address), BtcVaultKeys.KeyHolderIndex.HoldsIn(uid, address, db));
                }
            }
            for (var i = 0; i < 24; i++)
            {
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = i % 2 == 0 ? vault : "second", ScriptHex = BookingAddress(100 + i), Generation = i + 2,
                    Holders = i == 0 ? null : new List<string> { names[random.Next(names.Length)] },
                    CreatedAtVfxHeight = i + 1, RetiredAtVfxHeight = i % 3 == 1 ? i + 1 : i + 4, StrandedSinceVfxHeight = i
                });
                Check();
            }
            using var pass = VaultKeyCheckReads.Open();
            var output = new BtcTxOutput { ScriptHex = "ff01", Sats = 50 };
            var outputs = new[] { output, new BtcTxOutput { ScriptHex = "ff02", Sats = 50 } };
            var report = new BtcWithdrawals.ReportOpenRows("second", db, Tip);
            Assert.DoesNotContain("ff01", report.ScriptsFor(outputs));
            Assert.True(db.BeginTrans());
            try
            {
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = "second", ScriptHex = "ff01", CreatedAtVfxHeight = 8, RetiredAtVfxHeight = 8,
                    Holders = new List<string> { "once" }
                });
                Check();
                Assert.True(BtcVaultKeys.KeyHolderIndex.HoldsIn("second", "once", db));
                Assert.Contains("ff01", report.ScriptsFor(outputs));
            }
            finally { DbContext.Rollback(nameof(OutputKeys_TheHolderOfAnyGenerationCounts_AlsoDuringAWriteAndAfterRollback)); }
            Check();
            Assert.False(BtcVaultKeys.KeyHolderIndex.HoldsIn("second", "once", db));
            Assert.DoesNotContain("ff01", report.ScriptsFor(outputs));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OutputKeys_ChangePaysForOneLookupAtTheEndOfTheReportsBudget(bool warm)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                // Two matches and a void, one waiting row, then a settlement writing one coin.
                // The two change outputs to the same script take the last unit between them.
                const int limit = 2 * BtcWithdrawals.PinMatchCharge + 2 * BtcWithdrawals.PinFixCharge + 1 + BtcWithdrawals.PinCoinWriteCharge + 1;
                BudgetFrom(true, reportBudget: limit);
                var (uid, key) = await VaultOfKeys(4);
                await OwnerBalanceHeld(uid, key);
                await MineAndReport(Pay(key, 20_000));
                var fixedOne = Request(uid, 15_000, 10);
                await ValidThenApply(Tip + 1, fixedOne);
                var request = Request(uid, 12_000, 3);
                await ValidThenApply(Next(retry: false), request);
                var coin = BtcAttestStore.Coin(Row(fixedOne, uid).Pins.Single().Inputs.Single())!;
                var payment = Pay(new[] { OutPointOf(coin) }, (Destination, 11_500L), (key, 4_000L), (key, 4_000L));
                using var pass = VaultKeyCheckReads.Open();
                if (warm) VaultKeyCheckReads.Rows(uid);
                await MineAndReport(payment);
                Assert.Equal(8_000, Row(request, uid).Pins.Single(p => p.Txid == payment.GetHash().ToString()).ChangeSats);
                Assert.Equal(limit, BtcWithdrawals.ReportBudgetUsedForTests);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task OutputKeys_HeldPaymentsCountOnlyTheirChangeAndFollowTheNextKey()
        {
            var prior = (Globals.SignedPaymentSettlesHeight, Globals.WithdrawalOwnScriptAttributionHeight);
            try
            {
                await Start();
                (Globals.SignedPaymentSettlesHeight, Globals.WithdrawalOwnScriptAttributionHeight) = (1, 1);
                var (uid, key) = await VaultOfKeys(6);
                var address = BookingAddress(1);
                var next = BookingAddress(2);
                var payment = BookingPayment(uid, 1, 100, Tip, (address, 14_000), (key.ToHex().ToUpperInvariant(), 3_000), (next, 1_000));
                using var write = StateWriteContext.WritingAt(Tip);
                BtcAttestStore.SavePayment(payment);
                BtcAttestStore.SaveWithdrawal(HeldForBooking(uid, "held", address, 15_000));
                using var pass = VaultKeyCheckReads.Open();
                using var figures = VaultFigureReads.Open();
                var lists = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                void Check(long left)
                {
                    Assert.Equal(left, BtcWithdrawals.AwaitedPayments(uid, Tip, null)[payment.Txid]);
                    Assert.Equal(left, new BtcWithdrawals.ReportOpenRows(uid, null, Tip).Awaited()[payment.Txid]);
                    Assert.Equal(lists, BtcAttestStore.ScriptRowsForVaultCallsForTests);
                }
                Check(16_000);
                BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = next, SmartContractUID = uid, Generation = 7 });
                Check(15_000);
                BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = address, SmartContractUID = uid, Generation = 8 });
                Assert.Empty(BtcWithdrawals.AwaitedPayments(uid, Tip, null));
            }
            finally { (Globals.SignedPaymentSettlesHeight, Globals.WithdrawalOwnScriptAttributionHeight) = prior; }
        }
    }
}
