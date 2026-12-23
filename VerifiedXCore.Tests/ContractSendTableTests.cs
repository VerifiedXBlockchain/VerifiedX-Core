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
    /// What the contract language's send() writes is kept for the one read of the code that sent it, outside a block at
    /// every height and in a block from Globals.ContractSendsPerReadHeight: the process's table keeps nothing, and code
    /// that sends under one key reads the same every time, as on a node that has just started. Below the height a block's
    /// code writes the process's table as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ContractSendTableTests : IDisposable
    {
        private const string Uid = "7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e7e:1790900000";
        private const string Minter = "RMinterAddressForSendTableTests0000";
        private const string Key = "sendTableTestKey";
        private readonly long _priorHeight = Globals.ContractSendsPerReadHeight;

        public void Dispose()
        {
            Globals.ContractSendsPerReadHeight = _priorHeight;
            lock (SendTable.SCReadData) SendTable.SCReadData.Remove(Key);
        }

        private static string Plain() => VbtcTestContracts.BuildContractData(Uid, Minter, null, name: "Plain");

        /// <summary>A body that sends a text of <paramref name="length"/> characters under <see cref="Key"/>, <paramref name="times"/> times.</summary>
        private static string Sending(int length = 1_000, int times = 1) =>
            NEW29_ContractCodeTests.WithCode(Plain(), string.Join("\n", Enumerable.Repeat($"send(\"{Key}|->{new string('x', length)}\")", times)));

        private static SmartContractMain Read(string body) => SmartContractMain.GenerateSmartContractInMemory(body);

        [Fact]
        public void OutsideABlock_ABodyThatSends_LeavesNothingBehind_AndReadsTheSameEachTime()
        {
            var body = Sending();
            var before = SendTable.SCReadData.Count;

            Assert.Equal(Uid, Read(body).SmartContractUID);
            Assert.Equal(Uid, Read(body).SmartContractUID); // a second send of the key in the process's table threw

            Assert.False(SendTable.SCReadData.ContainsKey(Key));
            Assert.Equal(before, SendTable.SCReadData.Count);
        }

        [Fact]
        public void InABlockFromTheHeight_ABodyThatSends_LeavesNothingBehind_AndReadsTheSameEachTime()
        {
            Globals.ContractSendsPerReadHeight = 500;
            var body = Sending();
            using (ContractClock.ForBlock(null, 500))
            {
                Assert.Equal(Uid, Read(body).SmartContractUID);
                Assert.Equal(Uid, Read(body).SmartContractUID);
            }
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public void InABlockBelowTheHeight_TheProcessTableKeepsTheText_AsBefore()
        {
            Globals.ContractSendsPerReadHeight = 500;
            var body = Sending();
            using (ContractClock.ForBlock(null, 499))
            {
                Assert.Equal(Uid, Read(body).SmartContractUID);
                Assert.True(SendTable.SCReadData.ContainsKey(Key));
                Assert.ThrowsAny<Exception>(() => Read(body));
            }
        }

        [Fact]
        public void OutsideABlock_ReadingASendingBodyAfterABlockBelowTheHeight_IsNotAffectedByIt()
        {
            Globals.ContractSendsPerReadHeight = 500;
            var body = Sending();
            using (ContractClock.ForBlock(null, 499))
                Read(body);
            Assert.True(SendTable.SCReadData.ContainsKey(Key));

            Assert.Equal(Uid, Read(body).SmartContractUID);
        }

        [Fact]
        public void TwoSendsOfOneKeyInOneRead_FailEveryTime()
        {
            var body = Sending(times: 2);
            Assert.ThrowsAny<Exception>(() => Read(body));
            Assert.ThrowsAny<Exception>(() => Read(body));
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public void ABodyThatSendsALongText_KeepsNoneOfIt_AfterManyReads()
        {
            var body = Sending(length: 20_000);
            var before = SendTable.SCReadData.Values.Sum(v => v.Sum(t => t.Length));
            for (var i = 0; i < 20; i++)
                Read(body);
            Assert.Equal(before, SendTable.SCReadData.Values.Sum(v => v.Sum(t => t.Length)));
        }

        [Fact]
        public async Task ReadsOnSeveralThreads_EachReadTheSendingBody()
        {
            var body = Sending();
            var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Read(body).SmartContractUID)));
            Assert.All(reads, uid => Assert.Equal(Uid, uid));
            Assert.False(SendTable.SCReadData.ContainsKey(Key));
        }

        [Fact]
        public void AnOrdinaryBody_StillReads_InABlockAndOutside()
        {
            Globals.ContractSendsPerReadHeight = 500;
            Assert.Equal(Uid, Read(Plain()).SmartContractUID);
            using (ContractClock.ForBlock(null, 499))
                Assert.Equal(Uid, Read(Plain()).SmartContractUID);
            using (ContractClock.ForBlock(null, 500))
                Assert.Equal(Uid, Read(Plain()).SmartContractUID);
        }
    }

    /// <summary>
    /// The same through a transaction's judging: a refused rewrite of a stored contract whose code sends is refused alike
    /// each time it is judged, and leaves nothing in the process's table.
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
        private readonly int _priorTimeout = Globals.NFTTimeout;
        private readonly (PrivateKey Key, string Pub, string Address) _minter = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();

        public ContractSendTableRouteTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"sendTable_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.RoyaltyRewriteRulesHeight = Gate;
            Globals.NFTTimeout = 15;
            DbContext.Initialize();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _minter.Address, Balance = 1000M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 1000M, Nonce = 0 });
            Globals.LastBlock = new Block { Height = Gate - 1 };
        }

        public void Dispose()
        {
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            lock (SendTable.SCReadData) SendTable.SCReadData.Remove(Key);
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.RoyaltyRewriteRulesHeight = _priorRoyaltyGate;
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

        private string RoyaltyBody(string uid, decimal amount) =>
            VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures>
            {
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Royalty,
                    FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = amount, RoyaltyPayToAddress = _minter.Address }),
                },
            });

        private Transaction Update(string uid, string body)
        {
            var tx = new Transaction
            {
                FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Update()", ContractUID = uid, Data = body, MD5List = "NA", ToAddress = _owner.Address } }),
            };
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        [Fact]
        public async Task ARefusedRewriteOfAStoredBodyThatSends_IsRefusedAlikeEachTime_AndLeavesNothingBehind()
        {
            var uid = Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
            var stored = NEW29_ContractCodeTests.WithCode(RoyaltyBody(uid, 0.05M), $"send(\"{Key}|->{new string('x', 10_000)}\")");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = stored, MinterAddress = _minter.Address, OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0,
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
    }
}
