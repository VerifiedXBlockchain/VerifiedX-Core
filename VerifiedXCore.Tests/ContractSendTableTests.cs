using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Xunit;
using SendTable = Trillium.ReadConstants.ReadConstants;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the contract language's send() writes is kept for the one read of the code that sent it from
    /// Globals.ContractSendsPerReadHeight: in a block from its own height, outside a block from the next block's. The
    /// process's table then keeps nothing, and code that sends under one key reads the same every time, as on a node that
    /// has just started. Below the height every read writes the process's table as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ContractSendTableTests : IDisposable
    {
        private const long Gate = 500;
        private const string Uid = "7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e:1790900000";
        private const string Minter = "RMinterAddressForSendTableTests0000";
        private const string Key = "sendTableTestKey";
        private readonly long _priorHeight = Globals.ContractSendsPerReadHeight;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string _tempRoot;

        public ContractSendTableTests()
        {
            // Every read resets the runner, which empties its submissions folder under the node's data path: a folder of this test's own.
            _tempRoot = Path.Combine(Path.GetTempPath(), $"sendTableReads_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.ContractSendsPerReadHeight = Gate;
            TipBelowGate();
            LedgerIntegrityRules.ForgetStoredFeatureReads(); // and the reads a limit stopped: each test reads its bodies afresh
        }

        public void Dispose()
        {
            Globals.ContractSendsPerReadHeight = _priorHeight;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            lock (SendTable.SCReadData) SendTable.SCReadData.Remove(Key);
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        /// <summary>The next block is below the height.</summary>
        private static void TipBelowGate() => Globals.LastBlock = new Block { Height = Gate - 2 };
        /// <summary>The next block is at the height.</summary>
        private static void TipAtGate() => Globals.LastBlock = new Block { Height = Gate - 1 };

        private static string Plain() => VbtcTestContracts.BuildContractData(Uid, Minter, null, name: "Plain");

        /// <summary>A body that sends a text of <paramref name="length"/> characters under <see cref="Key"/>, <paramref name="times"/> times.</summary>
        private static string Sending(int length = 1_000, int times = 1) =>
            NEW29_ContractCodeTests.WithCode(Plain(), string.Join("\n", Enumerable.Repeat($"send(\"{Key}|->{new string('x', length)}\")", times)));

        private static SmartContractMain Read(string body) => SmartContractMain.GenerateSmartContractInMemory(body);

        private static SmartContractMain ReadInBlock(string body, long height)
        {
            using (ContractClock.ForBlock(null, height))
                return Read(body);
        }

        [Fact]
        public void OutsideABlock_FromTheNextBlocksHeight_ABodyThatSends_LeavesNothingBehind_AndReadsTheSameEachTime()
        {
            TipAtGate();
            var body = Sending();
            var before = SendTable.SCReadData.Count;

            Assert.Equal(Uid, Read(body).SmartContractUID);
            Assert.Equal(Uid, Read(body).SmartContractUID);

            Assert.False(SendTable.SCReadData.ContainsKey(Key));
            Assert.Equal(before, SendTable.SCReadData.Count);
        }

        [Fact]
        public void OutsideABlock_BelowTheNextBlocksHeight_TheProcessTableKeepsTheText_AsBefore()
        {
            var body = Sending();
            Assert.Equal(Uid, Read(body).SmartContractUID);
            Assert.True(SendTable.SCReadData.ContainsKey(Key));
            Assert.ThrowsAny<Exception>(() => Read(body));
        }

        [Fact]
        public void InABlockFromTheHeight_ABodyThatSends_LeavesNothingBehind_AndReadsTheSameEachTime()
        {
            var body = Sending();
            Assert.Equal(Uid, ReadInBlock(body, Gate).SmartContractUID);
            Assert.Equal(Uid, ReadInBlock(body, Gate).SmartContractUID);
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public void InABlockBelowTheHeight_TheProcessTableKeepsTheText_AsBefore()
        {
            TipAtGate(); // the block's own height decides, not the tip
            var body = Sending();
            Assert.Equal(Uid, ReadInBlock(body, Gate - 1).SmartContractUID);
            Assert.True(SendTable.SCReadData.ContainsKey(Key));
            Assert.ThrowsAny<Exception>(() => ReadInBlock(body, Gate - 1));
        }

        [Fact]
        public void BelowTheHeight_AnAdmissionReadThenABlockRead_Throws_AsBefore()
        {
            var body = Sending();
            Assert.Equal(Uid, Read(body).SmartContractUID);
            Assert.ThrowsAny<Exception>(() => ReadInBlock(body, Gate - 1));
        }

        [Fact]
        public void FromTheHeight_AnAdmissionReadThenABlockRead_BothRead()
        {
            TipAtGate();
            var body = Sending();
            Assert.Equal(Uid, Read(body).SmartContractUID);
            Assert.Equal(Uid, ReadInBlock(body, Gate).SmartContractUID);
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public void TwoSendsOfOneKeyInOneRead_FailEveryTime()
        {
            TipAtGate();
            var body = Sending(times: 2);
            Assert.ThrowsAny<Exception>(() => Read(body));
            Assert.ThrowsAny<Exception>(() => Read(body));
            Assert.ThrowsAny<Exception>(() => ReadInBlock(body, Gate));
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public void ABodyThatSendsALongText_KeepsNoneOfIt_AfterManyReads()
        {
            TipAtGate();
            var body = Sending(length: 20_000);
            var before = SendTable.SCReadData.Values.Sum(v => v.Sum(t => t.Length));
            for (var i = 0; i < 20; i++)
                Read(body);
            Assert.Equal(before, SendTable.SCReadData.Values.Sum(v => v.Sum(t => t.Length)));
        }

        [Fact]
        public async Task ReadsOnSeveralThreads_EachReadTheSendingBody()
        {
            TipAtGate();
            var body = Sending();
            var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Read(body).SmartContractUID)));
            Assert.All(reads, uid => Assert.Equal(Uid, uid));
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public void AnOrdinaryBody_StillReads_OnBothSidesOfTheHeight()
        {
            Assert.Equal(Uid, Read(Plain()).SmartContractUID);
            Assert.Equal(Uid, ReadInBlock(Plain(), Gate - 1).SmartContractUID);
            TipAtGate();
            Assert.Equal(Uid, Read(Plain()).SmartContractUID);
            Assert.Equal(Uid, ReadInBlock(Plain(), Gate).SmartContractUID);
        }
    }

    /// <summary>
    /// The same through a transaction's judging and a block's apply: a refused rewrite and a sale completion of a stored
    /// contract whose code sends, at admission, in block validation and in the apply, on both sides of the height.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ContractSendTableRouteTests : IDisposable
    {
        private const long Gate = 1000;
        private const string Key = "sendTableRouteKey";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorRoyaltyGate = Globals.RoyaltyRewriteRulesHeight;
        private readonly long _priorSendsGate = Globals.ContractSendsPerReadHeight;
        private readonly int _priorTimeout = Globals.NFTTimeout;
        private readonly (PrivateKey Key, string Pub, string Address) _minter = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _buyer = NewKey();

        public ContractSendTableRouteTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"sendTable_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.RoyaltyRewriteRulesHeight = Gate;
            Globals.ContractSendsPerReadHeight = Gate;
            Globals.NFTTimeout = 15;
            DbContext.Initialize();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            foreach (var account in new[] { _minter, _owner, _buyer })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = account.Address, Balance = 1000M, Nonce = 0 });
            Globals.LastBlock = new Block { Height = Gate - 1 };
        }

        public void Dispose()
        {
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            lock (SendTable.SCReadData) SendTable.SCReadData.Remove(Key);
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.RoyaltyRewriteRulesHeight = _priorRoyaltyGate;
            Globals.ContractSendsPerReadHeight = _priorSendsGate;
            Globals.NFTTimeout = _priorTimeout;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();

        private string RoyaltyBody(string uid, decimal amount) =>
            VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures>
            {
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Royalty,
                    FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = amount, RoyaltyPayToAddress = _minter.Address }),
                },
            });

        private static string Sends(string body) => NEW29_ContractCodeTests.WithCode(body, $"send(\"{Key}|->{new string('x', 10_000)}\")");

        private static Transaction Signed(Transaction tx, (PrivateKey Key, string Pub, string Address) by)
        {
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private Transaction Update(string uid, string body) => Signed(new Transaction
        {
            FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Update()", ContractUID = uid, Data = body, MD5List = "NA", ToAddress = _owner.Address } }),
        }, _owner);

        /// <summary>A contract listed by its owner for the buyer, whose stored code sends.</summary>
        private string ListedSendingContract()
        {
            var uid = NewUid();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = Sends(VbtcTestContracts.PlainNftContractData), MinterAddress = _owner.Address,
                OwnerAddress = _owner.Address, NextOwner = _buyer.Address, IsLocked = true, PurchaseAmount = 10M, Nonce = 0,
            });
            return uid;
        }

        /// <summary>The buyer's completion, one inner payment to the owner, as the wallet writes a royalty-less one.</summary>
        private Transaction SaleComplete(string uid)
        {
            var inner = Signed(new Transaction
            {
                FromAddress = _buyer.Address, ToAddress = _owner.Address, Amount = 10M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_SALE,
                Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = uid, Royalty = false, TXNum = "1/1" }),
            }, _buyer);
            return Signed(new Transaction
            {
                FromAddress = _buyer.Address, ToAddress = _owner.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_SALE,
                Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = uid, Royalty = false, Transactions = new List<Transaction> { inner }, KeySign = Guid.NewGuid().ToString("N") }),
            }, _buyer);
        }

        [Fact]
        public async Task ARefusedRewriteOfAStoredBodyThatSends_IsRefusedAlikeEachTime_AndLeavesNothingBehind()
        {
            var uid = NewUid();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = Sends(RoyaltyBody(uid, 0.05M)), MinterAddress = _minter.Address, OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0,
            });
            var changed = Update(uid, RoyaltyBody(uid, 0.10M));

            var (okFirst, whyFirst) = await TransactionValidatorService.VerifyTX(changed);
            var (okAgain, whyAgain) = await TransactionValidatorService.VerifyTX(changed);

            Assert.False(okFirst);
            Assert.Contains("Royalty feature cannot be changed", whyFirst);
            Assert.False(okAgain);
            Assert.Equal(whyFirst, whyAgain);
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public async Task FromTheHeight_ASaleOfAStoredBodyThatSends_PassesAtAdmissionAndInItsBlock_AndLeavesNothingBehind()
        {
            var sale = SaleComplete(ListedSendingContract());

            var (okAdmitted, whyAdmitted) = await TransactionValidatorService.VerifyTX(sale);
            Assert.True(okAdmitted, whyAdmitted);
            var (okInBlock, whyInBlock) = await TransactionValidatorService.VerifyTX(sale, blockVerify: true, blockHeight: Gate);
            Assert.True(okInBlock, whyInBlock);
            var (okAgain, whyAgain) = await TransactionValidatorService.VerifyTX(sale, blockVerify: true, blockHeight: Gate);
            Assert.True(okAgain, whyAgain);
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public async Task BelowTheHeight_ASaleAdmittedOnANode_IsRefusedInItsBlockThere_AsBefore()
        {
            Globals.LastBlock = new Block { Height = Gate - 2 };
            var sale = SaleComplete(ListedSendingContract());

            var (okAdmitted, whyAdmitted) = await TransactionValidatorService.VerifyTX(sale);
            Assert.True(okAdmitted, whyAdmitted);
            Assert.True(SendTable.SCReadData.ContainsKey(Key));
            var (okInBlock, _) = await TransactionValidatorService.VerifyTX(sale, blockVerify: true, blockHeight: Gate - 1);
            Assert.False(okInBlock);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheApplyOfAMintWhoseBodySends_WritesTheProcessTable_OnlyBelowTheHeight(bool atGate)
        {
            var height = atGate ? Gate : Gate - 1;
            Globals.LastBlock = new Block { Height = height - 1 };
            var uid = NewUid();
            var mint = Signed(new Transaction
            {
                FromAddress = _minter.Address, ToAddress = _minter.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_MINT, Height = height,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = Sends(VbtcTestContracts.BuildContractData(uid, _minter.Address, null, name: "Sends")), MD5List = "NA" } }),
            }, _minter);

            await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction> { mint } });

            Assert.NotNull(SmartContractStateTrei.GetSmartContractState(uid));
            Assert.Equal(!atGate, SendTable.SCReadData.ContainsKey(Key));
        }
    }
}
