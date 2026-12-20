using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A wallet sent an NFT it does not hold reads the contract's body from the transaction and saves it. The body is
    /// unpacked and read within the size and nesting limits of a new body before anything runs it, at every height: one
    /// nested too deeply for the runner's stack, or one that unpacks to more text than a body may hold, is refused and the
    /// node runs on; an ordinary body is still saved.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ContractSaveReadLimitsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly int _priorTimeout = Globals.NFTTimeout;
        private readonly bool _priorIgnoreNfts = Globals.IgnoreIncomingNFTs;
        private readonly List<string> _ran = new();
        private const string Minter = "xFixtureMinter";

        public ContractSaveReadLimitsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"scsave_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.NFTTimeout = 15; // the config default
            Globals.IgnoreIncomingNFTs = false; // the config default
            DbContext.Initialize();
            SmartContractMain.SmartContractData.CreateForTests = text => { lock (_ran) _ran.Add(text); };
        }

        public void Dispose()
        {
            SmartContractMain.SmartContractData.CreateForTests = null;
            try { DbContext.CloseDB(); } catch { }
            Globals.NFTTimeout = _priorTimeout;
            Globals.IgnoreIncomingNFTs = _priorIgnoreNfts;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
        private static string Plain(string uid) => VbtcTestContracts.BuildContractData(uid, Minter, null, name: "Plain");
        private static string Source(string body) => NEW29_ContractCodeTests.Source(body).Replace("\r\n", "\n");
        private static string Pack(string source) => NEW29_ContractCodeTests.Body(source);

        /// <summary>A body whose syntax tree is deeper than a contract's compile limit.</summary>
        private static string DeepInParentheses(string uid)
        {
            const int Levels = 80;
            var expression = "1";
            for (var level = 0; level < Levels; level++)
                expression = "(" + expression + string.Concat(Enumerable.Repeat(" + 1", 245 - 3 * (Levels - level))) + ")";
            return Pack(Source(Plain(uid)) + "\nvar deep = " + expression + "\n)\n");
        }

        /// <summary>Parentheses nested past the parser's own limit.</summary>
        private static string NestedPastTheParser(string uid) =>
            Pack(Source(Plain(uid)) + "\nvar deep = " + new string('(', 2_000) + "1" + new string(')', 2_000) + "\n");

        /// <summary>A body that unpacks to more characters than a body may hold, from a few kilobytes.</summary>
        private static string Bomb(string uid) =>
            Pack(Source(Plain(uid)) + "\nvar pad = \"" + new string(' ', LedgerIntegrityRules.MaxContractBodyChars + 1) + "\"\n");

        private static Transaction Transfer(string to, string uid, string body) => new Transaction
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = "xSender", ToAddress = to, Amount = 0, Fee = 0, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, Locators = "NA", MD5List = "", Data = body } }),
        };

        /// <summary>The transfer as the receiving wallet takes it from a block (it reads the body on a pool thread).</summary>
        private static Task Receive(Transaction tx) =>
            BlockTransactionValidatorService.ProcessIncomingTransactions(tx, new Account { Address = tx.ToAddress }, 500);

        private static async Task<SmartContractMain?> SavedWithin(string uid, TimeSpan wait)
        {
            var until = DateTime.UtcNow + wait;
            while (DateTime.UtcNow < until)
            {
                if (SmartContractMain.SmartContractData.GetSmartContract(uid) is { } saved) return saved;
                await Task.Delay(100);
            }
            return SmartContractMain.SmartContractData.GetSmartContract(uid);
        }

        /// <summary>
        /// The receive waits for the body's save only so long, and the save runs on: closing the stores waits for it (a store
        /// disposed under a running read leaves that read's transaction open, whose finalizer ends the process).
        /// </summary>
        [Fact]
        public async Task ClosingTheStores_WaitsForABodyStillBeingSaved_AfterTheReceiveStoppedWaiting()
        {
            using var hold = new System.Threading.ManualResetEventSlim(false);
            using var running = new System.Threading.ManualResetEventSlim(false);
            Globals.NFTTimeout = 1;
            SmartContractMain.SmartContractData.CreateForTests = _ => { running.Set(); hold.Wait(TimeSpan.FromSeconds(30)); };
            var uid = NewUid();
            try
            {
                await Receive(Transfer("xReceiver" + Guid.NewGuid().ToString("N")[..8], uid, Plain(uid)));   // stopped waiting
                Assert.True(running.Wait(TimeSpan.FromSeconds(30)));

                var close = Task.Run(DbContext.CloseDB);
                await Task.WhenAny(close, Task.Delay(500));
                Assert.False(close.IsCompleted);                                     // the close waits for the save
                hold.Set();
                Assert.Same(close, await Task.WhenAny(close, Task.Delay(30_000)));
                await close;
                Assert.Equal(0, DbBackgroundWork.InsideForTests);
            }
            finally
            {
                hold.Set();
                DbContext.Initialize();                                              // open again for Dispose
            }
        }

        [Fact]
        public async Task AnOrdinaryTransferredBody_IsStillReadAndSaved()
        {
            var uid = NewUid();
            var body = Plain(uid);
            Assert.Null(LedgerIntegrityRules.ContractBodyReadRefusal(body, false, out var text));
            Assert.Equal(Source(body), text!.Replace("\r\n", "\n"));

            await Receive(Transfer("xReceiver" + Guid.NewGuid().ToString("N")[..8], uid, body));

            var saved = await SavedWithin(uid, TimeSpan.FromSeconds(20));
            Assert.NotNull(saved);
            Assert.Equal(Minter, saved!.MinterAddress);
            Assert.Single(_ran);
        }

        [Fact]
        public async Task ABodyNestedTooDeeplyForTheRunner_IsRefusedBeforeItRuns_AndTheNodeRunsOn()
        {
            var uid = NewUid();
            var body = DeepInParentheses(uid);
            Assert.True(LedgerIntegrityRules.ContractCompileCost(LedgerIntegrityRules.ParseContractBody(Source(body)).Root).Depth > 5_000);
            Assert.Equal("Contract code is nested too deeply.", LedgerIntegrityRules.ContractBodyReadRefusal(body, false, out var text));
            Assert.Null(text);

            await Receive(Transfer("xReceiver" + Guid.NewGuid().ToString("N")[..8], uid, body));
            await Task.Delay(500); // a fault on a pool thread would end the process here

            Assert.Empty(_ran);
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(uid));
        }

        [Fact]
        public async Task ABodyNestedPastTheParsersLimit_IsRefusedBeforeItRuns()
        {
            var uid = NewUid();
            var body = NestedPastTheParser(uid);
            Assert.Equal("Contract code is nested too deeply.", LedgerIntegrityRules.ContractBodyReadRefusal(body, false, out _));

            SmartContractMain.SmartContractData.CreateSmartContract(body);
            await Task.Delay(500);

            Assert.Empty(_ran);
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(uid));
        }

        [Fact]
        public async Task ABodyThatUnpacksPastTheLargestBody_IsRefusedWithoutUnpackingIt()
        {
            var uid = NewUid();
            var body = Bomb(uid);
            Assert.True(body.Length < 64 * 1024); // a small transaction ...
            Assert.Equal($"Contract code is too large: more than {LedgerIntegrityRules.MaxContractBodyChars} characters.",
                LedgerIntegrityRules.ContractBodyReadRefusal(body, false, out _)); // ... that would unpack to megabytes

            await Receive(Transfer("xReceiver" + Guid.NewGuid().ToString("N")[..8], uid, body));
            await Task.Delay(500);

            Assert.Empty(_ran);
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(uid));
        }

        [Fact]
        public void TextGivenAlreadyDecoded_IsHeldToTheSameLimits()
        {
            var uid = NewUid();
            Assert.Null(LedgerIntegrityRules.ContractBodyReadRefusal(Source(Plain(uid)), true, out _));
            Assert.Equal("Contract code is nested too deeply.", LedgerIntegrityRules.ContractBodyReadRefusal(Source(DeepInParentheses(uid)), true, out _));
            Assert.StartsWith("Contract code is too large:", LedgerIntegrityRules.ContractBodyReadRefusal(new string(' ', LedgerIntegrityRules.MaxContractBodyChars + 1), true, out _));
            Assert.Equal("Contract code cannot be read.", LedgerIntegrityRules.ContractBodyReadRefusal("not base64 at all", false, out _));
        }
    }
}
