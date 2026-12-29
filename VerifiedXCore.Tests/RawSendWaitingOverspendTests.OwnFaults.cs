using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What this node keeps of a waiting transaction for as long as it waits is what its Data says: nothing read while the node was out of
    /// memory, and nothing read by other rules than those it is kept under.
    /// </summary>
    public partial class RawSendWaitingOverspendTests
    {
        /// <summary>Runs with every read that <paramref name="reader"/> makes failing for lack of memory, or only its <paramref name="only"/>th; how many did.</summary>
        internal static async Task<int> OutOfMemoryIn(string reader, Func<Task> run, int only = 0)
        {
            var (prior, reads, failed) = (JsonConvert.DefaultSettings, 0, 0);
            JsonConvert.DefaultSettings = () => !new StackTrace().ToString().Contains("." + reader + "(") || (++reads != only && only > 0) ? prior?.Invoke() ?? new JsonSerializerSettings()
                : throw new OutOfMemoryException($"this node's own {++failed}");
            try { await run(); }
            finally { JsonConvert.DefaultSettings = prior; }
            return failed;
        }

        [Fact]
        public async Task AWaitingPurchase_ReadWhileThisNodeWasOutOfMemory_StillCountsInTheBlocksThatFollow()
        {
            List(_sender.Address);
            Assert.True(await ArrivesFromAPeer(Purchase(0)));       // takes 80 of the sender's 120
            NextBlock();

            var taken = true;
            var failed = await OutOfMemoryIn("SalePaidTransactions", async () => taken = await ArrivesFromAPeer(Pay(60M, 1)));
            Assert.True(failed > 0);
            Assert.False(taken);
            for (var block = 0; block < 3; block++)
            {
                Assert.False(await APeerTakes(Pay(60M, 10 + block)));
                Assert.True(await APeerTakes(Pay(30M, 20 + block)));
                NextBlock();
            }
        }

        private static Transaction Bare(Transaction t) => new()
        {
            Hash = t.Hash, FromAddress = t.FromAddress, ToAddress = t.ToAddress, Amount = t.Amount, Fee = t.Fee, Nonce = t.Nonce, TransactionType = t.TransactionType, Signature = t.Signature,
        };

        /// <summary>
        /// Every reader of what a waiting transaction takes: a call by the reader before and from the strict one, a private transaction's payload,
        /// a vault transfer and a withdrawal request, and what a reserve calls.
        /// </summary>
        [Theory]
        [InlineData("ReadDebits", false)]
        [InlineData("DispatchedCall", false)]
        [InlineData("CallOf", true)]
        [InlineData("TryDecode", false)]
        [InlineData("ReadVbtcV2TransferOutflows", false)]
        [InlineData("ReadVbtcV2TransferOutflows", true)]
        [InlineData("GetVbtcV2WithdrawalOutflows", false)]
        [InlineData("ReadReserveFunction", false)]
        public Task WhatWaits_IsNotKeptAsReadWithoutMemory(string reader, bool strict) => WithRequests(1, async () =>
        {
            const string reserve = "xRBXreserveThatRegistersTwice0000000";
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 10M, Nonce = 0 });
            var prior = (Globals.StrictDataReaderHeight, Globals.PathAuditRulesHeight);
            (Globals.StrictDataReaderHeight, Globals.PathAuditRulesHeight) = (strict ? 1 : long.MaxValue, 0);
            try
            {
                Transaction Sent(decimal amount, long nonce) => reader switch     // of 1.2 vBTC, and of 100 tokens
                {
                    "TryDecode" => Signed(TransactionType.VBTC_V2_SHIELD, 0M, nonce, PrivateTxPayloadCodec.SerializeToJson(new PrivateTxPayload { Asset = "VBTC:" + Vault, VbtcContractUid = Vault, VbtcTransparentAmount = amount })),
                    "ReadVbtcV2TransferOutflows" => SendVbtc(amount, nonce),
                    "GetVbtcV2WithdrawalOutflows" => Request(amount, (int)nonce),
                    "ReadReserveFunction" => new Transaction    // a reserve registers once
                    {
                        Hash = Guid.NewGuid().ToString("N"), FromAddress = reserve, ToAddress = "Reserve_Base", Fee = 0.00001M, Nonce = nonce, TransactionType = TransactionType.RESERVE, Timestamp = TimeUtil.GetTime(), Signature = "s",
                        Data = JsonConvert.SerializeObject(new { Function = "Register()", RecoveryAddress = _other.Address }),
                    },
                    _ => Signed(TransactionType.FTKN_TX, 0M, nonce, new { Function = "TokenTransfer()", ContractUID = Token, FromAddress = _sender.Address, ToAddress = _other.Address, Amount = amount * 100 }),
                };
                var (waiting, next) = (Sent(0.7M, 0), Sent(0.6M, 1));
                bool Fits() => SameBlockDebitGuard.CheckAgainstPending(next, new[] { Bare(waiting) }, _ => waiting).Ok;

                // Only the waiting one is read without memory: the other is judged first.
                var failed = await OutOfMemoryIn(reader, () =>
                {
                    var of = typeof(SameBlockDebitGuard).GetMethod("FactsOf", BindingFlags.NonPublic | BindingFlags.Static)!;
                    var thrown = Assert.Throws<TargetInvocationException>(() => of.Invoke(null, new object[] { Bare(waiting), SameBlockDebitGuard.State.ForPolicy(), (Func<Transaction, Transaction?>)(_ => waiting) }));
                    Assert.True(StateData.IsNodeLocalFault(thrown.InnerException), thrown.InnerException!.ToString());
                    return Task.CompletedTask;
                });
                Assert.True(failed > 0);
                for (var block = 0; block < 2; block++)
                {
                    Assert.False(Fits());
                    NextBlock();
                }
            }
            finally { (Globals.StrictDataReaderHeight, Globals.PathAuditRulesHeight) = prior; }
        });

        /// <summary>
        /// Nor what the block producer keeps of each waiting transaction: one this node cannot read just now waits for the next block, and the
        /// others go on.
        /// </summary>
        [Theory]
        [InlineData("ReadDebits")]
        [InlineData("ReadVbtcV2TransferOutflows")]
        public async Task WhatAProducerKeeps_IsNotReadWithoutMemory(string reader)
        {
            var prior = Globals.StrictDataReaderHeight;
            Globals.StrictDataReaderHeight = long.MaxValue;
            CandidateFacts.ForgetAllForTests();
            try
            {
                var tx = reader == "ReadDebits"
                    ? Signed(TransactionType.FTKN_TX, 0M, 0, new { Function = "TokenTransfer()", ContractUID = Token, FromAddress = _sender.Address, ToAddress = _other.Address, Amount = 70M })
                    : SendVbtc(0.7M, 0);
                var (other, unread) = (Pay(1M, 1), new HashSet<string>());
                HashSet<string> Read() => CandidateFacts.ReadMissing(new[] { tx, other }, 60_000, () => 0);

                Assert.True(await OutOfMemoryIn(reader, () => { unread = Read(); return Task.CompletedTask; }) > 0);
                Assert.Equal(new[] { tx.Hash }, unread);
                Assert.True(CandidateFacts.Holds(other.Hash));

                Assert.Empty(Read());
                Assert.Contains(CandidateFacts.Of(tx).Debits, d => d.Amount is 70M or 0.7M);
            }
            finally
            {
                Globals.StrictDataReaderHeight = prior;
                CandidateFacts.ForgetAllForTests();
            }
        }

        /// <summary>
        /// As above for what a contract call names and for a stalled Bitcoin report: the producer kept "names no contract" and "no report" for as
        /// long as the transaction waited, and never proposed it. The reader of a payment's call answers for whatever fails and only notes it.
        /// </summary>
        [Theory]
        [InlineData(nameof(TransactionUtility.GetSCTXFunctionAndUID))]
        [InlineData(nameof(SmartContractDeployBinding.ReadPayload))]
        [InlineData("TryParse")]
        public async Task WhatAContractCallOrAReportSays_IsNotReadWithoutMemory(string reader)
        {
            CandidateFacts.ForgetAllForTests();
            try
            {
                var tx = reader == "TryParse"
                    ? Signed(TransactionType.VBTC_V2_BTC_STALLED_REPORT, 0M, 0, new { Scope = "main" })
                    : reader == nameof(SmartContractDeployBinding.ReadPayload) ? Signed(TransactionType.TX, 1M, 0, new { Function = "Transfer()", ContractUID = Nft })
                    : Signed(TransactionType.NFT_TX, 0M, 0, new[] { new { Function = "Transfer()", ContractUID = Nft, ToAddress = _other.Address } });
                var unread = new HashSet<string>();
                HashSet<string> Read() => CandidateFacts.ReadMissing(new[] { tx }, 60_000, () => 0);

                Assert.True(await OutOfMemoryIn(reader, () => { unread = Read(); return Task.CompletedTask; }) > 0);
                Assert.Equal(new[] { tx.Hash }, unread);

                Assert.Empty(Read());
                if (reader == nameof(SmartContractDeployBinding.ReadPayload)) Assert.Equal(("Transfer()", Nft), CandidateFacts.Of(tx).PaymentCall);
                else if (reader != "TryParse") Assert.Equal((null, "Transfer()"), (CandidateFacts.Of(tx).FormRefusal, CandidateFacts.Of(tx).ScFunction));
            }
            finally { CandidateFacts.ForgetAllForTests(); }
        }

        /// <summary>
        /// The rule that keeps a vault's move apart from a change of its owner, and one request from its booking, does not take such a failure for
        /// "changes nothing": a block is not judged by it, and a producer leaves only that transaction for a later block.
        /// </summary>
        [Theory]
        [InlineData("GetVbtcV2WithdrawalOutflows", false)]
        [InlineData("DispatchedCall", false)]
        [InlineData("CallOf", true)]
        public async Task WhatABlockHoldsOnce_IsNotReadWithoutMemory(string reader, bool strict)
        {
            var prior = (Globals.StrictDataReaderHeight, Globals.S3CVaultMoveHeight);
            (Globals.StrictDataReaderHeight, Globals.S3CVaultMoveHeight) = (strict ? 1 : long.MaxValue, 1);
            try
            {
                var transfer = new { Function = "Transfer()", ContractUID = Nft, ToAddress = _other.Address };
                var tx = reader == "GetVbtcV2WithdrawalOutflows" ? Request(0.7M, 0) : Signed(TransactionType.NFT_TX, 0M, 0, strict ? transfer : new[] { transfer });
                var others = new Transaction { Hash = "others", FromAddress = _other.Address, ToAddress = _sender.Address, Amount = 1M, TransactionType = TransactionType.TX };
                List<string> Kept() => BtcAttestBlockRules.KeepOnePerBlock(new List<Transaction> { tx, others }).Select(t => t.Hash).ToList();

                var failed = await OutOfMemoryIn(reader, () =>
                {
                    Assert.True(StateData.IsNodeLocalFault(Record.Exception(() => BtcAttestBlockRules.TryRegister(tx, new BtcAttestBlockRules.State()))));
                    Assert.Equal(new[] { others.Hash }, Kept());
                    return Task.CompletedTask;
                });
                Assert.True(failed > 0);
                Assert.Equal(new[] { tx.Hash, others.Hash }, Kept());
            }
            finally { (Globals.StrictDataReaderHeight, Globals.S3CVaultMoveHeight) = prior; }
        }

        [Fact]
        public Task ABlockTakenBackWhileAWaitingRequestIsRead_LeavesNothingKeptUnderTheRulesBeforeIt() => WithRequests(Globals.LastBlock.Height + 1, () =>
        {
            var (waiting, next, tip) = (Request(0.7M, 0), Request(0.6M, 1), Globals.LastBlock.Height);     // from the next block on they take their vBTC, of 1.2
            void TipIs(long height) => Globals.LastBlock = new Block { Height = height, Timestamp = TimeUtil.GetTime() };
            SameBlockDebitGuard.CheckAgainstPending(next, new[] { Bare(waiting) }, _ => { TipIs(tip - 1); return waiting; });
            for (var h = tip; h < tip + 3; h++)
            {
                TipIs(h);
                Assert.False(SameBlockDebitGuard.CheckAgainstPending(next, new[] { Bare(waiting) }, _ => waiting).Ok, $"at {h}");
            }
            return Task.CompletedTask;
        });

        /// <summary>Data of every shape these readers tell apart.</summary>
        private static IEnumerable<string> Shapes(string holder)
        {
            const string date = "2024-01-02T03:04:05+05:00";
            foreach (var plain in new[] { "hello", "{}", "[]", "{\"Function\":\"TransferVBTCV2()\",\"Contra", "/*c*/{\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"" + Vault + "\",\"Amount\":0.5}",
                "{\"Function\":\"x\",\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"" + Vault + "\",\"Amount\":0.5}", "{'Function':'TransferVBTCV2()','ContractUID':'" + Vault + "','Amount':0.5}" })
                yield return plain;
            foreach (var amount in new[] { "0.1000000000000000000000000000001", "\"0.5\"", "\"x\"", "1e40", "0.5,\"N\":\"0000-01-02T03:04:05+05:00\"" })
                yield return "{\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"" + Vault + "\",\"Amount\":" + amount + "}";
            foreach (var function in new[] { "TransferVBTCV2()", "TransferCoin()", "TokenTransfer()", "TokenBurn()", "VBTCWithdrawalRequest()", "VBTCBridgeLock()", "Transfer()", "Mint()" })
                foreach (var uid in new[] { Vault, date })
                {
                    var call = "{\"Function\":\"" + function + "\",\"ContractUID\":\"" + uid + "\",\"FromAddress\":\"" + holder + "\",\"Amount\":0.5}";
                    yield return call;
                    yield return "[" + call + "]";
                }
            foreach (var function in new[] { "TransferCoinMulti()", VerifiedXCore.Bitcoin.Services.VBTCService.MultiTransferFunction, VerifiedXCore.Bitcoin.Services.VBTCService.MultiWithdrawalFunction })
                yield return "{\"Function\":\"" + function + "\",\"Inputs\":[{\"SCUID\":\"" + Vault + "\",\"FromAddress\":\"" + holder + "\",\"Amount\":0.5},{\"scuid\":\"" + date + "\",\"FromAddress\":\"y\",\"Amount\":0.25}]}";
            foreach (var function in new[] { "Sale_Complete()", "M_Sale_Complete()", "Sale_Start()" })
                foreach (var royalty in new[] { "true", "false" })
                    yield return "{\"Function\":\"" + function + "\",\"ContractUID\":\"" + Nft + "\",\"Royalty\":" + royalty + ",\"Transactions\":[{\"Amount\":1.5,\"Fee\":0.1,\"Data\":\"" + date
                        + " 1/2\"},{\"Amount\":2.5,\"Fee\":0.1,\"Data\":\"" + date + "\"},{\"Amount\":3,\"Fee\":0,\"Data\":\"x 2/2\"}]}";
            yield return PrivateTxPayloadCodec.SerializeToJson(new PrivateTxPayload { Asset = "VFX", Fee = 0.1M, VbtcTransparentAmount = 0.1M, VbtcContractUid = Vault });
        }

        private static readonly string[] NamedRules = { "WithdrawalEscrowHeight", "PrivateTxSupplyRulesHeight", "StrictDataReaderHeight", "DataDatesAsTextHeight", "SalePaymentsReadAsAppliedHeight" };

        /// <summary>
        /// What is kept of a waiting transaction is kept by the rules named in SameBlockDebitGuard.ReadingRules. A height by which its Data is read
        /// otherwise and that is not named there keeps an answer past it: with all other heights of the node on, or off, every kind reads the same.
        /// </summary>
        [Fact]
        public void NoHeightThatIsNotNamed_ChangesWhatIsKeptOfAWaitingTransaction()
        {
            var keeps = typeof(SameBlockDebitGuard).GetMethod("RestsOnItsDataAlone", BindingFlags.NonPublic | BindingFlags.Static)!;
            var types = Enum.GetValues<TransactionType>().Where(t => (bool)keeps.Invoke(null, new object[] { t })!).ToList();
            var txs = types.SelectMany(type => Shapes(_sender.Address).Select(data => new Transaction
            {
                Hash = "h", FromAddress = _sender.Address, ToAddress = _other.Address, Amount = 1M, Fee = 0.1M, TransactionType = type, Data = data,
            })).ToList();
            Assert.InRange(types.Count, 20, 40);
            var heights = typeof(Globals).GetFields(BindingFlags.Static | BindingFlags.Public).Where(f => f.FieldType == typeof(long) && !f.IsLiteral && !f.IsInitOnly && f.Name.EndsWith("Height", StringComparison.Ordinal)).ToList();
            var (named, others) = (heights.Where(f => NamedRules.Contains(f.Name)).ToList(), heights.Where(f => !NamedRules.Contains(f.Name)).ToList());
            Assert.Equal(NamedRules.Length, named.Count);
            Assert.True(others.Count > 100, $"{others.Count} heights");

            static string Read(Transaction tx)
            {
                try
                {
                    var facts = SameBlockDebitGuard.DataFacts.Of(tx, null);
                    return JsonConvert.SerializeObject(new { facts.Reads, Debits = facts.Debits.Select(d => $"{d.Key} {d.Amount}"), facts.IsSweep, facts.IsReserveRegister, facts.PoolUnlockShares, facts.IsVbtcTransfer, facts.Leaving });
                }
                catch (Exception ex) { return ex.GetType().Name; }
            }
            List<string> ReadAll() => txs.Select(Read).ToList();
            static void Set(IEnumerable<FieldInfo> fields, bool on) { foreach (var f in fields) f.SetValue(null, on ? 1L : long.MaxValue); }

            var prior = heights.Select(f => f.GetValue(null)).ToList();
            try
            {
                var answers = new List<List<string>>();
                foreach (var rules in new[] { false, true })
                {
                    Set(named, rules);
                    Set(others, false);
                    var before = ReadAll();
                    answers.Add(before);
                    Set(others, true);
                    var differ = ReadAll().Select((now, i) => (now, i)).Where(x => x.now != before[x.i]).Select(x => x.i).ToList();
                    if (differ.Count == 0) continue;
                    // Which of them it is.
                    var by = others.Where(f => { Set(others, false); Set(new[] { f }, true); return differ.Any(i => Read(txs[i]) != before[i]); }).Select(f => f.Name).ToList();
                    Assert.True(false, $"Name {string.Join(", ", by)} in SameBlockDebitGuard.ReadingRules: {txs[differ[0]].TransactionType} {txs[differ[0]].Data} is read otherwise by it.");
                }
                Assert.True(answers[0].Zip(answers[1]).Count(x => x.First != x.Second) > 50);       // the named ones do change what is read
            }
            finally { foreach (var (f, was) in heights.Zip(prior)) f.SetValue(null, was); }
        }
    }
}
