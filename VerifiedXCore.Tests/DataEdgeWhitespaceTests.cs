using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A transaction's hash covers its Data verbatim. The block store kept text as given only once it stopped trimming:
    /// a block whose Data ended in a space read back with another hash, and every node that took it from a peer's store
    /// refused it. The store now keeps text as given, and Data that starts or ends with whitespace is refused at admission,
    /// and in a block from DataEdgeWhitespaceHeight, so nodes that still trim are never handed one.
    /// </summary>
    [Collection("DbContextSequential")]
    public class DataEdgeWhitespaceTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly (PrivateKey Key, string Pub, string Address) _from;

        public DataEdgeWhitespaceTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"dataedge_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 1000 };
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            _from = (key, pub, AccountData.GetHumanAddress(pub));
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _from.Address, Balance = 100M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private Transaction Signed(string data)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _from.Address, ToAddress = _from.Address, Amount = 1.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.TX, Data = data,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _from.Key, _from.Pub);
            return tx;
        }

        [Theory]
        [InlineData("memo ")]
        [InlineData(" memo")]
        [InlineData("\tmemo\n")]
        public void ABlockStored_ReadsBackWithItsTransactionsHash(string data)
        {
            var tx = Signed(data);
            var block = new Block { Height = 77, Hash = new string('d', 64), Transactions = new List<Transaction> { tx } };
            BlockchainData.GetBlocks().InsertSafe(block);

            var stored = BlockchainData.GetBlocks().FindOne(b => b.Height == 77);
            Assert.Equal(data, stored.Transactions[0].Data);
            Assert.Equal(tx.Hash, stored.Transactions[0].GetHash());
        }

        [Fact]
        public async Task DataStartingOrEndingWithWhitespace_IsRefusedAtAdmission_AndInABlockFromTheHeight()
        {
            const string refused = "A transaction's Data may not start or end with whitespace.";
            Assert.Equal((false, refused), await TransactionValidatorService.VerifyTX(Signed("memo ")));
            Assert.Equal((false, refused), await TransactionValidatorService.VerifyTX(Signed(" memo")));
            Assert.NotEqual(refused, (await TransactionValidatorService.VerifyTX(Signed("me mo"))).Item2);

            var prior = Globals.DataEdgeWhitespaceHeight;
            Globals.DataEdgeWhitespaceHeight = 2_000;
            try
            {
                Assert.Equal((false, refused), await TransactionValidatorService.VerifyTX(Signed("memo "), false, true, false, null, false, 2_000));
                Assert.NotEqual(refused, (await TransactionValidatorService.VerifyTX(Signed("memo "), false, true, false, null, false, 1_999)).Item2);
            }
            finally { Globals.DataEdgeWhitespaceHeight = prior; }
        }
    }
}
