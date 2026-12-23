using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A measurement of the vault-withdrawal retry passes against many waiting withdrawal requests, under the custom
    /// testnet's rules (every rule of the release active), at a block above every one of its heights:
    /// <list type="bullet">
    /// <item>the start of a block that retries every waiting request (every BtcAttestRules.TakeRetryBlocks blocks), and the
    /// start of the next block, with requests spread over many vaults whose coins are all held by a withdrawal paying the
    /// same fee rate, so none can be fixed or take coins;</item>
    /// <item>the start of a block after such a retry ran out of the block's coin-read budget (BtcWithdrawals.PinCoinReadBudget),
    /// so the requests it did not reach are held back and tried again at every block start;</item>
    /// <item>a Bitcoin report that brings a coin to a vault with many waiting requests.</item>
    /// </list>
    /// Each reports wall times and the withdrawal rows the store hands back (counted through <see cref="CountedAttestStore"/>),
    /// and asserts that count, which is the same on every run (in the order of vaults each block fixes, for the held
    /// requests), and that every request is still waiting afterwards. The count
    /// is what queries return, not what the database reads to answer them: the expiry's query and the query of a block's own
    /// requests return nothing here, yet LiteDB answers both through the index on the state alone (the plan is reported), so
    /// it reads every waiting row for each, at every block.
    ///
    /// The small cases run in the normal suite. The large ones are a measurement and run only when asked: VFX_TIMING=1 runs
    /// 10,000 and 100,000 requests, VFX_TIMING=max also 1,000,000, VFX_TIMING=1000000 that size alone. Without it they return
    /// at once. The database is made under TMPDIR (1,000,000 requests take about 4 GB).
    /// </summary>
    [Collection("DbContextSequential")]
    public class TimingWithdrawalRetryLoadTests : IDisposable
    {
        private const long RetryHeight = 210_000;   // a multiple of the 30-block retry, above every custom testnet height
        private const long PlainHeight = RetryHeight + 1;
        private const long RequestFeeRate = 1;
        private const long RequestSats = BtcWithdrawals.MinRequestSats; // the smallest request a vault takes from Globals.WithdrawalMinimumHeight
        private const int RowsPerVault = 100;
        /// <summary>
        /// The block's coin-read budget, and the free coins of the vault that spends it: the node's own (50,000) for the
        /// measured sizes, a smaller one (BtcWithdrawals.PinCoinReadBudgetForTests) for the small case in the normal suite.
        /// </summary>
        private static int BudgetCoins(int rows) => rows <= 5_000 ? 500 : BtcWithdrawals.PinCoinReadBudget;

        private readonly ITestOutputHelper _out;
        private readonly string _tempRoot;
        private readonly Dictionary<FieldInfo, object?> _priorFields;
        private readonly List<Bitcoin.ElectrumX.ClientSettings> _priorClientSettings = Globals.ClientSettings;
        private readonly StunServer[] _priorStun = Globals.STUNServers.ToArray();
        private readonly Dictionary<string, decimal> _priorBurns = new(Globals.ForgedVfxBurns, StringComparer.Ordinal);
        private readonly long _priorVbtcPrivacyGate = Globals.VbtcPrivacyDisableHeight;
        private readonly Dictionary<string, decimal> _priorCorrections = new(Globals.ShieldedSupplyCorrections, StringComparer.Ordinal);

        public TimingWithdrawalRetryLoadTests(ITestOutputHelper output)
        {
            _out = output;
            _priorFields = typeof(Globals).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => !f.IsLiteral && !f.IsInitOnly)
                .ToDictionary(f => f, f => f.GetValue(null));
            Globals.IsTestNet = true;
            Globals.IsCustomTestNet = true;
            Globals.ApplyNetworkHeights();
            _tempRoot = Path.Combine(Path.GetTempPath(), $"timing_retry_load_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            StateWriteContext.Clear();
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = RetryHeight - 1 };
            // The rules the measured blocks run under: every request at least the minimum a vault takes.
            Assert.True(RetryHeight >= Globals.WithdrawalMinimumHeight, $"the withdrawal minimum starts at {Globals.WithdrawalMinimumHeight}");
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            StateWriteContext.Clear();
            BtcWithdrawals.PinCoinReadBudgetForTests = null;
            foreach (var (field, value) in _priorFields)
                field.SetValue(null, value);
            Globals.VbtcPrivacyDisableHeight = _priorVbtcPrivacyGate;
            Globals.ClientSettings = _priorClientSettings;
            Globals.STUNServers = new ConcurrentBag<StunServer>(_priorStun);
            Globals.ForgedVfxBurns.Clear();
            foreach (var kv in _priorBurns) Globals.ForgedVfxBurns[kv.Key] = kv.Value;
            Globals.ShieldedSupplyCorrections.Clear();
            foreach (var kv in _priorCorrections) Globals.ShieldedSupplyCorrections[kv.Key] = kv.Value;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Hex(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();
        private static string Uid(int vault) => Hex("vault-" + vault)[..32] + ":1";
        private static string KeyScript(string uid) => "5120" + Hex("key-" + uid);
        private static string Owner(string uid) => "x" + Hex("owner-" + uid)[..33];
        /// <summary>The block the vaults' pinned withdrawals were fixed at: past BtcAttestRules.StuckPinBlocks, so each is looked at as one that may be taken from.</summary>
        private const long PinnedAt = RetryHeight - 3_000;
        private static readonly string Destination = "0014" + Hex("destination")[..40];

        /// <summary>
        /// Large cases run only when asked: VFX_TIMING=1 up to 100,000 rows, VFX_TIMING=max every size, VFX_TIMING=&lt;rows&gt;
        /// that size alone (the small case still runs).
        /// </summary>
        private static bool Skipped(int rows)
        {
            var asked = Environment.GetEnvironmentVariable("VFX_TIMING");
            if (rows <= 5_000) return false;
            if (asked == "max") return false;
            if (asked == "1") return rows > 100_000;
            return !(int.TryParse(asked, out var only) && only == rows);
        }

        private void Note(string line) => _out.WriteLine(line);

        private static readonly string[] Tables = { BtcAttestStore.Withdrawals, BtcAttestStore.Coins, BtcAttestStore.Scripts, BtcAttestStore.Payments, BtcAttestStore.Meta, BtcAttestStore.Totals };

        /// <summary>Queries and rows read per table of the attestation store.</summary>
        private static string Reads(CountedAttestStore counts) =>
            string.Join("; ", Tables.Where(t => counts.Queries(t) > 0).Select(t => $"{t} {counts.Queries(t):N0} queries / {counts.Documents(t):N0} rows"));

        private void NoteMachine() =>
            Note($"machine: {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, "
                + $"{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1L << 30)} GB, temp {Path.GetTempPath()}, "
                + $"database {new FileInfo(Path.Combine(_tempRoot, "Databases" + (Globals.IsTestNet ? "TestNet" : ""))).FullName}");

        /// <summary>Seeding in transactions of this many writes: the store's own save methods, committed in batches.</summary>
        private const int SeedBatch = 5_000;

        private static void InBatches(int count, Action<int> write)
        {
            var db = DbContext.DB_BtcAttest;
            for (var start = 0; start < count; start += SeedBatch)
            {
                db.BeginTrans();
                for (var i = start; i < Math.Min(count, start + SeedBatch); i++) write(i);
                db.Commit();
            }
        }

        /// <summary>
        /// The Bitcoin view (its tip well past every coin), and <paramref name="vaults"/> vaults, each a vBTC V2 contract with
        /// an owner, one key, and one coin held by a withdrawal fixed <see cref="PinnedAt"/> at <see cref="RequestFeeRate"/>:
        /// no coin is free, and the held one is looked at for every request but cannot be taken by one paying the same rate.
        /// </summary>
        private static void SeedVaults(int vaults)
        {
            BtcAttestStore.SaveMeta(new AttestationMetaRow { CheckpointHeight = 100, TipHeight = 900_000, TipHash = Hex("tip"), EventsThroughHeight = 900_000 });
            for (var v = 0; v < vaults; v++) SaveContract(Uid(v));
            InBatches(vaults, v =>
            {
                var uid = Uid(v);
                var script = KeyScript(uid);
                SaveKey(uid, script);
                var outpoint = BtcAttestStore.OutpointKey(Hex("coin-" + uid), 0);
                var pinned = new VaultWithdrawalRow
                {
                    Ref = $"{Hex("pinned-" + uid)}|{uid}", SmartContractUID = uid, RequestHash = Hex("pinned-" + uid), Requester = Owner(uid),
                    AmountSats = 500_000, DestinationScriptHex = Destination, FeeRate = RequestFeeRate, RequestVfxHeight = PinnedAt, State = VaultWithdrawalState.Pinned,
                    Pins = new List<VaultPin> { new() { Txid = Hex("pin-" + uid), Inputs = new List<string> { outpoint }, FeeRate = RequestFeeRate, FeeSats = 154, DestinationSats = 500_000, ChangeSats = 499_846, PinnedAtVfxHeight = PinnedAt } },
                };
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    Outpoint = outpoint, SmartContractUID = uid, ValueSats = 1_000_000, Status = VaultCoinStatus.Pinned, PinnedToRef = pinned.Ref, CreatedInHeight = 500, ScriptHex = script,
                }, null);
                BtcAttestStore.SaveWithdrawal(pinned);
            });
        }

        private static void SaveContract(string uid) =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = Owner(uid), OwnerAddress = Owner(uid),
            });

        private static void SaveKey(string uid, string script) =>
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = uid, DepositAddress = "tb1p" + Hex("address-" + uid)[..58], CreatedAtVfxHeight = 1_000, WatchFromBitcoinHeight = 100,
            });

        /// <summary>
        /// <paramref name="rows"/> waiting requests of <see cref="RequestSats"/> at <see cref="RequestFeeRate"/>, spread evenly
        /// over the first vaults, <see cref="RowsPerVault"/> to a vault, requested over the 300 blocks before
        /// <see cref="RetryHeight"/> (none past its window), by the vault's owner.
        /// </summary>
        private static void SeedWaiting(int rows, int vaults, string tag = "waiting", Func<int, string>? uidOf = null)
        {
            InBatches(rows, i =>
            {
                var uid = uidOf?.Invoke(i) ?? Uid(i % vaults);
                var hash = Hex($"{tag}-{i}");
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = $"{hash}|{uid}", SmartContractUID = uid, RequestHash = hash, Requester = Owner(uid),
                    AmountSats = RequestSats, DestinationScriptHex = Destination, FeeRate = RequestFeeRate,
                    RequestVfxHeight = RetryHeight - 1 - (i % 300), State = VaultWithdrawalState.Waiting,
                });
            });
        }

        /// <summary>
        /// A vault with <paramref name="coins"/> free coins of 546 sats and <paramref name="requests"/> requests of 100,000
        /// sats each, at a higher fee rate than every other request (so first in the retry's order), that its 50 largest free
        /// coins (27,300 sats) cannot pay. Trying one of them reads every free coin of the vault: as many as the block's
        /// coin-read budget.
        /// </summary>
        private static string SeedBudgetVault(int requests, int coins)
        {
            const int vault = 9_999_999;
            var uid = Uid(vault);
            var script = KeyScript(uid);
            SaveContract(uid);
            SaveKey(uid, script);
            InBatches(coins, i => BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                Outpoint = BtcAttestStore.OutpointKey(Hex("small-coin-" + i), 0), SmartContractUID = uid, ValueSats = BtcCanonicalWithdrawal.DustSats,
                Status = VaultCoinStatus.Unspent, CreatedInHeight = 500, ScriptHex = script,
            }, null));
            InBatches(requests, i =>
            {
                var hash = Hex("budget-" + i);
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = $"{hash}|{uid}", SmartContractUID = uid, RequestHash = hash, Requester = Owner(uid),
                    AmountSats = 100_000, DestinationScriptHex = Destination, FeeRate = RequestFeeRate + 1,
                    RequestVfxHeight = RetryHeight - 1 - i, State = VaultWithdrawalState.Waiting,
                });
            });
            return uid;
        }

        /// <summary>The index LiteDB chooses for the expiry's query, and what it filters by without one.</summary>
        private static string ExpiryPlan() => Plan(DbContext.DB_BtcAttest.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Query()
            .Where(x => x.State == VaultWithdrawalState.Waiting && x.RequestVfxHeight < PlainHeight - VBTCWithdrawalRequest.EXPIRY_BLOCKS).GetPlan());

        /// <summary>The same for the query of a block's own requests (BtcAttestStore.WaitingWithdrawalsRequestedAt).</summary>
        private static string OwnRequestsPlan() => Plan(DbContext.DB_BtcAttest.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Query()
            .Where(x => x.State == VaultWithdrawalState.Waiting && x.RequestVfxHeight == PlainHeight).GetPlan());

        private static string Plan(BsonDocument plan) =>
            $"index {plan["index"]?["name"]} ({plan["index"]?["expr"]}, cost {plan["index"]?["cost"]}), then filter {plan["filters"]}";

        private static int Waiting() => DbContext.DB_BtcAttest.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Count(x => x.State == VaultWithdrawalState.Waiting);
        private static int Held() => BtcAttestStore.WithdrawalsHeldByPinBudget().Count;

        private static double Time(Action run)
        {
            var clock = Stopwatch.StartNew();
            run();
            clock.Stop();
            return clock.Elapsed.TotalMilliseconds;
        }

        /// <summary>
        /// The withdrawal steps of a block's start as the node's block start runs them (BtcAttestApply.OnBlockStart): the vault
        /// figures first (built once, from the rows, at the first block that runs them), then the withdrawals. The figures
        /// once built make every saved withdrawal row read its stored copy for the claims it holds (BtcAttestStore.SaveWithdrawal).
        /// </summary>
        private static void BlockStart(long height)
        {
            Globals.LastBlock = new Block { Height = height - 1 };
            VaultFigures.OnBlockStart(height);
            BtcWithdrawals.OnBlockStart(height);
        }

        /// <summary>The vault figures built from the seeded rows, as the first block start from their height builds them: not timed.</summary>
        private static void BuildFigures()
        {
            VaultFigures.OnBlockStart(RetryHeight);
            Assert.True(VaultFigures.Built());
        }

        /// <summary>
        /// Case 1. <paramref name="rows"/> waiting requests over rows / 100 vaults, none of which can be fixed or take coins.
        /// The block that retries every waiting request is handed every one of them twice; the next block is handed none,
        /// though its expiry query reads them all inside the database. After a block's transactions, the query of its own
        /// requests (none here) is timed too.
        /// </summary>
        [Theory]
        [InlineData(2_000)]
        [InlineData(10_000)]
        [InlineData(100_000)]
        [InlineData(1_000_000)]
        public void BlockStarts_WithManyWaitingRequests_NoneTakeable(int rows)
        {
            if (Skipped(rows)) return;
            var vaults = rows / RowsPerVault;
            var seeding = Time(() =>
            {
                SeedVaults(vaults);
                SeedWaiting(rows, vaults);
            });
            BuildFigures();
            Assert.Equal(rows, Waiting());
            Note($"{rows:N0} waiting requests over {vaults:N0} vaults, seeded in {seeding / 1000:N1} s");

            // The first retry writes why each waits; on the chain each was tried when its own block applied, so later retries
            // find that already written. Timed both ways.
            var first = Time(() => BlockStart(RetryHeight));
            var retry = Time(() => BlockStart(RetryHeight));
            var plain = Time(() => BlockStart(PlainHeight));
            var plainAgain = Time(() => BlockStart(PlainHeight));
            Note($"block start at {RetryHeight:N0} (retries every waiting request): {first:N0} ms the first time, {retry:N0} ms again");
            Note($"block start at {PlainHeight:N0} (no retry of every request): {plain:N0} ms, {plainAgain:N0} ms again");
            Assert.Equal(0, Held());
            Note($"the expiry's query (BtcAttestStore.WaitingWithdrawalsRequestedBefore) as LiteDB plans it: {ExpiryPlan()}");
            Note($"the query of a block's own requests (BtcAttestStore.WaitingWithdrawalsRequestedAt) as LiteDB plans it: {OwnRequestsPlan()}");
            // After every block's transactions, the block's own requests are tried (none here): timed for its query alone.
            var ownRequests = Time(() => BtcWithdrawals.OnBlockTransactionsApplied(PlainHeight));
            Note($"after the transactions of block {PlainHeight:N0} (its own requests tried; it has none): {ownRequests:N0} ms");

            var counts = CountedAttestStore.Install();
            var countedRetry = Time(() => BlockStart(RetryHeight));
            var retryRows = counts.Documents(BtcAttestStore.Withdrawals);
            Note($"reads at {RetryHeight:N0}: {Reads(counts)}");
            counts.Reset();
            var countedPlain = Time(() => BlockStart(PlainHeight));
            var plainRows = counts.Documents(BtcAttestStore.Withdrawals);
            Note($"withdrawal rows read, counted: {retryRows:N0} at {RetryHeight:N0} ({countedRetry:N0} ms with the counting), {plainRows:N0} at {PlainHeight:N0} ({countedPlain:N0} ms)");
            Note($"reads at {PlainHeight:N0}: {Reads(counts)}");
            NoteMachine();

            // A plain block start is handed no waiting row: the expiry's query returns only the rows falling due (none here). The retry block
            // reads every waiting row twice (the retry of every waiting request, and the search for bridge exit parts to
            // refund among every waiting row, BtcWithdrawals.RefundUnpaidExitParts) and every pinned row twice (the fee
            // raise of stuck exits and sweeps reads every pinned row; the retry reads each vault's pinned rows once, the holder
            // of the vault's coin among them, not read again as its holder).
            Assert.Equal(rows, Waiting());
            Assert.Equal(0, plainRows);
            Assert.Equal(2L * rows + 2L * vaults, retryRows);
        }

        /// <summary>
        /// Case 2. <paramref name="held"/> waiting requests over held / 100 vaults, none of which can be fixed, and a vault
        /// with as many free coins as the block's coin-read budget (<see cref="SeedBudgetVault"/>). The block that retries
        /// every waiting request tries that vault's first request first, reads the budget, and leaves every request after it
        /// held back; each later block start reads every held request again, tries them vault by vault in the block's order
        /// until a request of that vault reads the budget again, and leaves the rest held.
        /// </summary>
        [Theory]
        [InlineData(2_000)]
        [InlineData(10_000)]
        [InlineData(100_000)]
        [InlineData(1_000_000)]
        public void BlockStarts_AfterTheBudgetHeldBackManyRequests(int held)
        {
            if (Skipped(held)) return;
            var vaults = held / RowsPerVault;
            const int budgetRequests = 40; // one spends the budget at each block start, so it lasts the 30 blocks to the next retry
            var budget = BudgetCoins(held);
            if (budget != BtcWithdrawals.PinCoinReadBudget) BtcWithdrawals.PinCoinReadBudgetForTests = budget;
            var seeding = Time(() =>
            {
                SeedVaults(vaults);
                SeedWaiting(held, vaults);
                SeedBudgetVault(budgetRequests, budget);
            });
            BuildFigures();
            Note($"{held:N0} waiting requests over {vaults:N0} vaults and a vault of {budget:N0} free coins (the block's coin-read budget) with {budgetRequests} requests, seeded in {seeding / 1000:N1} s");

            var retry = Time(() => BlockStart(RetryHeight));
            var heldAfterRetry = Held();
            Note($"block start at {RetryHeight:N0} (retries every waiting request, the budget spent by the first): {retry:N0} ms; {heldAfterRetry:N0} requests held back");
            // All but the budget vault's first request, which was tried and waits for coins.
            Assert.Equal(held + budgetRequests - 1, heldAfterRetry);

            var plain = new List<double>();
            for (var h = PlainHeight; h < PlainHeight + 3; h++)
            {
                var height = h;
                plain.Add(Time(() => BlockStart(height)));
            }
            var heldAfter = Held();
            Note($"block starts at {PlainHeight:N0}..{PlainHeight + 2:N0} (each tries the held requests again): {string.Join(", ", plain.Select(t => $"{t:N0} ms"))}; {heldAfter:N0} still held");

            var counts = CountedAttestStore.Install();
            var counted = Time(() => BlockStart(PlainHeight + 3));
            var rowsRead = counts.Documents(BtcAttestStore.Withdrawals);
            var reads = Reads(counts);
            var heldNow = Held();
            Note($"withdrawal rows read by the block start at {PlainHeight + 3:N0}, counted: {rowsRead:N0} ({counted:N0} ms with the counting); {heldNow:N0} still held");
            Note($"reads: {reads}");
            NoteMachine();

            // The budget vault's request first in each round's order is tried and spends the budget; the requests of vaults
            // ahead of it in that order are tried in full and wait for coins; every other held request stays held.
            Assert.Equal(held + budgetRequests, Waiting());
            // Every held row is read. Each request tried in full but the budget vault's stops being held, and its vault's pinned
            // row, which is also its coin's holder (read once), is read for the coins it might take (the budget vault has none);
            // each request tried in full, the budget vault's too, is saved with why it waits now, which reads its stored copy first.
            var triedInFull = heldAfter - heldNow - 1;
            Assert.InRange(triedInFull, 0, vaults);
            Assert.Equal(heldAfter + triedInFull + (triedInFull + 1), rowsRead);
        }

        /// <summary>
        /// Case 3. One vault with <paramref name="rows"/> waiting requests, none of which can be fixed, and a Bitcoin report
        /// that brings it a coin too small to pay any of them: every waiting request of the vault is tried again.
        /// </summary>
        [Theory]
        [InlineData(2_000)]
        [InlineData(10_000)]
        [InlineData(100_000)]
        [InlineData(1_000_000)]
        public void AReportBringingACoin_ToAVaultWithManyWaitingRequests(int rows)
        {
            if (Skipped(rows)) return;
            var seeding = Time(() =>
            {
                SeedVaults(1);
                SeedWaiting(rows, 1);
            });
            BuildFigures();
            var uid = Uid(0);
            Note($"{rows:N0} waiting requests on one vault, seeded in {seeding / 1000:N1} s");
            BlockStart(PlainHeight); // a report is applied inside a block, after its start opened the block's coin-read budget

            var timings = new List<double>();
            long rowsRead = 0;
            CountedAttestStore? counts = null;
            for (var arrival = 0; arrival < 3; arrival++)
            {
                if (arrival == 2) counts = CountedAttestStore.Install();
                var txid = Hex("arrival-" + arrival);
                var coin = new VaultCoinRow
                {
                    Outpoint = BtcAttestStore.OutpointKey(txid, 0), SmartContractUID = uid, ValueSats = 100, Status = VaultCoinStatus.Unspent,
                    CreatedInHeight = 899_000, ScriptHex = KeyScript(uid),
                };
                BtcAttestStore.SaveCoin(coin, null); // as the report's apply writes it, before the withdrawals are told
                var effects = new List<BtcCoinEffect> { new() { Outpoint = coin.Outpoint, SmartContractUID = uid, Sats = 100, Txid = txid, BitcoinHeight = 899_000, ScriptHex = coin.ScriptHex } };
                timings.Add(Time(() => BtcWithdrawals.OnCoinsChanged(effects, new Transaction { Hash = Hex("report-" + arrival) }, PlainHeight)));
            }
            rowsRead = counts!.Documents(BtcAttestStore.Withdrawals);
            Note($"a report bringing a coin to the vault: {string.Join(", ", timings.Select(t => $"{t:N0} ms"))} (the first writes why each waits; the last counted)");
            Note($"withdrawal rows read by the counted report: {rowsRead:N0}; {Reads(counts)}");
            NoteMachine();

            // Every waiting row of the vault, and its pinned row (the coins a fee rate may take), which is also the coin's holder
            // and is not read again as that.
            Assert.Equal(rows, Waiting());
            Assert.Equal(rows + 1L, rowsRead);
        }
    }
}
