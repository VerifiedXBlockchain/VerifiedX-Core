using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's sweep fees are worked out from the list of its keys with their coins. Within one operation that list is kept, and after a write
    /// only the rows it names are read again: always what a fresh reading gives, and about one reading of the list for a block.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// A vault of many keys and what happens to its rows, a random step at a time, under two spellings of its name that the store holds equal.
        /// </summary>
        private sealed class KeyHistory
        {
            private readonly Random _random;
            private readonly string[] _vaults;
            private int _keys;
            public readonly Dictionary<string, int> Steps = new(StringComparer.Ordinal);

            public KeyHistory(string[] vaults, int seed) => (_vaults, _random) = (vaults, new Random(seed));

            private static string Script(int n) => "5120" + n.ToString("x64");
            private static string Point(int n) => BtcAttestStore.OutpointKey((n + 50_000).ToString("x64"), 0);
            private bool Yes(int of) => _random.Next(of) == 0;

            private void Hold(VaultCoinRow coin)
            {
                (coin.Status, coin.PinnedToRef, coin.AlsoPinnedTo) = (VaultCoinStatus.Pinned, Yes(2) ? "sweep:1" : "payment", Yes(4) ? new() { "another" } : null);
            }

            public void Key(LiteDatabase db, int? generation = null, int? siblingOf = null) => BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                SmartContractUID = _vaults[Yes(4) ? 1 : 0], ScriptHex = Script(++_keys), Generation = generation ?? _keys + 10,
                SiblingOfScriptHex = siblingOf is { } n ? Script(n) : null, RetiredAtVfxHeight = siblingOf != null || Yes(2) ? Tip : 0,
            }, db);

            public void Coin(LiteDatabase db)
            {
                var coin = BtcAttestStore.Coin(Point(_random.Next(500)), db);
                var next = new VaultCoinRow
                {
                    SmartContractUID = _vaults[Yes(4) ? 1 : 0], Outpoint = coin?.Outpoint ?? Point(_random.Next(500)), CreatedInHeight = 1, ValueSats = _random.Next(330, 20_000),
                    ScriptHex = Yes(5) ? null : Script(1 + _random.Next(_keys)), Status = Yes(4) ? (VaultCoinStatus)_random.Next(5) : Yes(2) ? VaultCoinStatus.Pinned : VaultCoinStatus.Unspent,
                };
                if (next.Status == VaultCoinStatus.Pinned) Hold(next);
                BtcAttestStore.SaveCoin(next, BtcAttestStore.Coin(next.Outpoint, db), db);
            }

            public void Step(LiteDatabase db)
            {
                var name = _random.Next(20) switch { < 10 => "coin", < 13 => "coins together", < 17 => "state of a key", < 18 => "next key", < 19 => "sibling", _ => "older sibling" };
                Steps[name] = Steps.GetValueOrDefault(name) + 1;
                switch (name)
                {
                    case "coin": Coin(db); break;
                    case "coins together":
                        BtcAttestStore.SaveCoinHolders(Enumerable.Range(0, 1 + _random.Next(12)).Select(_ => Point(_random.Next(500))).Distinct()
                            .Where(o => BtcAttestStore.Coin(o, db) is { Status: VaultCoinStatus.Unspent or VaultCoinStatus.Pinned }).Select(o =>
                            {
                                var (now, was) = (BtcAttestStore.Coin(o, db)!, BtcAttestStore.Coin(o, db)!);
                                if (was.Status == VaultCoinStatus.Unspent || Yes(3)) Hold(now);
                                else (now.Status, now.PinnedToRef, now.AlsoPinnedTo) = (VaultCoinStatus.Unspent, null, null);
                                return (now, was);
                            }).ToList(), db);
                        break;
                    case "state of a key":
                        if (BtcAttestStore.ScriptRow(Script(1 + _random.Next(_keys)), db) is not { } key) break; // its making was taken back
                        var kind = _random.Next(4);
                        if (kind == 0) key.RetiredAtVfxHeight = key.RetiredAtVfxHeight == 0 ? Tip : 0;
                        else if (kind == 1) key.StrandedSinceVfxHeight = key.StrandedSinceVfxHeight == 0 ? Tip : 0;
                        else if (kind == 2) key.RekeyDueSinceVfxHeight = key.RekeyDueSinceVfxHeight == 0 ? Tip : 0;
                        else key.Generation += _random.Next(3) - 1; // another place among the keys
                        BtcAttestStore.SaveScript(key, db);
                        break;
                    case "next key": Key(db); break;
                    case "sibling": Key(db, siblingOf: 1 + _random.Next(_keys)); break;
                    case "older sibling": Key(db, generation: 9 - Steps[name], siblingOf: 1); break; // the coins that name no script are its from here on
                }
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task TheKeptListOfAVaultsKeys_IsAFreshReading_AfterEveryStepOfARandomHistory(int seed)
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            var vault = new string('a', 198) + ":1";
            var vaults = new[] { vault, vault.Insert(10, "\u00ad") };
            Assert.Equal(0, BtcAttestStore.Db.Collation.Compare(vaults[0], vaults[1]));
            var history = new KeyHistory(vaults, seed);
            var random = new Random(200 + seed);
            for (var i = 0; i < 60; i++) history.Key(BtcAttestStore.Db);
            for (var i = 0; i < 700; i++) history.Coin(BtcAttestStore.Db);

            var (compared, changed) = (0, 0);
            var followed = BtcAttestStore.KeyListsFollowedForTests;
            var last = new Dictionary<string, (List<BtcAttestStore.KeyCoinRow> Given, string Text)>();
            void Check(string step)
            {
                foreach (var uid in vaults)
                {
                    var given = BtcAttestStore.CoinsByKey(uid);
                    var text = KeptKeyListsWatch.Text(given);
                    var fresh = KeptKeyListsWatch.Text(BtcAttestStore.ReadCoinsByKey(uid));
                    Assert.True(text == fresh, $"seed {seed}, comparison {compared}, {step}, vault {Array.IndexOf(vaults, uid)}\nkept:\n{text}\nin the store:\n{fresh}");
                    compared++;
                    if (last.TryGetValue(uid, out var earlier))
                    {
                        Assert.Equal(earlier.Text, KeptKeyListsWatch.Text(earlier.Given)); // what was given out before stays as it was
                        if (earlier.Text != text) changed++;
                    }
                    last[uid] = (given, text);
                }
            }
            void Together(string who, bool check)
            {
                var db = BtcAttestStore.Db;
                Assert.True(db.BeginTrans());
                var commit = random.Next(2) == 0;
                try
                {
                    for (var left = 1 + random.Next(4); left > 0; left--)
                    {
                        history.Step(db);
                        if (check && random.Next(3) != 0) Check($"inside a transaction of {who}");
                    }
                    Assert.True(commit ? db.Commit() : db.Rollback());
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }

            using (VaultFigureReads.Open())
            {
                Check("at the start");
                for (var turn = 0; turn < 160; turn++)
                {
                    switch (random.Next(12))
                    {
                        case < 5: history.Step(BtcAttestStore.Db); Check("after a write"); break;
                        case < 8: Together("this thread", check: true); Check("after a transaction"); break;
                        case 8: // another thread writes: open first, then committed or taken back; of this operation or of none
                            using (var written = new ManualResetEventSlim())
                            using (var end = new ManualResetEventSlim())
                            {
                                var (commit, own) = (random.Next(2) == 0, random.Next(2) == 0);
                                void Write()
                                {
                                    using var stamped = StateWriteContext.WritingAt(Tip);
                                    var db = BtcAttestStore.Db;
                                    Assert.True(db.BeginTrans());
                                    try { history.Step(db); history.Step(db); }
                                    finally
                                    {
                                        written.Set();
                                        end.Wait(TimeSpan.FromSeconds(30));
                                        if (commit) db.Commit(); else db.Rollback();
                                    }
                                }
                                Task other;
                                if (own) other = Task.Run(Write);
                                else using (ExecutionContext.SuppressFlow()) other = Task.Run(Write);
                                Assert.True(written.Wait(TimeSpan.FromSeconds(30)));
                                try { Check("beside an open write"); }
                                finally { end.Set(); }
                                await other.WaitAsync(TimeSpan.FromSeconds(30));
                                Check(commit ? "after another thread's commit" : "after another thread's rollback");
                            }
                            break;
                        case 9:
                            using (VaultFigureReads.Open(settling: true)) { history.Step(BtcAttestStore.Db); if (random.Next(2) == 0) Check("in a batch"); }
                            Check("after a batch");
                            break;
                        case 10 when turn % 3 == 0: BtcAttestStore.RebuildKeyCoins(); Check("after a restore"); break;
                        case 11 when turn % 3 == 0: CountedAttestStore.Install(DbContext.OpenAttestation); Check("opened again"); break;
                        default: history.Step(BtcAttestStore.Db); history.Step(BtcAttestStore.Db); Check("after two writes"); break;
                    }
                }
                BtcAttestStore.WipeAll();
                Check("emptied");
                Assert.All(vaults, uid => Assert.Empty(BtcAttestStore.CoinsByKey(uid)));
                var again = new KeyHistory(vaults, seed);
                for (var i = 0; i < 30; i++) again.Key(BtcAttestStore.Db);
                for (var i = 0; i < 150; i++) { again.Coin(BtcAttestStore.Db); Check("filled again"); }
            }
            followed = BtcAttestStore.KeyListsFollowedForTests - followed;
            Console.WriteLine($"seed {seed}: {compared} comparisons, {changed} after a change, {followed} of a list that was kept; {string.Join(", ", history.Steps.OrderBy(s => s.Key).Select(s => $"{s.Key} {s.Value}"))}");
            Assert.True(changed > 200, $"{changed} of {compared} comparisons after a change");
            Assert.True(followed > compared / 2, $"{followed} of {compared} comparisons of a kept list");
            Assert.Equal(6, history.Steps.Count);
        }

        [Fact]
        public async Task ListsOfVaultsThatDoNotAllFit_AreReadEachTime_AndTheOthersStayKept()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            var vaults = new[] { "first", "second" };
            var db = BtcAttestStore.Db;
            foreach (var (vault, v) in vaults.Select((vault, v) => (vault, v)))
                for (var i = 1; i <= 40; i++)
                {
                    var script = "5120" + (100 * v + i).ToString("x64");
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = script, Generation = i, RetiredAtVfxHeight = i < 40 ? Tip : 0 });
                    BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = vault, ScriptHex = script, Outpoint = $"{100 * v + i:x64}:0", ValueSats = 1_000 + i, CreatedInHeight = 1, Status = VaultCoinStatus.Unspent }, null);
                }
            var store = BridgeStoreReads.OpenAttestation();
            try
            {
                BtcAttestStore.MostKeptKeysForTests = 50;
                var given = new List<string>();
                var reads = await store.DuringAsync(() =>
                {
                    using (VaultFigureReads.Open())
                        for (var i = 0; i < 5; i++) given.AddRange(vaults.Select(vault => KeptKeyListsWatch.Text(BtcAttestStore.CoinsByKey(vault))));
                    return Task.CompletedTask;
                });
                Assert.Equal(1 + 5, reads.Count(r => r.Collection == BtcAttestStore.KeyCoins && r.Records == 40));
                Assert.Equal(2, given.Distinct().Count());
                Assert.All(given.Select((text, i) => (text, i)), g => Assert.Equal(KeptKeyListsWatch.Text(BtcAttestStore.ReadCoinsByKey(vaults[g.i % 2])), g.text));
            }
            finally { BtcAttestStore.MostKeptKeysForTests = null; }
        }

        // ── Through blocks ─────────────────────────────────────────────────────────────────────────────────────────────────

        private sealed class KeyListHeights : IDisposable
        {
            private readonly (long, long, long, long, long, long, long, long) _prior = (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight,
                Globals.VaultAccountingV3Height, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.SweepsInTurnHeight, Globals.TakeoverPayoutBoundHeight);
            private readonly Action _back;

            public KeyListHeights(VaultReadsOncePerPassTests of)
            {
                var limits = of.BudgetHeights();
                _back = () => RestoreBudgetHeights(limits);
                BudgetFrom(true);
                (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height,
                    Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.SweepsInTurnHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1, 1, 1, 1, 1, 1, 1);
            }

            public void Dispose()
            {
                _back();
                (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.SweepAndStepAgreeHeight, Globals.VaultAccountingV3Height,
                    Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight, Globals.SweepsInTurnHeight, Globals.TakeoverPayoutBoundHeight) = _prior;
            }
        }

        private VfxTx Booked(string uid, VfxTx request, BtcTx payment, bool onChain)
        {
            var txid = payment.GetHash().ToString();
            var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
            return BtcPaymentBooking.Create(request, uid, txid, _pool.Select(v => new BtcPaymentBooking.Attestation
            {
                ValidatorAddress = v.Address, Signature = SignatureService.CreateSignature(message, v.Key, v.Pub)
            }), onChain);
        }

        /// <summary>Requests that are on the chain, each fixed on a coin of its own, and their bookings with another payment that Bitcoin has.</summary>
        private async Task<(VfxTx[] Requests, VfxTx[] Bookings)> BookingsOfFixedRequests(string uid, Script script, int count)
        {
            await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (script, 2_000_000L)).ToArray()));
            var requests = Enumerable.Range(0, count).Select(_ => Request(uid, 15_000, 10)).ToArray();
            await ValidThenApply(Next(retry: false), requests);
            Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, uid).State));
            await MineAndReport(Pay(null, Enumerable.Range(0, 2 * count).Select(_ => (script, 20_001L)).ToArray()));
            // On two coins at the rate the requester signed: it pays less than the fixed one, and the key's holders vouch for it.
            var fee = BtcCanonicalWithdrawal.VSize(2) * 10;
            var payments = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 20_001).Chunk(2).Select(two => Pay(two.Select(c =>
            {
                var split = c.Outpoint.LastIndexOf(':');
                return new OutPoint(uint256.Parse(c.Outpoint[..split]), uint.Parse(c.Outpoint[(split + 1)..]));
            }).ToArray(), (Destination, 15_000 - fee), (script, 25_002L))).ToArray();
            Assert.Equal(count, payments.Length);
            await MineAndReport(payments);
            return (requests, requests.Select((r, i) => Booked(uid, r, payments[i], onChain: true)).ToArray());
        }

        /// <summary>Requests that come onto the chain with the booking of their payment.</summary>
        private async Task<(VfxTx[] Requests, VfxTx[] Bookings)> BookingsWithTheirRequests(string uid, Script script, int count)
        {
            await MineAndReport(Pay(null, Enumerable.Range(0, count).Select(_ => (script, 20_000L)).ToArray()));
            var address = NewTaprootAddress(); // nobody else's, or a report would give the payment to a request that waits
            var requests = Enumerable.Range(0, count).Select(_ => Request(uid, 15_000, 10, address)).ToArray();
            var payments = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 20_000).Select(c => Spending(c, (ScriptOf(address), 14_000L), (script, 5_000L))).ToArray();
            Assert.Equal(count, payments.Length);
            await MineAndReport(payments);
            return (requests, requests.Select((r, i) => Booked(uid, r, payments[i], onChain: false)).ToArray());
        }

        /// <summary>
        /// What stands between two bookings does not matter: a transfer or the booking of another vault, the booking of a request of this vault that
        /// is on the chain, a key of either. The list of the vault's keys is read about once for the block.
        /// </summary>
        [Theory]
        [InlineData("another vault's transfer", 100)]
        [InlineData("another vault's booking", 50)]
        [InlineData("this vault's other booking", 50)]
        [InlineData("another vault's key", 100)]
        [InlineData("this vault's key", 100)]
        public async Task ABlockOfBookings_ReadsTheListOfTheVaultsKeysAboutOnce_WhateverIsWrittenBetween(string between, int count)
        {
            const int keys = 1_000;
            await Start();
            using var heights = new KeyListHeights(this);
            var (uid, script) = await VaultOfKeys(1);
            var other = await VaultOfKeys(1);
            await MineAndReport(Pay(script, 3_000_000_000));
            await MineAndReport(Pay(other.Script, 200_000_000));
            var fixedOnes = between == "another vault's booking" ? await BookingsOfFixedRequests(other.Uid, other.Script, count)
                : between == "this vault's other booking" ? await BookingsOfFixedRequests(uid, script, count) : default;
            var (requests, bookings) = await BookingsWithTheirRequests(uid, script, count);
            ReplacedKeysSeed.Keys(new[] { uid }, keys, _pool.Select(v => v.Address).ToList(), Tip);
            ReplacedKeysSeed.FreeCoins(new[] { uid }, keys, 1_500);

            var block = bookings;
            if (between == "another vault's transfer") block = bookings.SelectMany(b => new[] { OwnersTransfer(other.Uid), b }).ToArray();
            else if (fixedOnes.Bookings != null) block = bookings.SelectMany((b, i) => new[] { fixedOnes.Bookings[i], b }).ToArray();
            var height = Next(retry: false);
            using (VaultFigureReads.Open())
                foreach (var tx in block)
                {
                    var (ok, why) = await Verify(tx, height);
                    Assert.True(ok, why);
                }

            var store = BridgeStoreReads.OpenAttestation();
            var checks = 0;
            if (between.EndsWith("key"))
                BtcPaymentBooking.BeforeApplyCheckForTests = () =>
                {
                    var key = between == "this vault's key" ? BtcAttestStore.ScriptRow(ReplacedKeysSeed.Script(uid, 1 + checks % keys))! : BtcAttestStore.ScriptRowForVault(other.Uid)!;
                    if (between == "this vault's key") key.RekeyDueSinceVfxHeight = height; // written on its row, and nothing a figure is made of
                    BtcAttestStore.SaveScript(key);
                    checks++;
                };
            try
            {
                var reads = await store.DuringAsync(() => Apply(height, block));
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
                if (fixedOnes.Requests is { } others)
                    Assert.All(others, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, between == "this vault's other booking" ? uid : other.Uid).State));
                if (between.EndsWith("key")) Assert.Equal(count, checks);
                var rows = reads.Where(r => r.Collection == BtcAttestStore.KeyCoins).ToList();
                var whole = rows.Count(r => r.Records >= keys);
                Console.WriteLine($"{count} bookings with {between} between: the list of {keys} keys read {whole} times, {rows.Sum(r => r.Records)} rows in {rows.Count} reads");
                Assert.InRange(whole, 1, 2);
                Assert.InRange(rows.Sum(r => r.Records), keys, 2 * keys + 40 * count);
                Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, height + 1, useTotals: false), BtcWithdrawals.ReadSweepFeesAhead(uid, null, height + 1));
            }
            finally { BtcPaymentBooking.BeforeApplyCheckForTests = null; }
        }

        /// <summary>
        /// The same comparison through the node's own blocks: moves and the new keys they bring, payments to replaced keys, the sweeps that take
        /// them, both kinds of booking and a Bitcoin reorganisation that takes the last payments back.
        /// </summary>
        [Fact]
        public async Task TheKeptListsOfABlock_AreAFreshReadingAfterEachWrite_ThroughMovesSweepsBookingsAndAReorganisation()
        {
            await Start();
            using var heights = new KeyListHeights(this);
            using var watch = new KeptKeyListsWatch();
            var (uid, script) = await VaultOfKeys(6);
            Script[] Replaced() => BtcAttestStore.ScriptRowsForVault(uid).Where(k => k.RetiredAtVfxHeight > 0).Select(k => Script.FromHex(k.ScriptHex)).ToArray();
            await MineAndReport(Pay(script, 3_000_000_000));
            await MineAndReport(Pay(null, Replaced().SelectMany((s, i) => new[] { (s, 40_000L + i), (s, 600L) }).ToArray()));
            await Apply(Next(retry: true));
            List<VaultWithdrawalRow> Sweeps() => BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep).ToList();
            Assert.NotEmpty(Sweeps());
            watch.Check();

            var fixedOnes = await BookingsOfFixedRequests(uid, script, 6);
            var plain = await BookingsWithTheirRequests(uid, script, 6);
            await ValidThenApply(Next(retry: false), plain.Bookings.SelectMany((b, i) => new[] { fixedOnes.Bookings[i], b }).ToArray());
            Assert.All(plain.Requests.Concat(fixedOnes.Requests), r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
            watch.Check();

            // Bitcoin confirms the sweeps, and the vault moves once more: the coins that were too small for a sweep stay under their keys.
            for (var round = 0; round < 6 && Sweeps().Count > 0; round++)
            {
                await MineAndReport(Sweeps().Select(w => BtcTx.Parse(w.Pins[^1].TxHex, Network.Main)).ToArray());
                await Apply(Next(retry: true));
            }
            Assert.Empty(Sweeps());
            await AddKey(uid);
            await MineAndReport(Pay(null, Replaced().Select((s, i) => (s, 30_000L + i)).ToArray()));
            await Apply(Next(retry: true));
            Assert.NotEmpty(Sweeps());
            await MineAndReport(Pay(null, Replaced().Select((s, i) => (s, 700L + i)).ToArray()));
            var before = BtcAttestStore.ReadCoinsByKey(uid).Sum(k => k.FreeCount);
            Assert.Equal(Replaced().Length, before);
            watch.Check();

            var shared = BtcAttestStore.GetMeta()!.EventsThroughHeight - 2 * (BtcAttestRules.Depth + 1);
            var branch = _btc.ForkAfter(shared);
            branch.MineEmpty((int)(_btc.Tip - shared) + 2);
            var headers = (int)(BtcAttestStore.GetMeta()!.TipHeight - shared) + 1;
            await ValidThenApply(Tip + 1, Signed(BtcBlockScanner.BuildRewind(shared, branch.HeaderHexes(shared + 1, shared + headers), BtcAttestRules.EpochOf(Tip + 1))));
            await Apply(Next(retry: true));
            watch.Check();
            Assert.Empty(BtcAttestStore.ReadCoinsByKey(uid));
            Console.WriteLine($"{watch.Compared} writes compared, {watch.WithKeys} with keys, {watch.Followed} lists that were kept");
            Assert.True(watch.WithKeys > 40 && watch.Followed > 40, $"{watch.WithKeys} compared, {watch.Followed} kept");
        }
    }
}
