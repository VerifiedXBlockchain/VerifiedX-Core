using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A measurement of the block producer's pass over its pool (TransactionData.ProcessTxPool, which judges every pool
    /// transaction) when the pool holds about 600 expensive NFT mints from distinct senders, against the block's read cap
    /// applied after it (LedgerIntegrityRules.WithinContractReadBudget, as BlockchainData applies it). The mint body is the
    /// heaviest of its kind that admission still takes: GetNFTId() (run by every read) first calls a 1,000-step function as
    /// many times as the read limits let it, and 60 functions never called each assign a chain as long as the limits let
    /// them; both found by search against admission itself. Every read-limit and read-budget rule is in force. Reports the
    /// body, its read units, one admission and one block-path check, the pass's wall time, and how many mints the cap keeps.
    ///
    /// A measurement, run only when asked: set VFX_TIMING=1 (VFX_TIMING_MINTS changes the 600). Without it the test
    /// returns at once.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TimingProducerPoolTests : IDisposable
    {
        private const long Gate = 8_000_000;
        private readonly ITestOutputHelper _out;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long[] _priorHeights =
        {
            Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight, Globals.ContractBlockReadBudgetHeight,
            Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
        };

        public TimingProducerPoolTests(ITestOutputHelper output)
        {
            _out = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), $"timing_pool_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ContractReadLimitsHeight = Gate - 1_000;
            Globals.ContractRunLimitsHeight = Gate - 1_000;
            Globals.ContractBlockReadBudgetHeight = Gate - 1_000;
            Globals.StoredBodyReadCountHeight = Gate - 1_000;
            Globals.StoredReadBudgetHeight = Gate - 1_000;
            Globals.LastBlock = new Block { Height = Gate - 1, Timestamp = TimeUtil.GetTime() };
        }

        public void Dispose()
        {
            Globals.ContractReadLimitsHeight = _priorHeights[0];
            Globals.ContractRunLimitsHeight = _priorHeights[1];
            Globals.ContractBlockReadBudgetHeight = _priorHeights[2];
            Globals.StoredBodyReadCountHeight = _priorHeights[3];
            Globals.StoredReadBudgetHeight = _priorHeights[4];
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private sealed record Sender(PrivateKey Key, string Pub, string Address);

        private static Sender NewSender()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Sender(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();

        private static string Letters(int i) { var s = ""; do { s = (char)('a' + i % 26) + s; i /= 26; } while (i > 0); return s; }

        /// <summary>
        /// A plain NFT whose GetNFTId() (run by every read) first adds up <paramref name="calls"/> calls of Leaf(), a function of
        /// 1,000 additions, with 60 functions never called that each assign a chain of <paramref name="chain"/> assignments.
        /// </summary>
        private static string Body(string uid, string minter, int calls, int chain)
        {
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, minter, null, name: "Plain")).Replace("\r\n", "\n");
            Assert.Contains("   return SmartContractUID\n", source);
            var leaf = "function Leaf() : int {\n var a = 0\n" + string.Concat(Enumerable.Repeat(" a = a + 1\n", 1_000)) + " return a\n}\n";
            var heavy = "function Heavy() : int { return " + string.Join(" + ", Enumerable.Repeat("Leaf()", calls)) + " }\n";
            var chains = chain == 0 ? "" : string.Concat(Enumerable.Range(0, 60).Select(f =>
                "function Chain" + Letters(f) + "() : int {\n var q = 0\n q = " + string.Concat(Enumerable.Repeat("q = ", chain)) + "1\n return q\n}\n"));
            return NEW29_ContractCodeTests.Body(source.Replace("   return SmartContractUID\n", "   var heavy = Heavy()\n   return SmartContractUID\n", StringComparison.Ordinal)
                + "\n" + leaf + heavy + chains);
        }

        private static Transaction Mint(Sender by, string uid, string body)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = by.Address, ToAddress = by.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.NFT_MINT,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        /// <summary>Admission's verdict, and the carried-body read units it counted.</summary>
        private static async Task<(bool Ok, string Why, long Units)> Admit(Transaction tx)
        {
            using var work = VerifiedXCore.Trillium.ContractReadWork.Begin();
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            return (ok, why, work.Units);
        }

        /// <summary>The largest value in [<paramref name="low"/>, <paramref name="high"/>] admission takes; <paramref name="low"/> must pass.</summary>
        private static async Task<int> Largest(int low, int high, Func<int, Task<bool>> passes)
        {
            Assert.True(await passes(low), "the lightest body is refused");
            while (low < high)
            {
                var mid = low + (high - low + 1) / 2;
                if (await passes(mid)) low = mid; else high = mid - 1;
            }
            return low;
        }

        /// <param name="withinProducerAllowance">
        /// False: the heaviest body admission takes (its units can lie between the producer's allowance, nine tenths of the
        /// cap, and the cap). True: the heaviest whose units are within the producer's allowance, so a block can hold one.
        /// </param>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheProducersPoolPass_OverSixHundredOfTheHeaviestAdmittedMints_AgainstTheBlocksReadCap(bool withinProducerAllowance)
        {
            if (Environment.GetEnvironmentVariable("VFX_TIMING") != "1")
                return; // a measurement, run on request
            var count = int.TryParse(Environment.GetEnvironmentVariable("VFX_TIMING_MINTS"), out var asked) && asked > 0 ? asked : 600;
            var probe = NewSender();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = probe.Address, Balance = 1_000M, Nonce = 0 });
            var probeUid = NewUid();
            var allowance = Globals.MaxBlockContractReadWork / 10 * 9;
            async Task<bool> Passes(int leafCalls, int chainLength)
            {
                var verdict = await Admit(Mint(probe, probeUid, Body(probeUid, probe.Address, leafCalls, chainLength)));
                return verdict.Ok && (!withinProducerAllowance || verdict.Units <= allowance);
            }

            // ── The heaviest body of the kind admission takes ──────────────────────────────────────────────────
            var search = Stopwatch.StartNew();
            var calls = await Largest(1, 1_000, n => Passes(n, 0));
            var chain = await Largest(0, 5_000, c => Passes(calls, c));
            search.Stop();
            var sample = Mint(probe, probeUid, Body(probeUid, probe.Address, calls, chain));
            var admitClock = Stopwatch.StartNew();
            var admitted = await Admit(sample);
            admitClock.Stop();
            Assert.True(admitted.Ok, admitted.Why);
            var blockClock = Stopwatch.StartNew();
            var (inBlock, inBlockWhy) = await TransactionValidatorService.VerifyTX(sample, blockVerify: true, blockHeight: Gate, blockTimestamp: TimeUtil.GetTime());
            blockClock.Stop();
            Assert.True(inBlock, inBlockWhy);
            var heavier = await Admit(Mint(probe, probeUid, Body(probeUid, probe.Address, calls, chain + 1)));
            Assert.True(chain == 5_000 || !heavier.Ok || withinProducerAllowance && heavier.Units > allowance, "the search stopped below the heaviest");
            _out.WriteLine($"{(withinProducerAllowance ? "heaviest body within the producer's allowance" : "heaviest admitted body")} ({search.Elapsed.TotalSeconds:N0} s of search): {calls:N0} calls of a 1,000-addition function, 60 uncalled chains of {chain:N0}; "
                + $"{sample.Data.Length:N0} bytes of transaction data, fee {sample.Fee} VFX, {admitted.Units:N0} read units "
                + $"(admission's cap {Globals.MaxBlockContractReadWork:N0}, the producer's allowance {allowance:N0})");
            _out.WriteLine($"one more assignment in each chain: {(heavier.Ok ? $"admitted, {heavier.Units:N0} units" : heavier.Why)}");
            _out.WriteLine($"one admission: {admitClock.Elapsed.TotalMilliseconds:N0} ms; one block-path check: {blockClock.Elapsed.TotalMilliseconds:N0} ms");

            // ── The pool: one such mint from each of {count} senders ─────────────────────────────────────────────
            var pool = new List<Transaction>();
            for (var i = 0; i < count; i++)
            {
                var sender = NewSender();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 10M, Nonce = 0 });
                var uid = NewUid();
                pool.Add(Mint(sender, uid, Body(uid, sender.Address, calls, chain)));
            }
            foreach (var tx in pool)
                Assert.True(await TransactionData.AddToPool(tx), "the pool refused a mint"); // as the node puts an admitted one in its pool (rated there)
            var sized = MempoolSizeUtility.SizeMempoolDown(pool).Count;
            _out.WriteLine($"pool: {count:N0} mints, {pool.Sum(t => JsonConvert.SerializeObject(t).Length) / 1024.0:N0} KB as JSON; {sized:N0} within the pool's size cut");

            // ── The producer's pass, then the block's read cap ─────────────────────────────────────────────────
            var pass = Stopwatch.StartNew();
            var approved = await TransactionData.ProcessTxPool();
            pass.Stop();
            var cap = Stopwatch.StartNew();
            var kept = LedgerIntegrityRules.WithinContractReadBudget(approved, Gate, TimeUtil.GetTime());
            cap.Stop();
            _out.WriteLine($"producer's pool pass (ProcessTxPool): {pass.Elapsed.TotalSeconds:N1} s for {approved.Count:N0} mints approved "
                + $"({pass.Elapsed.TotalMilliseconds / Math.Max(1, sized):N0} ms a mint)");
            _out.WriteLine($"the block's read cap (WithinContractReadBudget): {cap.Elapsed.TotalSeconds:N1} s, keeps {kept.Count:N0} of {approved.Count:N0}; "
                + $"{DbContext.DB_Mempool.GetCollection<Transaction>(DbContext.RSRV_TRANSACTION_POOL).Count():N0} left in the pool for the next block");
            _out.WriteLine($"machine: {Environment.ProcessorCount} cores, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, temp {Path.GetTempPath()}");
            Assert.Equal(sized, approved.Count);
            // The cap takes the mints in order while their units stay within the producer's allowance: none of a body above
            // it, and as many as fit of one within it.
            var fit = admitted.Units > allowance ? 0 : (int)Math.Min(approved.Count, allowance / admitted.Units);
            Assert.Equal(fit, kept.Count);
        }
    }
}
