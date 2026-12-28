using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vBTC transfer is checked against its sender's transfers waiting in the mempool. Each waiting transfer is read
    /// once for the check, however many vaults the checked one draws on, and a transfer whose Data is longer than any
    /// transfer needs does not wait in the pool, so what waits is read from what is remembered.
    /// </summary>
    [Collection("DbContextSequential")]
    public class PendingVbtcTransferReadsTests : IDisposable
    {
        private static readonly EllipticCurve.PrivateKey SenderKey = new EllipticCurve.PrivateKey("secp256k1");
        private static readonly string SenderPub = "04" + Convert.ToHexString(SenderKey.publicKey().toString()).ToLowerInvariant();
        private static readonly string Sender = AccountData.GetHumanAddress(SenderPub);
        private const string Recipient = "RAjtW2uDSEDW9mPVkKp2K2AAu4uJD9Zrn7";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;

        public PendingVbtcTransferReadsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"pendingvbtc_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            _priorLastBlock = Globals.LastBlock;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.LastBlock = new Block { Height = 100 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Sender, Balance = 1000M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Vault(int n) => $"{n:x32}:{1_700_000_000 + n}";

        private static void SeedVault(string scUid, decimal held) =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = scUid,
                OwnerAddress = "xSomeOwner",
                ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = Sender, Amount = held } },
            });

        private static string MultiData(IEnumerable<(string ScUid, decimal Amount)> inputs, Formatting formatting = Formatting.None, string? pad = null)
        {
            var list = inputs.ToList();
            var data = JsonConvert.SerializeObject(new
            {
                Function = VBTCService.MultiTransferFunction,
                FromAddress = Sender,
                ToAddress = Recipient,
                TotalAmount = list.Sum(i => i.Amount),
                Inputs = list.Select(i => new { SCUID = i.ScUid, i.Amount }).ToArray(),
            }, formatting);
            // Spacing between the tokens of the Data: it reads the same.
            return pad == null ? data : data.Insert(1, pad);
        }

        private static Transaction Transfer(string data, long nonce = 0)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = Sender,
                ToAddress = Recipient,
                Amount = 0.0M,
                Fee = 0,
                Nonce = nonce,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = data,
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, SenderKey, SenderPub);
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        [Fact]
        public async Task ATransferDrawingOnManyVaults_ReadsEachWaitingTransferOnce()
        {
            var vaults = Enumerable.Range(1, 25).Select(Vault).ToArray();
            // Twelve transfers of the sender wait, each with Data too long to be remembered (put there directly).
            var pad = new string(' ', VBTCService.MaxRememberedOutflowData);
            for (var i = 0; i < 12; i++)
                TransactionData.GetPool().InsertSafe(Transfer(MultiData(vaults.Select(v => (v, 0.00000001M * (i + 1))), pad: pad), nonce: i + 1));

            var incoming = Transfer(MultiData(vaults.Select(v => (v, 0.001M))));
            var before = VBTCService.OutflowReads;
            Assert.False(await TransactionData.DoubleSpendReplayCheck(incoming, skipDebitGuard: true));

            // The twelve, and the checked transfer itself where it was not remembered yet: not twelve for each of its 25 vaults.
            Assert.InRange(VBTCService.OutflowReads - before, 12, 13);
        }

        [Fact]
        public async Task WaitingTransfersOnOneVault_StillAddUpAgainstTheBalance()
        {
            var vaults = Enumerable.Range(1, 25).Select(Vault).ToArray();
            foreach (var vault in vaults)
                SeedVault(vault, 1.0M);
            // 0.4 and 0.3 already wait on the last vault (one in a transfer that names it twice), 0.1 on each other vault.
            TransactionData.GetPool().InsertSafe(Transfer(MultiData(vaults.Select(v => (v, v == vaults[24] ? 0.4M : 0.1M))), nonce: 1));
            TransactionData.GetPool().InsertSafe(Transfer(MultiData(new[] { (vaults[24], 0.1M), (vaults[24], 0.2M) }), nonce: 2));

            // 0.3 more fits every vault exactly (1.0 held on the last); 0.30000001 on the last does not.
            Assert.False(await TransactionData.DoubleSpendReplayCheck(Transfer(MultiData(vaults.Select(v => (v, 0.3M)))), skipDebitGuard: true));
            Assert.True(await TransactionData.DoubleSpendReplayCheck(Transfer(MultiData(vaults.Select(v => (v, v == vaults[24] ? 0.30000001M : 0.3M)))), skipDebitGuard: true));
        }

        [Fact]
        public async Task TheBlockBuilder_ReadsEachApprovedTransferOncePerLaterTransfer_AndKeepsWhatFits()
        {
            var priorGate = Globals.V2TransferMultiHeight;
            try
            {
                Globals.V2TransferMultiHeight = 50;
                var vaults = Enumerable.Range(1, 25).Select(Vault).ToArray();
                foreach (var vault in vaults)
                    SeedVault(vault, 1.0M);
                // Four transfers of one sender wait, each drawing on the same 25 vaults, with Data too long to be remembered.
                var pad = new string(' ', VBTCService.MaxRememberedOutflowData);
                var waiting = Enumerable.Range(0, 4).Select(i => Transfer(MultiData(vaults.Select(v => (v, 0.1M + 0.01M * i)), pad: pad), nonce: i)).ToList();
                foreach (var tx in waiting)
                    TransactionData.GetPool().InsertSafe(tx);

                var before = VBTCService.OutflowReads;
                var chosen = await TransactionData.ProcessTxPool();
                var reads = VBTCService.OutflowReads - before;

                Assert.Equal(waiting.Select(t => t.Hash).ToArray(), chosen.Select(t => t.Hash).ToArray());
                // Reading each approved transfer for each vault of each later one would alone be 25 x (1 + 2 + 3) = 150 reads.
                Assert.True(reads < 100, $"{reads} reads");
            }
            finally { Globals.V2TransferMultiHeight = priorGate; }
        }

        [Fact]
        public void OutflowsByVault_KeepEveryAmountInTheOrderTheTransfersAndTheirInputsCome()
        {
            var first = Transfer(MultiData(new[] { ("v:1", 0.1M), ("v:2", 0.2M), ("v:1", 0.3M) }), nonce: 1);
            var second = Transfer(JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = "v:1", FromAddress = Sender, ToAddress = Recipient, Amount = 0.4M }), nonce: 2);
            var notATransfer = new Transaction { TransactionType = TransactionType.TX, FromAddress = Sender, Data = second.Data };

            var byVault = VBTCService.TransferOutflowsByVault(new[] { first, notATransfer, second });

            Assert.Equal(new[] { "v:1", "v:2" }, byVault.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
            Assert.Equal(new[] { 0.1M, 0.3M, 0.4M }, byVault["v:1"].ToArray());
            Assert.Equal(new[] { 0.2M }, byVault["v:2"].ToArray());
            Assert.False(byVault.ContainsKey("V:1")); // vaults are matched as written, as the check matched them
        }

        [Fact]
        public void ATransferWithPaddedData_DoesNotWaitInThePool_TheSameTransferUnpaddedDoes()
        {
            var vaults = Enumerable.Range(1, 25).Select(Vault).ToArray();
            var inputs = vaults.Select(v => (v, 0.001M)).ToList();
            var padded = Transfer(MultiData(inputs, pad: new string(' ', VBTCService.MaxRememberedOutflowData)), nonce: 1);
            // Padding reads as the same transfer.
            Assert.Equal(VBTCService.GetVbtcV2TransferOutflows(Transfer(MultiData(inputs))).ToArray(), VBTCService.GetVbtcV2TransferOutflows(padded).ToArray());

            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(padded, TransactionData.GetPool(), out var reason));
            Assert.Equal($"A vBTC transfer's data is at most {VBTCService.MaxRememberedOutflowData} characters.", reason);
            Assert.False(TransactionData.AddToPool(padded).GetAwaiter().GetResult());
            Assert.Equal(0, TransactionData.GetPool().Count());

            var plain = Transfer(MultiData(inputs), nonce: 1);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(plain, TransactionData.GetPool(), out reason), reason);
            Assert.Equal(plain.Hash, TransactionData.GetPool().FindAll().Single().Hash);
            // What waits is remembered: checking against it parses nothing again.
            Assert.True(VBTCService.RemembersOutflowsOf(plain.Data));
        }

        [Fact]
        public void TheLongestTransferAWalletWrites_IsWithinTheLength_HoweverItIsSpaced()
        {
            // The most inputs a transfer may have, the longest UID a contract may have (64 hex digits, ':', 20 digits) and
            // amounts with every digit a vBTC amount can carry.
            var longestUid = new string('f', 64) + ":" + new string('9', 20);
            Assert.Matches(LedgerIntegrityRules.CreationUidFormat, longestUid);
            var inputs = Enumerable.Range(0, VBTCService.MaxMultiTransferInputs).Select(_ => (longestUid, 20999999.99999999M)).ToList();

            Assert.True(MultiData(inputs).Length <= VBTCService.MaxRememberedOutflowData, $"compact: {MultiData(inputs).Length}");
            Assert.True(MultiData(inputs, Formatting.Indented).Length <= VBTCService.MaxRememberedOutflowData, $"indented: {MultiData(inputs, Formatting.Indented).Length}");
            Assert.Null(VBTCService.PaddedTransferRefusal(Transfer(MultiData(inputs, Formatting.Indented))));

            // Only vBTC transfers are held to it.
            Assert.Null(VBTCService.PaddedTransferRefusal(new Transaction { TransactionType = TransactionType.NFT_MINT, Data = new string(' ', 20000) }));
            Assert.Null(VBTCService.PaddedTransferRefusal(new Transaction { TransactionType = TransactionType.VBTC_V2_TRANSFER, Data = null }));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransferNoLongerCoveredOnItsOwnLeavesThePool(bool multi)
        {
            var prior = Globals.V2TransferMultiHeight;
            try
            {
                Globals.V2TransferMultiHeight = 1;
                var vault = Vault(7);
                SeedVault(vault, 2M);
                SeedVault(Vault(8), 5M);
                var data = multi
                    ? MultiData(new[] { (Vault(8), 1M), (vault, 3M) })
                    : JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Sender, ToAddress = Recipient, Amount = 3M });
                var tx = Transfer(data, 1);
                var (valid, refusal) = await TransactionValidatorService.VerifyTX(tx);
                Assert.False(valid);
                Assert.Contains("Insufficient vBTC balance", refusal);
                Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));

                Assert.DoesNotContain(await TransactionData.ProcessTxPool(), t => t.Hash == tx.Hash);
                Assert.False(TransactionData.GetPool().Exists(t => t.Hash == tx.Hash));
            }
            finally { Globals.V2TransferMultiHeight = prior; }
        }

        /// <summary>
        /// Two transfers of 3 on one vault from a holder of 5, each covered alone: the block builder takes the first in its
        /// sender's order (the lower nonce) and the other waits (it is not deleted), whichever is older or came first.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TwoTransfersAffordableAloneButNotTogether_TheBlockBuilderTakesOne(bool reversed)
        {
            var vault = Vault(7);
            SeedVault(vault, 5.0M);
            Transaction Of(long nonce, long at)
            {
                var tx = Transfer(JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Sender, ToAddress = Recipient, Amount = 3.0M }), nonce);
                tx.Timestamp = at;
                tx.Build();
                tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, SenderKey, SenderPub);
                return tx;
            }
            var now = TimeUtil.GetTime();
            var transfers = new[] { Of(1, reversed ? now - 10 : now - 100), Of(2, reversed ? now - 100 : now - 10) };
            foreach (var tx in reversed ? transfers.Reverse() : transfers) TransactionData.GetPool().InsertSafe(tx); // reversed: the higher nonce arrives first

            var chosen = await TransactionData.ProcessTxPool();

            var first = transfers.OrderBy(t => t.Nonce).First();
            Assert.Equal(new[] { first.Hash }, chosen.Where(c => transfers.Any(t => t.Hash == c.Hash)).Select(c => c.Hash).ToArray());
            Assert.All(transfers, t => Assert.True(TransactionData.GetPool().Exists(x => x.Hash == t.Hash))); // the other waits
        }
    }
}
