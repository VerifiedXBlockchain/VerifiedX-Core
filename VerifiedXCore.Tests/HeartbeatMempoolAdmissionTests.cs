using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Validator heartbeats are free. The mempool holds one registration or heartbeat per validator, takes no heartbeat
    /// larger than an honest one needs, and a fee-paying transaction displaces free ones, whatever their rating, when the pool is full.
    /// Driven through a peer's SendTxToMempool, as a relayed transaction arrives.
    /// </summary>
    [Collection("DbContextSequential")]
    public class HeartbeatMempoolAdmissionTests : BtcAttestTestBase
    {
        public HeartbeatMempoolAdmissionTests() : base(realMainnetRules: false) { }

        private static int _peer;

        private static P2PServer Peer()
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            var n = ++_peer;
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse($"172.28.{n / 250}.{n % 250 + 1}"));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            return new P2PServer { Context = context.Object };
        }

        private static Task Relay(Transaction tx) => Peer().SendTxToMempool(tx);

        /// <summary>A heartbeat as VBTCValidatorHeartbeatService.SendHeartbeatTransaction builds it.</summary>
        private static Transaction Heartbeat(V v, string previousIp = "", string ip = "52.1.2.3", string? baseAddress = null, long? timestamp = null)
        {
            var tx = new Transaction
            {
                Timestamp = timestamp ?? TimeUtil.GetTime(),
                FromAddress = v.Address,
                ToAddress = v.Address,
                Amount = 0.0M,
                Fee = 0.0M,
                Nonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce,
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
                Data = JsonConvert.SerializeObject(new
                {
                    ValidatorAddress = v.Address,
                    IPAddress = ip,
                    FrostPublicKey = v.Pub,
                    BaseAddress = baseAddress,
                    ReactivationBlockHeight = Globals.LastBlock.Height,
                    PreviousIPAddress = previousIp,
                    IsS3C = false,
                    Signature = SignatureService.CreateSignature(v.Address, v.Key, v.Pub),
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        private Transaction Transfer(decimal amount)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = Minter.Address,
                ToAddress = Signers[1].Address,
                Amount = amount.ToNormalizeDecimal(),
                Fee = 0,
                Nonce = StateData.GetSpecificAccountStateTrei(Minter.Address)!.Nonce,
                TransactionType = TransactionType.TX,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        private static Transaction[] PooledFrom(string address) =>
            TransactionData.GetPool().FindAll().Where(x => x.FromAddress == address).ToArray();

        private static bool IsPooled(Transaction tx) => TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash) != null;

        [Fact]
        public async Task ManyHeartbeatVariantsFromOneValidator_LeaveOneInThePool()
        {
            await Start();
            var variants = Enumerable.Range(0, 12).Select(i => Heartbeat(Signers[0], previousIp: $"10.0.0.{i}", timestamp: TimeUtil.GetTime() - i)).ToList();
            foreach (var hb in variants)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(hb);
                Assert.True(ok, why); // each is a valid heartbeat on its own
                await Relay(hb);
            }

            var held = Assert.Single(PooledFrom(Signers[0].Address));
            Assert.Equal(variants[0].Hash, held.Hash); // the first to arrive is kept

            // Another validator's heartbeat is still taken.
            var other = Heartbeat(Signers[1]);
            await Relay(other);
            Assert.True(IsPooled(other));
        }

        [Fact]
        public async Task AHeartbeatPaddedPastTheCap_IsRefused_AnHonestOneOfTheLargestShapeIsTaken()
        {
            await Start();
            // Valid by every block rule: the cap is the mempool's, not a block's.
            var padded = Heartbeat(Signers[0], previousIp: new string('1', 29_000));
            var (ok, why) = await TransactionValidatorService.VerifyTX(padded);
            Assert.True(ok, why);
            Assert.True(MempoolEvictionUtility.CalculateTransactionSize(padded) > MempoolEvictionUtility.MaxValidatorLifecycleBytes);
            await Relay(padded);
            Assert.False(IsPooled(padded));

            // The largest an honest heartbeat gets: IPv4 addresses (the only kind a validator may have) at full length in
            // both fields, and a Base address.
            const string LongIp = "203.113.254.254";
            var honest = Heartbeat(Signers[0], previousIp: LongIp, ip: LongIp, baseAddress: VerifiedXCore.Bitcoin.Services.ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(Signers[0].Pub));
            var (honestOk, honestWhy) = await TransactionValidatorService.VerifyTX(honest);
            Assert.True(honestOk, honestWhy);
            Assert.InRange(MempoolEvictionUtility.CalculateTransactionSize(honest), 1, MempoolEvictionUtility.MaxValidatorLifecycleBytes / 2);
            await Relay(honest);
            Assert.True(IsPooled(honest));
        }

        [Fact]
        public void ARegistrationPaddedPastTheCap_IsRefused_AnHonestOneIsTaken()
        {
            var v = Signers[0];
            Transaction Register(string pad)
            {
                var tx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, TransactionRating = TransactionRating.A,
                    Data = JsonConvert.SerializeObject(new
                    {
                        ValidatorAddress = v.Address, IPAddress = "203.113.254.254", FrostPublicKey = v.Pub,
                        BaseAddress = VerifiedXCore.Bitcoin.Services.ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(v.Pub),
                        RegistrationBlockHeight = 100, IsS3C = false, Signature = SignatureService.CreateSignature(v.Address, v.Key, v.Pub), Pad = pad,
                    }),
                };
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
                return tx;
            }

            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(Register(new string('1', 29_000)), TransactionData.GetPool(), out var why));
            Assert.Contains("at most", why);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Register(""), TransactionData.GetPool(), out var honestWhy), honestWhy);
        }

        /// <summary>
        /// Fills the pool to within 300 bytes of its size cap with three relayed heartbeats and free heartbeats from other
        /// validators (pooled before the per-validator rule, or each at the cap from its own funded validator: either way
        /// they are rated A and pay nothing).
        /// </summary>
        private async Task FillWithFreeHeartbeats()
        {
            foreach (var v in Signers.Take(3))
                await Relay(Heartbeat(v));
            Assert.Equal(3, TransactionData.GetPool().Count());

            var pool = TransactionData.GetPool();
            // Each row's text is over a megabyte, so LiteDB writes and reads it through a buffer of its own size. Its shared
            // buffer pool serves texts up to 1 MB, and once more of one size class are out at a time than the pool keeps, it
            // keeps buffers of the size first asked for and later lends one to a longer text, whose write then throws: a row
            // of that size class could be left unwritten, depending on what earlier tests in the process wrote.
            const int Rows = 40;
            var remaining = Globals.MaxMempoolSizeBytes - MempoolEvictionUtility.GetMempoolStats().sizeBytes - 300;
            for (var i = 0; i < Rows; i++)
            {
                var row = new Transaction
                {
                    Hash = $"free-{i}-{Guid.NewGuid():N}", FromAddress = $"xFree{i}", ToAddress = $"xFree{i}", Amount = 0M, Fee = 0M,
                    Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
                    TransactionRating = TransactionRating.A, Signature = "x", Data = "",
                };
                pool.InsertSafe(row); // measured with the row id the insert gives it, as the pool measures it
                var share = remaining / (Rows - i);
                row.Data = new string('d', (int)(share - MempoolEvictionUtility.CalculateTransactionSize(row)));
                remaining -= MempoolEvictionUtility.CalculateTransactionSize(row);
                Assert.True(pool.UpdateSafe(row), $"free row {i} was not written");
            }
            TestStores.WaitForThePoolsWrites();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            long Remaining() => Globals.MaxMempoolSizeBytes - MempoolEvictionUtility.GetMempoolStats().sizeBytes;
            Assert.InRange(Remaining(), 0, 300);

            // A free heartbeat does not displace another.
            var late = Heartbeat(Signers[3]);
            await Relay(late);
            Assert.False(IsPooled(late));
        }

        private async Task AssertFullPoolTakesTransfer(decimal amount, TransactionRating rating)
        {
            var transfer = Transfer(amount);
            Assert.Equal(rating, await TransactionRatingService.GetTransactionRating(transfer));
            await Relay(transfer);
            Assert.True(IsPooled(transfer), $"the fee-paying transfer rated {rating} was refused by a pool full of free heartbeats");
            Assert.True(MempoolEvictionUtility.GetMempoolStats().sizeBytes <= Globals.MaxMempoolSizeBytes);
        }

        [Fact]
        public async Task APoolFullOfFreeHeartbeats_TakesAFeePayingTransfer_ButNotAnotherFreeHeartbeat()
        {
            await Start();
            await FillWithFreeHeartbeats();
            // A transfer paying its fee, rated as the heartbeats are, is taken: free heartbeats make room for it.
            await AssertFullPoolTakesTransfer(0.1M, TransactionRating.A);
        }

        /// <summary>
        /// A transfer under 0.1 VFX is rated below the free heartbeats; paying its fee, it still makes room among them.
        /// </summary>
        [Theory]
        [InlineData(0.05, TransactionRating.B)]
        [InlineData(0.0005, TransactionRating.D)]
        public async Task APoolFullOfFreeHeartbeats_TakesAFeePayingTransferRatedBelowThem(double amount, TransactionRating rating)
        {
            await Start();
            await FillWithFreeHeartbeats();
            await AssertFullPoolTakesTransfer((decimal)amount, rating);
        }
    }
}
