using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How long a waiting withdrawal is kept past its window for a pinned one that pays less (BtcWithdrawals.KeptForTakeoverUntil)
    /// tests the fee rate before it reads the pin's coins, and a block start asks one figure of the vault for all its waiting rows
    /// (LowestRateWaitedFor). These tests hold both to the answer of the earlier order (key first, for every waiting row), kept
    /// here as <see cref="KeptUntilKeyFirst"/>: for every waiting row and height, and at every block start over a run of blocks.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class WaitingTakeoverKeptUntilTests : IDisposable
    {
        private const long Base = 20_000;
        private const int StuckBlocks = 200;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorTestNet = Globals.IsTestNet;
        private readonly long _priorRecheck = Globals.WithdrawalDestinationRecheckHeight;
        private readonly long _priorExitTakeover = Globals.ExitPartTakeoverHeight;
        private readonly int? _priorStuck = BtcAttestRules.StuckPinBlocksOverride;

        public WaitingTakeoverKeptUntilTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"kept_until_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.IsTestNet = false;
            StateWriteContext.Clear();
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Base };
            BtcAttestRules.StuckPinBlocksOverride = StuckBlocks;
            Globals.WithdrawalDestinationRecheckHeight = 0;          // a destination of the vault's own is judged
            Globals.ExitPartTakeoverHeight = Base + 150;            // exit parts count from here, inside the heights tried
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            StateWriteContext.Clear();
            BtcAttestRules.StuckPinBlocksOverride = _priorStuck;
            Globals.WithdrawalDestinationRecheckHeight = _priorRecheck;
            Globals.ExitPartTakeoverHeight = _priorExitTakeover;
            Globals.IsTestNet = _priorTestNet;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Hex(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

        private static readonly MethodInfo OwnVaultDestination =
            typeof(BtcWithdrawals).GetMethod("OwnVaultDestination", BindingFlags.NonPublic | BindingFlags.Static)!;

        /// <summary>The earlier order, line for line: the pin's key read first, for every waiting row, then its fee rate.</summary>
        private static long KeptUntilKeyFirst(VaultWithdrawalRow waiting, IEnumerable<VaultWithdrawalRow> pinnedOnItsVault, long height)
        {
            if (waiting.IsBridgeExit || waiting.State != VaultWithdrawalState.Waiting || string.IsNullOrEmpty(waiting.DestinationScriptHex)) return 0;
            if (OwnVaultDestination.Invoke(null, new object?[] { waiting, height, null }) != null) return 0;
            long until = 0;
            var pinnedRows = pinnedOnItsVault.ToList();
            var current = BtcAttestStore.ScriptRowForVault(waiting.SmartContractUID);
            foreach (var pinned in pinnedRows)
            {
                if (pinned.IsSweep || pinned.State != VaultWithdrawalState.Pinned) continue;
                if (pinned.IsBridgeExit && height < Globals.ExitPartTakeoverHeight) continue;
                var newest = pinned.Pins.LastOrDefault(p => !p.Dead);
                if (newest == null) continue;
                if (current != null && BtcVaultKeys.KeyOfCoins(newest.Inputs)?.ScriptHex != current.ScriptHex) continue;
                var pays = newest.FeeRate > 0 ? newest.FeeRate : pinned.FeeRate;
                if (pays >= waiting.FeeRate) continue;
                var from = pinned.IsBridgeExit ? newest.PinnedAtVfxHeight : BtcWithdrawals.MovingSince(pinned);
                until = Math.Max(until, from + BtcAttestRules.StuckPinBlocks + BtcAttestRules.TakeRetryBlocks);
            }
            return until;
        }

        private sealed record Vault(string Uid, string? Current, string? Old, string Elsewhere);

        /// <summary>
        /// Two vaults. The first has a replaced key and a current one; its pinned rows spend coins of the current key (one coin,
        /// two coins, a coin held by two rows), of the old key, of both, a coin recorded without a script (the first key's), a coin
        /// that is not there, and no coin; at fee rates on both sides of the waiting rows', the pin's own or the row's; some
        /// moving since long ago, some fresh, one bumped; a sweep, a bridge exit part, a row no longer pinned, a row whose pins
        /// are all dead. The second vault has no key rows (its pins' keys are never read). Waiting rows on both at fee rates
        /// below, at and above every pin's, made at several heights, one paying the vault's own address, one with no
        /// destination, one that had a pin on a coin it still holds (closing it writes that coin).
        /// </summary>
        private static List<Vault> Seed()
        {
            var a = new Vault(Hex("vault-a")[..32] + ":1", "5120" + Hex("key-a-1"), "5120" + Hex("key-a-0"), "0014" + Hex("elsewhere-a")[..40]);
            var b = new Vault(Hex("vault-b")[..32] + ":1", null, null, "0014" + Hex("elsewhere-b")[..40]);
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = a.Old!, SmartContractUID = a.Uid, DepositAddress = "bc1pold", CreatedAtVfxHeight = 100, WatchFromBitcoinHeight = 1, Generation = 0 });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = a.Current!, SmartContractUID = a.Uid, DepositAddress = "bc1pnew", CreatedAtVfxHeight = 200, WatchFromBitcoinHeight = 1, Generation = 1 });

            string Coin(Vault v, string name, string? script, params string[] heldBy)
            {
                var outpoint = BtcAttestStore.OutpointKey(Hex($"{v.Uid}-coin-{name}"), 0);
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    Outpoint = outpoint, SmartContractUID = v.Uid, ValueSats = 10_000, Status = VaultCoinStatus.Pinned,
                    PinnedToRef = heldBy.FirstOrDefault(), AlsoPinnedTo = heldBy.Length > 1 ? heldBy.Skip(1).ToList() : null,
                    CreatedInHeight = 100, ScriptHex = script,
                }, null);
                return outpoint;
            }
            string Ref(Vault v, string name) => $"{Hex($"{v.Uid}-{name}")}|{v.Uid}";

            void Pinned(Vault v, string name, long rowRate, string[] inputs, long[] pinRates, long[] pinnedAt, bool[]? dead = null,
                VaultWithdrawalState state = VaultWithdrawalState.Pinned, bool sweep = false, bool exit = false)
            {
                var pins = new List<VaultPin>();
                for (var i = 0; i < pinRates.Length; i++)
                    pins.Add(new VaultPin
                    {
                        Txid = Hex($"{v.Uid}-{name}-pin-{i}"), Inputs = inputs.ToList(), FeeRate = pinRates[i], FeeSats = 1_000, DestinationSats = 5_000,
                        PinnedAtVfxHeight = pinnedAt[i], Dead = dead != null && dead[i],
                    });
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = sweep ? $"{BtcWithdrawals.SweepPrefix}{v.Uid}|g0@{pinnedAt[0]}#0" : exit ? $"exit:{Hex(name)}@{pinnedAt[0]}|{v.Uid}" : Ref(v, name),
                    SmartContractUID = v.Uid, RequestHash = Hex($"{v.Uid}-{name}"), Requester = "xPinner", AmountSats = 5_000,
                    DestinationScriptHex = sweep ? (v.Current ?? v.Elsewhere) : v.Elsewhere, FeeRate = rowRate, RequestVfxHeight = pinnedAt[0], State = state,
                    IsSweep = sweep, IsBridgeExit = exit, ExitBurnHash = exit ? Hex("burn-" + name) : null, Pins = pins,
                });
            }

            foreach (var v in new[] { a, b })
            {
                var cur1 = Coin(v, "cur1", v.Current, Ref(v, "p-cur1"), Ref(v, "waiting-held"));
                var cur2 = Coin(v, "cur2", v.Current, Ref(v, "p-cur2"));
                var cur3 = Coin(v, "cur3", v.Current, Ref(v, "p-cur23"));
                var shared = Coin(v, "shared", v.Current, Ref(v, "p-shared-a"), Ref(v, "p-shared-b"));
                var old = Coin(v, "old", v.Old, Ref(v, "p-old"));
                var noScript = Coin(v, "noscript", null, Ref(v, "p-noscript"));
                var missing = BtcAttestStore.OutpointKey(Hex($"{v.Uid}-coin-missing"), 0);
                var fresh = Base - 20;
                var long_ago = Base - 900;

                Pinned(v, "p-cur1", 3, new[] { cur1 }, new long[] { 3 }, new[] { fresh });
                Pinned(v, "p-cur2", 10, new[] { cur2 }, new long[] { 0 }, new[] { long_ago });                     // the row's rate
                Pinned(v, "p-cur23", 20, new[] { cur2, cur3 }, new long[] { 20 }, new[] { Base - 150 });
                Pinned(v, "p-shared-a", 4, new[] { shared }, new long[] { 4 }, new[] { Base - 60 });
                Pinned(v, "p-shared-b", 40, new[] { shared }, new long[] { 40 }, new[] { Base - 10 });
                Pinned(v, "p-bumped", 2, new[] { cur3 }, new long[] { 2, 5, 12 }, new[] { long_ago, Base - 300, Base - 5 });
                Pinned(v, "p-old", 1, new[] { old }, new long[] { 1 }, new[] { fresh });
                Pinned(v, "p-mixed", 1, new[] { cur1, old }, new long[] { 1 }, new[] { fresh });
                Pinned(v, "p-noscript", 1, new[] { noScript }, new long[] { 1 }, new[] { fresh });
                Pinned(v, "p-missing", 1, new[] { missing }, new long[] { 1 }, new[] { fresh });
                Pinned(v, "p-empty", 1, Array.Empty<string>(), new long[] { 1 }, new[] { fresh });
                Pinned(v, "p-dead-newest", 1, new[] { cur2 }, new long[] { 30, 1 }, new[] { Base - 40, Base - 30 }, new[] { false, true });
                Pinned(v, "p-all-dead", 1, new[] { cur2 }, new long[] { 1 }, new[] { fresh }, new[] { true });
                Pinned(v, "p-settled", 1, new[] { cur2 }, new long[] { 1 }, new[] { fresh }, state: VaultWithdrawalState.Settled);
                Pinned(v, "p-sweep", 1, new[] { old }, new long[] { 1 }, new[] { fresh }, sweep: true);
                Pinned(v, "p-exit", 1, new[] { cur3 }, new long[] { 1 }, new[] { Base - 100 }, exit: true);
                Pinned(v, "p-exit-raised", 6, new[] { cur3 }, new long[] { 6, 8 }, new[] { Base - 290, Base - 15 }, exit: true); // by less than double: counted from its newest all the same

                var made = new[] { Base - 700, Base - 500, Base - 400, Base - 361, Base - 200, Base };
                var rates = new long[] { 1, 2, 3, 4, 5, 10, 11, 12, 13, 20, 21, 40, 41, 100 };
                for (var i = 0; i < rates.Length; i++)
                    for (var j = 0; j < made.Length; j++)
                        if ((i + j) % 2 == 0)
                            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                            {
                                Ref = Ref(v, $"waiting-{i}-{j}"), SmartContractUID = v.Uid, RequestHash = Hex($"{v.Uid}-waiting-{i}-{j}"), Requester = "xWaiter",
                                AmountSats = 854, DestinationScriptHex = v.Elsewhere, FeeRate = rates[i], RequestVfxHeight = made[j], State = VaultWithdrawalState.Waiting,
                            });
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = Ref(v, "waiting-own"), SmartContractUID = v.Uid, RequestHash = Hex($"{v.Uid}-waiting-own"), Requester = "xWaiter", AmountSats = 854,
                    DestinationScriptHex = v.Current ?? v.Elsewhere, FeeRate = 100, RequestVfxHeight = Base - 400, State = VaultWithdrawalState.Waiting,
                });
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = Ref(v, "waiting-nodest"), SmartContractUID = v.Uid, RequestHash = Hex($"{v.Uid}-waiting-nodest"), Requester = "xWaiter", AmountSats = 854,
                    DestinationScriptHex = "", FeeRate = 100, RequestVfxHeight = Base - 400, State = VaultWithdrawalState.Waiting,
                });
                // Made first, so a block start closes it before the vault's other waiting rows are judged; its dead pin still
                // names cur1 among that coin's holders, so closing it writes cur1.
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = Ref(v, "waiting-held"), SmartContractUID = v.Uid, RequestHash = Hex($"{v.Uid}-waiting-held"), Requester = "xWaiter", AmountSats = 854,
                    DestinationScriptHex = v.Elsewhere, FeeRate = 1, RequestVfxHeight = Base - 2_000, State = VaultWithdrawalState.Waiting,
                    Pins = new List<VaultPin> { new() { Txid = Hex($"{v.Uid}-waiting-held-pin"), Inputs = new List<string> { cur1 }, FeeRate = 1, PinnedAtVfxHeight = Base - 1_900, Dead = true } },
                });
            }
            return new List<Vault> { a, b };
        }

        private static IEnumerable<long> Heights()
        {
            for (var h = Base - 10; h <= Base + 460; h++)
                if (h % BtcAttestRules.TakeRetryBlocks != 0) // a retry block pins waiting rows: a different state, not a different rule
                    yield return h;
        }

        [Fact]
        public void EveryWaitingRow_AtEveryHeight_IsKeptUntilTheSameBlock_AndTheVaultsFigureSaysTheSame()
        {
            var vaults = Seed();
            var answers = 0;
            var kept = 0;
            foreach (var v in vaults)
            {
                var pinned = BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Pinned);
                var inShort = FixedWithdrawal.OfVault(v.Uid);
                var waiting = BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Waiting);
                foreach (var h in Heights().Where(h => h % 5 == 0 || Math.Abs(h - Globals.ExitPartTakeoverHeight) <= 1))
                {
                    var waitedFor = BtcWithdrawals.LowestRateWaitedFor(v.Uid, inShort, h);
                    foreach (var row in waiting)
                    {
                        var before = KeptUntilKeyFirst(row, pinned, h);
                        Assert.Equal(before, BtcWithdrawals.KeptForTakeoverUntil(row, inShort, h));
                        var ownAddress = row.DestinationScriptHex == v.Current || string.IsNullOrEmpty(row.DestinationScriptHex); // waits for no other's coins
                        Assert.Equal(h <= before, waitedFor < row.FeeRate && !ownAddress);
                        answers++;
                        if (before > 0) kept++;
                    }
                }
            }
            // The cases are not all one answer: rows are kept until different blocks, and some are not kept at all.
            Assert.True(answers > 5_000, $"{answers} answers");
            Assert.InRange(kept, 1, answers - 1);
            var distinct = vaults.SelectMany(v =>
            {
                var pinned = BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Pinned);
                return BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Waiting).Select(r => KeptUntilKeyFirst(r, pinned, Base + 500));
            }).Distinct().Count();
            Assert.True(distinct >= 4, $"{distinct} distinct answers");
        }

        [Fact]
        public void BlockStarts_OverARunOfBlocks_CloseTheSameWaitingRows_AtTheSameHeights()
        {
            var vaults = Seed();
            var closedAt = new Dictionary<string, long>(StringComparer.Ordinal);
            var madeAt = vaults.SelectMany(v => BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Waiting)).ToDictionary(r => r.Ref, r => r.RequestVfxHeight, StringComparer.Ordinal);
            var keyed = vaults.SelectMany(v => BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Pinned))
                .Select(p => p.Pins.LastOrDefault(x => !x.Dead)).Where(p => p != null).Select(p => p!.Inputs).ToList();
            var keysAtStart = keyed.Select(i => BtcVaultKeys.KeyOfCoins(i)?.ScriptHex).ToList();
            var heldRef = $"{Hex($"{vaults[0].Uid}-waiting-held")}|{vaults[0].Uid}";
            var heldCoin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(Hex($"{vaults[0].Uid}-coin-cur1"), 0))!;
            Assert.Contains(heldRef, heldCoin.AlsoPinnedTo!);

            foreach (var h in Heights())
            {
                // What the earlier order closes at this block: every waiting row past its window and past the block it was kept to.
                var expected = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var v in vaults)
                {
                    var pinned = BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Pinned);
                    foreach (var row in BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Waiting))
                        if (row.RequestVfxHeight < h - VBTCWithdrawalRequest.EXPIRY_BLOCKS && h > KeptUntilKeyFirst(row, pinned, h))
                            expected.Add(row.Ref);
                }
                var waitingBefore = vaults.SelectMany(v => BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Waiting)).Select(r => r.Ref).ToHashSet(StringComparer.Ordinal);

                Globals.LastBlock = new Block { Height = h - 1 };
                BtcWithdrawals.OnBlockStart(h);

                var waitingAfter = vaults.SelectMany(v => BtcAttestStore.WithdrawalsOf(v.Uid, VaultWithdrawalState.Waiting)).Select(r => r.Ref).ToHashSet(StringComparer.Ordinal);
                var closed = new SortedSet<string>(waitingBefore.Where(r => !waitingAfter.Contains(r)), StringComparer.Ordinal);
                Assert.Equal(expected, closed);
                foreach (var r in closed) closedAt[r] = h;
                // Closing rows in a block start never moved the key any pinned row's coins are held under.
                Assert.Equal(keysAtStart, keyed.Select(i => BtcVaultKeys.KeyOfCoins(i)?.ScriptHex).ToList());
            }

            // Rows were closed at many different blocks, the held one first among its vault's, and its coin was written.
            Assert.True(closedAt.Values.Distinct().Count() >= 5, $"closed at {closedAt.Values.Distinct().Count()} heights");
            Assert.Equal(Base - 10, closedAt[heldRef]);
            Assert.DoesNotContain(heldRef, BtcAttestStore.Coin(heldCoin.Outpoint)!.AlsoPinnedTo ?? new List<string>());
            // And some were kept past their window for a pin that pays less, some not.
            var keptPast = closedAt.Count(c => c.Value > madeAt[c.Key] + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1 && c.Value > Base - 10);
            Assert.InRange(keptPast, 1, closedAt.Count - 1);
        }
    }
}
