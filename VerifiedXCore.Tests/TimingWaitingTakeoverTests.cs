using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A measurement of the start of a block (BtcWithdrawals.OnBlockStart) on a vault with many waiting withdrawal requests
    /// past their 360-block window and many pinned withdrawals of one coin each. Each waiting request is kept past its
    /// window while a pinned one that pays less is still moving (KeptForTakeoverUntil); one fresh low-fee pin keeps them all.
    /// The test reports the wall time of one block start and counts the coin and key lookups it makes (queries on the coin
    /// and key tables, through <see cref="CountedAttestStore"/>), and asserts those counts, which are the same on every run.
    ///
    /// The small case runs in the normal suite. The large cases (300 and 3,000 requests against 1,000 pins) are a
    /// measurement and run only when asked: set VFX_TIMING=1. Without it they return at once.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TimingWaitingTakeoverTests : IDisposable
    {
        private const long VfxHeight = 10_001;          // not a multiple of the 30-block takeover retry
        private const long WaitingFeeRate = 20;
        private const long HigherFeeRate = 50;          // pins that pay more than the waiting requests: never takeable by them
        private const long LowFeeRate = 2;              // the one pin that pays less, fresh, keeps every waiting request
        private readonly ITestOutputHelper _out;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorTestNet = Globals.IsTestNet;

        public TimingWaitingTakeoverTests(ITestOutputHelper output)
        {
            _out = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), $"timing_takeover_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.IsTestNet = false;
            StateWriteContext.Clear();
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = VfxHeight - 1 };
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            StateWriteContext.Clear();
            Globals.IsTestNet = _priorTestNet;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Hex(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

        /// <summary>
        /// The vault's key, <paramref name="pins"/> pinned withdrawals each holding one coin of it (one at a low fee rate,
        /// pinned ten blocks ago; the rest paying more than the waiting requests), and <paramref name="requests"/> waiting
        /// requests made 400 blocks ago. Written through the store's own save methods.
        /// </summary>
        private static string Seed(int requests, int pins)
        {
            var uid = Hex("vault")[..32] + ":1";
            var script = "5120" + Hex("vault-key");
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = uid, DepositAddress = "bc1pvault", CreatedAtVfxHeight = 100, WatchFromBitcoinHeight = 1,
            });
            var elsewhere = "0014" + Hex("destination")[..40];
            for (var i = 0; i < pins; i++)
            {
                var txid = Hex("coin-" + i);
                var outpoint = BtcAttestStore.OutpointKey(txid, 0);
                var rate = i == 0 ? LowFeeRate : HigherFeeRate;
                var pinnedAt = i == 0 ? VfxHeight - 10 : VfxHeight - 500;
                var row = new VaultWithdrawalRow
                {
                    Ref = $"{Hex("pinned-" + i)}|{uid}", SmartContractUID = uid, RequestHash = Hex("pinned-" + i), Requester = "xPinner",
                    AmountSats = 5_000, DestinationScriptHex = elsewhere, FeeRate = rate, RequestVfxHeight = pinnedAt, State = VaultWithdrawalState.Pinned,
                    Pins = new List<VaultPin> { new() { Txid = Hex("pin-" + i), Inputs = new List<string> { outpoint }, FeeRate = rate, FeeSats = 1_000, DestinationSats = 5_000, PinnedAtVfxHeight = pinnedAt } },
                };
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    Outpoint = outpoint, SmartContractUID = uid, ValueSats = 10_000, Status = VaultCoinStatus.Pinned, PinnedToRef = row.Ref,
                    CreatedInHeight = 100, ScriptHex = script,
                }, null);
                BtcAttestStore.SaveWithdrawal(row);
            }
            for (var i = 0; i < requests; i++)
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = $"{Hex("waiting-" + i)}|{uid}", SmartContractUID = uid, RequestHash = Hex("waiting-" + i), Requester = "xWaiter",
                    AmountSats = 854, DestinationScriptHex = elsewhere, FeeRate = WaitingFeeRate,
                    RequestVfxHeight = VfxHeight - VBTCWithdrawalRequest.EXPIRY_BLOCKS - 40, State = VaultWithdrawalState.Waiting,
                });
            return uid;
        }

        /// <summary>
        /// The coin and key lookups one block start makes. The pins that pay more than the waiting requests are passed over on
        /// their fee rate alone, with no lookup. Two index ranges give the vault's current key (one document).
        /// The low-fee pin's one coin names that same script, so it needs one coin lookup and no further key lookup.
        /// Before, every input of every pin was looked up for every request: requests x pins of each.
        /// </summary>
        private static long ExpectedCoinLookups(int requests, int pins) => 1;
        private static long ExpectedKeyLookups(int requests, int pins) => 2;

        /// <summary>
        /// Every fixed withdrawal of the vault keeps the waiting requests (all are moving and pay less), each on several coins: a
        /// block start reads the coins of one of them, whatever their number, and every request stays.
        /// </summary>
        [Theory]
        [InlineData(5)]
        [InlineData(60)]
        public void OneBlockStart_ReadsTheCoinsOfOneFixedWithdrawal_HoweverManyKeepARequest(int pins)
        {
            const int CoinsEach = 7, Requests = 4;
            var uid = Seed(Requests, 1);
            var vaultScript = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            for (var i = 0; i < pins; i++)
            {
                var reference = $"{Hex("many-" + i)}|{uid}";
                var inputs = Enumerable.Range(0, CoinsEach).Select(n => BtcAttestStore.OutpointKey(Hex($"many-coin-{i}-{n}"), 0)).ToList();
                foreach (var outpoint in inputs)
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        Outpoint = outpoint, SmartContractUID = uid, ValueSats = 10_000, Status = VaultCoinStatus.Pinned, PinnedToRef = reference,
                        CreatedInHeight = 100, ScriptHex = vaultScript,
                    }, null);
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = reference, SmartContractUID = uid, RequestHash = Hex("many-" + i), Requester = "xPinner", AmountSats = 5_000,
                    DestinationScriptHex = "0014" + Hex("destination")[..40], FeeRate = 1, RequestVfxHeight = VfxHeight - 20, State = VaultWithdrawalState.Pinned,
                    Pins = new List<VaultPin> { new() { Txid = Hex("many-pin-" + i), Inputs = inputs, FeeRate = 1, FeeSats = 1_000, DestinationSats = 5_000, PinnedAtVfxHeight = VfxHeight - 20 } },
                });
            }

            var counts = CountedAttestStore.Install();
            BtcWithdrawals.OnBlockStart(VfxHeight);

            Assert.Equal(CoinsEach, counts.Queries(BtcAttestStore.Coins));
            Assert.Equal(Requests, BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Waiting).Count);
        }

        [Theory]
        [InlineData(30, 100)]
        [InlineData(300, 1_000)]
        [InlineData(3_000, 1_000)]
        public void OneBlockStart_WithOverdueWaitingRequests_AgainstOneCoinPins(int requests, int pins)
        {
            var large = (long)requests * pins > 10_000;
            if (large && Environment.GetEnvironmentVariable("VFX_TIMING") != "1")
                return; // a measurement, run on request
            var uid = Seed(requests, pins);
            Assert.Equal(requests, BtcAttestStore.WaitingWithdrawalsRequestedBefore(VfxHeight - VBTCWithdrawalRequest.EXPIRY_BLOCKS).Count);

            // Timed on the database as the node opens it, then counted (the counting engine adds time of its own).
            var clock = Stopwatch.StartNew();
            BtcWithdrawals.OnBlockStart(VfxHeight);
            clock.Stop();
            _out.WriteLine($"{requests:N0} waiting requests x {pins:N0} one-coin pins, one block start: {clock.Elapsed.TotalMilliseconds:N0} ms");

            var counts = CountedAttestStore.Install();
            var counted = Stopwatch.StartNew();
            BtcWithdrawals.OnBlockStart(VfxHeight);
            counted.Stop();
            var coinLookups = counts.Queries(BtcAttestStore.Coins);
            var keyLookups = counts.Queries(BtcAttestStore.Scripts);
            _out.WriteLine($"the same block start again, counted: {coinLookups:N0} coin lookups, {keyLookups:N0} key lookups, "
                + $"{counts.Queries(BtcAttestStore.Withdrawals):N0} withdrawal-table queries ({counted.Elapsed.TotalMilliseconds:N0} ms with the counting)");
            Assert.Equal(ExpectedCoinLookups(requests, pins), coinLookups);
            Assert.Equal(ExpectedKeyLookups(requests, pins), keyLookups);
            Assert.Equal(1, counts.Documents(BtcAttestStore.Scripts));
            _out.WriteLine($"machine: {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, temp {Path.GetTempPath()}");

            // Every waiting request is still kept (the low-fee pin is moving), so every block start does the same again.
            Assert.Equal(requests, BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Waiting).Count);
            Assert.Equal(pins, BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Count);
        }
    }
}
