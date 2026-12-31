using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class CertificateOnEveryNodeTests
    {
        /// <summary>
        /// From Globals.TransactionsAsWrittenHeight a block commits to its transactions as they are written: with its producer's hash
        /// and its committee's certificate, one whose payment is written differently from the one its producer signed for is not taken,
        /// by any way a block comes in. A hub and a download don't stage it, so nothing is judged there. The refusal says nothing about this
        /// node's state, and the producer's own block is taken after it.
        /// </summary>
        [Theory]
        [InlineData("hub", "signature")]
        [InlineData("hub", "fee")]
        [InlineData("validators' hub", "signature")]
        [InlineData("validators' hub", "fee")]
        [InlineData("message 7", "signature")]
        [InlineData("message 7", "fee")]
        [InlineData("download", "signature")]
        [InlineData("download", "fee")]
        public async Task ABlockWhosePaymentIsWrittenDifferently_IsNotTaken_AndItsProducersIs(string route, string written)
        {
            await StartTheChain();
            var tip = Tip;
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = (tip + 1, tip + 1, new(), 0, 10_485_760);
                var payment = PaymentFrom(Minter);
                payment.Fee = 0.011M;
                payment.Build();
                payment.Signature = SignatureService.CreateSignature(payment.Hash, Minter.Key, Minter.Pub);
                var good = NextBlock(Committee.Take(3), null, payment);
                var copy = Relayed(good);
                var paid = copy.Transactions.Last();
                if (written == "signature") paid.Signature = SignedAgain(paid, Minter);
                else (paid.Fee, paid.Nonce) = (0.01M, 10);
                Assert.Equal((good.Hash, good.MerkleRoot, payment.Hash), (copy.GetBlockHash(), copy.MerkleRoot, paid.GetHash()));
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(copy.ForCertificateCheck()));
                Assert.True(good.HasItsRoot());

                var since = DateTime.UtcNow;
                await Send(route, copy, Peer);
                Assert.Equal(tip, Tip);
                Assert.Null(BlockchainData.GetBlockByHeight(good.Height));
                Assert.Equal(route == "message 7" ? new[] { HashStep } : Array.Empty<string>(), StepsSince(since)); // the root is in the hash the block is judged by
                Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
                Assert.False(copy.HasItsRoot());

                await Send(route, good, "172.28.11.2");
                Assert.Equal((good.Height, good.Hash), (Tip, Globals.LastBlock.Hash));
                var kept = BlockchainData.GetBlockByHeight(good.Height)!;
                Assert.Equal(Block.TransactionText(payment), Block.TransactionText(kept.Transactions.Last()));
                Assert.True(kept.HasItsRoot());
            }
            finally
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = prior;
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
            }
        }

        /// <summary>
        /// A copy whose transactions carry other values in the fields a node writes itself (id, height, rating, status) is its producer's
        /// block, by every way it can come: they are set to their plain values before anything is measured, so a payment as large as
        /// a block may carry is no larger for them, and the block is stored without them.
        /// </summary>
        [Theory]
        [InlineData("hub")]
        [InlineData("validators' hub")]
        [InlineData("message 7")]
        [InlineData("download")]
        [InlineData("the casters' own store")]
        [InlineData("a check on the side")]
        [InlineData("fork recovery")]
        public async Task TheFieldsANodeWritesItself_AreSetBeforeABlockIsMeasured_ByEveryWay(string route)
        {
            await StartTheChain();
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = (Tip + 1, Tip + 1, new(), 0, 10_485_760);
                var payment = PaymentFrom(Minter);
                (payment.Fee, payment.Height) = (0.011M, Tip + 1);
                for (int room = 1_000, length = 0; room != 0;)
                {
                    payment.Data = new string('m', length += room);
                    payment.Build();
                    payment.Signature = SignatureService.CreateSignature(payment.Hash, Minter.Key, Minter.Pub);
                    room = LedgerIntegrityRules.DefaultMaxTxSizeBytes - Newtonsoft.Json.JsonConvert.SerializeObject(payment).Length;
                }
                var good = NextBlock(Committee.Take(3), null, payment);
                var copy = Relayed(good);
                foreach (var tx in copy.Transactions)
                    (tx.Id, tx.Height, tx.TransactionRating, tx.TransactionStatus) = (LiteDB.ObjectId.NewObjectId(), long.MinValue, (TransactionRating)int.MinValue, (TransactionStatus)int.MinValue);
                Assert.False(TransactionValidatorService.VerifyTXSize(copy.Transactions.Last(), LedgerIntegrityRules.DefaultMaxTxSizeBytes));
                Assert.True(copy.HasItsRoot());

                if (route == "a check on the side") Assert.True(await BlockValidatorService.ValidateBlockForTask(copy, false));
                else if (route == "fork recovery") Assert.Null(ForkCorrectionService.TransactionIntegrityError(copy));
                else await Send(route, copy, Peer);
                if (route is "a check on the side" or "fork recovery")
                    Assert.True(await BlockValidatorService.ValidateBlock(copy, false));

                Assert.Equal((good.Height, good.Hash), (Tip, Globals.LastBlock.Hash));
                var kept = BlockchainData.GetBlockByHeight(good.Height)!;
                Assert.True(kept.HasItsRoot());
                foreach (var tx in kept.Transactions)
                    Assert.Equal((good.Height, null, null), (tx.Height, tx.TransactionRating, tx.TransactionStatus));
            }
            finally
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = prior;
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
            }
        }

        /// <summary>
        /// What a block's root takes as one is one before a node measures or judges anything, by every way a block can come in. A copy with other zeros in
        /// every amount and fee, empty texts where the block has none and a text in the field a reward has no signature in, is the
        /// producer's block: as large as a block may be, it is no larger for them, and it is stored without them.
        /// </summary>
        [Theory]
        [InlineData("hub")]
        [InlineData("validators' hub")]
        [InlineData("casters' hub")]
        [InlineData("message 7")]
        [InlineData("message 7 to a caster")]
        [InlineData("pushed to a caster")]
        [InlineData("download")]
        [InlineData("the casters' own store")]
        [InlineData("a check on the side")]
        [InlineData("fork recovery")]
        public async Task ACopyThatDiffersInWhatTheRootTakesAsOne_IsTheBlock_ByEveryWay(string route)
        {
            await StartTheChain();
            typeof(Nodes.BlockcasterNode).GetField("_acceptedHeight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, -1L); // another test's chain was longer
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs) = (Tip + 1, Tip + 1, Tip + 1, new(), 0);
                Globals.DownloadCertificateHeight = Tip + 1;
                var good = NextBlock(Committee.Take(3), null, PaymentFrom(Minter));
                var form = Relayed(good);
                Block.SetFieldsOutsideTheRoot(form.Height, form.Transactions[0]);
                Block.SetFieldsOutsideTheRoot(form.Height, form.Transactions[1]);
                var copy = Relayed(good);
                foreach (var tx in copy.Transactions)
                {
                    static decimal WithMorePlaces(decimal value) => value == 0M ? new decimal(0, 0, 0, false, 28) : value * 1.0000000000000000000000000000M;
                    (tx.Amount, tx.Fee, tx.Data) = (WithMorePlaces(tx.Amount), WithMorePlaces(tx.Fee), "");
                }
                copy.Transactions[0].Signature = new string('t', 200);
                Assert.Equal((good.Hash, true), (copy.GetBlockHash(), copy.HasItsRoot()));
                form.Size = BlockStaging.LocalSize(form);
                Globals.MaxBlockSizeBytes = route == "the casters' own store" ? 10_485_760 : (int)BlockStaging.LocalSize(form); // a caster leaves room for what the casters add
                Assert.True(BlockStaging.LocalSize(copy) > Globals.MaxBlockSizeBytes || route == "the casters' own store");

                if (route == "a check on the side") Assert.True(await BlockValidatorService.ValidateBlockForTask(Relayed(copy), false));
                else if (route == "fork recovery") Assert.Null(ForkCorrectionService.TransactionIntegrityError(Relayed(copy)));
                else await Send(route, copy, Peer);
                if (route is "a check on the side" or "fork recovery")
                    Assert.True(await BlockValidatorService.ValidateBlock(Relayed(copy), false));

                Assert.Equal((good.Height, good.Hash), (Tip, Globals.LastBlock.Hash));
                Assert.Empty(Globals.BannedIPs);
                foreach (var kept in new[] { Globals.LastBlock, BlockchainData.GetBlockByHeight(good.Height)! })
                {
                    Assert.Equal(Newtonsoft.Json.JsonConvert.SerializeObject(form.Transactions), Newtonsoft.Json.JsonConvert.SerializeObject(kept.Transactions));
                    Assert.Null(ForkCorrectionService.TransactionIntegrityError(Relayed(kept)));
                }
            }
            finally
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = prior;
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
            }
        }

        /// <summary>
        /// The last block below the height, by every way a block can come in: a node keeps its transactions as they came, with the amounts as they are
        /// written, a text for the reward's signature, the ids and ratings, and what it sends on is byte for byte what it was sent. An
        /// empty text is none in the store there too.
        /// </summary>
        [Theory]
        [InlineData("hub")]
        [InlineData("validators' hub")]
        [InlineData("casters' hub")]
        [InlineData("message 7")]
        [InlineData("message 7 to a caster")]
        [InlineData("pushed to a caster")]
        [InlineData("download")]
        [InlineData("the casters' own store")]
        [InlineData("a check on the side")]
        [InlineData("fork recovery")]
        public async Task BelowTheHeight_ABlockIsKeptAndSentAsItCame_ByEveryWay(string route)
        {
            await StartTheChain();
            typeof(Nodes.BlockcasterNode).GetField("_acceptedHeight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, -1L); // another test's chain was longer
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs) = (Tip + 2, Tip + 2, Tip + 1, new(), 0);
                Globals.DownloadCertificateHeight = Tip + 1;
                var payment = PaymentFrom(Minter);
                (payment.Amount, payment.Fee) = (1.5000M, payment.Fee + 0.0000000000M);
                payment.Build();
                payment.Signature = SignatureService.CreateSignature(payment.Hash, Minter.Key, Minter.Pub);
                payment.Data = ""; // hashed as none
                (payment.Id, payment.TransactionRating, payment.TransactionStatus) = (LiteDB.ObjectId.Empty, TransactionRating.D, TransactionStatus.Pending); // an id's digits do not come back from JSON
                var good = NextBlock(Committee.Take(3), null, payment);
                good.Transactions[0].Signature = "COINBASE_TX";
                foreach (var tx in good.Transactions) tx.Height = good.Height; // a node sets it at every height
                good = Relayed(good); // as it is once it was sent: this JSON writes a whole amount with one place
                Assert.True(good.HasItsRoot());
                static string Text(Block block) => Newtonsoft.Json.JsonConvert.SerializeObject(block.Transactions);
                static string OnTheHub(Block block) => System.Text.Json.JsonSerializer.Serialize(block.Transactions);
                static string AsKept(string text) => text.Replace("\"Data\":\"\"", "\"Data\":null").Replace("\"data\":\"\"", "\"data\":null");
                var (text, hub) = (Text(good), OnTheHub(good));
                Assert.Contains("1.5000", text);
                Assert.NotEqual(text, AsKept(text));

                if (route == "a check on the side")
                {
                    var side = Relayed(good);
                    Assert.True(await BlockValidatorService.ValidateBlockForTask(side, false));
                    Assert.Equal((text, hub), (Text(side), OnTheHub(side)));
                }
                else if (route == "fork recovery")
                {
                    var side = Relayed(good);
                    Assert.Null(ForkCorrectionService.TransactionIntegrityError(side));
                    Assert.Equal((text, hub), (Text(side), OnTheHub(side)));
                }
                else await Send(route, good, Peer);
                if (route is "a check on the side" or "fork recovery")
                    Assert.True(await BlockValidatorService.ValidateBlock(Relayed(good), false));

                Assert.Equal((good.Height, good.Hash), (Tip, Globals.LastBlock.Hash));
                var kept = BlockchainData.GetBlockByHeight(good.Height)!;
                Assert.Equal((AsKept(text), AsKept(hub)), (Text(kept), OnTheHub(kept)));
                Assert.Equal((AsKept(text), AsKept(hub)), (Text(Relayed(kept)), OnTheHub(Relayed(kept))));
            }
            finally
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CanonicalInputHeight, Globals.CertEnforceHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs) = prior;
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
            }
        }

        /// <summary>A block by the way it comes in; the copy given is the one that is judged.</summary>
        private async Task Send(string route, Block sent, string from)
        {
            var block = Relayed(sent);
            block.Size = BlockStaging.LocalSize(block);
            Globals.NetworkValidators[Producer.Address] = new NetworkValidator { Address = Producer.Address, PublicKey = Producer.Pub, IPAddress = from };
            switch (route)
            {
                case "hub": await Sender(from).ReceiveBlock(block); break;
                case "validators' hub": await new P2P.P2PValidatorServer { Context = Sender(from).Context, Clients = Sender(from).Clients }.ReceiveBlockVal(block); break;
                case "casters' hub": await new P2P.P2PBlockcasterServer { Context = Sender(from).Context, Clients = Sender(from).Clients }.ReceiveBlockVal(block); break;
                case "message 7": await Nodes.ValidatorNode.ReceiveConfirmedBlock(Newtonsoft.Json.JsonConvert.SerializeObject(block), from); break;
                case "message 7 to a caster": await Nodes.BlockcasterNode.ReceiveConfirmedBlock(Newtonsoft.Json.JsonConvert.SerializeObject(block), from); break;
                case "pushed to a caster":
                    var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                    http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(from);
                    var casters = Globals.BlockCasters;
                    Globals.BlockCasters = new() { new Peers { PeerIP = from, ValidatorAddress = Committee[0].Address } };
                    try { await new Controllers.ValidatorController { ControllerContext = new() { HttpContext = http } }.ReceiveCatchUpBlock(block); }
                    finally { Globals.BlockCasters = casters; }
                    break;
                case "download":
                    await Globals.BlocksDownloadSlim.WaitAsync();
                    try
                    {
                        if (BlockStaging.Stage(block, from)) await BlockValidatorService.ValidateBlocks(true);
                    }
                    finally { Globals.BlocksDownloadSlim.Release(); }
                    break;
                case "the casters' own store":
                    try
                    {
                        SigningRecord.ResetForTests();
                        AttestationGuard.ResetForTests();
                        AttestationGuard.UseDatabaseStoreForTests();
                        // As HeldClaimResolver offers a block again: signed only when this copy is taken, and with its certificate made for it.
                        if (await ConsensusCertificateHelper.WhyNotSign(block, thisCopy: true) != null) break;
                        Assert.True(AttestationGuard.TryClaim(block));
                        AttestationGuard.ForgetMemoryForTests();
                        var signed = AttestationGuard.SignedBlockAt(block.Height)!;
                        Assert.True(await ConsensusCertificateHelper.TryAttachCertificateAsync(signed, signed.Validator));
                        await BlockValidatorService.ValidateBlock(signed, false);
                    }
                    finally
                    {
                        SigningRecord.ResetForTests();
                        AttestationGuard.ResetForTests();
                    }
                    break;
                default: throw new ArgumentException(route);
            }
        }

        /// <summary>Another signature of the same sender over the same transaction.</summary>
        private static string SignedAgain(Transaction tx, V by)
        {
            var again = EllipticCurve.Ecdsa.sign(tx.Hash, by.Key);
            if (again.s > EllipticCurve.Curves.secp256k1.N / 2) again = new EllipticCurve.Signature(again.r, EllipticCurve.Curves.secp256k1.N - again.s);
            var signature = again.toBase64() + "." + tx.Signature.Split('.', 2)[1];
            Assert.NotEqual(tx.Signature, signature);
            Assert.True(SignatureService.VerifySignature(by.Address, tx.Hash, signature));
            return signature;
        }
    }
}
