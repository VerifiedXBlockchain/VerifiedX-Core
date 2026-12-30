using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A pool that contract calls have filled still takes payments, withdrawal requests, exits to Bitcoin and their completions from a
    /// peer, whatever their rating, and keeps them while more calls come in; and a pool filled with payments still takes the others.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static int _fullPoolPeer;

        private static async Task<bool> APeerSends(VfxTx tx)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            var n = ++_fullPoolPeer;
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse($"172.30.{n / 250}.{n % 250 + 1}"));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            await new P2PServer { Context = context.Object }.SendTxToMempool(tx);
            return InPool(tx);
        }

        private static bool InPool(VfxTx tx) => TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash) != null;

        /// <summary>A payment from an address of its own that holds 100 VFX.</summary>
        private static async Task<VfxTx> Payment(decimal amount, TransactionRating rated)
        {
            var from = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = from.Address, Balance = 100M, Nonce = 0 });
            var tx = new VfxTx { Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = NewKey().Address, Amount = amount.ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            Assert.Equal(rated, await TransactionRatingService.GetTransactionRating(tx));
            return tx;
        }

        private static VfxTx Filler(TransactionType type, string from, int dataChars = 2) => new()
        {
            Hash = $"filler-{Guid.NewGuid():N}", FromAddress = from, ToAddress = "xFilled", Amount = 0M, Fee = 1M, Timestamp = TimeUtil.GetTime(),
            TransactionType = type, TransactionRating = TransactionRating.A, Signature = "x", Data = new string('d', dataChars),
        };

        /// <summary>
        /// Fills what is left of the pool with transactions rated A, each from a sender of its own: small ones up to its last place, or
        /// ones of 29 KB, and a last one that leaves less room than any transaction needs.
        /// </summary>
        private static void FillThePool(TransactionType type, bool byBytes = false)
        {
            var filling = Guid.NewGuid().ToString("N")[..8];
            (int Places, long Bytes) Left()
            {
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var (count, bytes) = MempoolEvictionUtility.GetAdmissionStats();
                return (Globals.MaxMempoolEntries - count, Globals.MaxMempoolSizeBytes - bytes);
            }
            void Fill(int rows, int dataChars) =>
                TransactionData.GetPool().InsertBulk(Enumerable.Range(0, rows).Select(i => Filler(type, $"x{filling}{dataChars}{i}", dataChars)));
            if (!byBytes)
            {
                if (Left().Places is > 0 and var places) Fill(places, 2);
                Assert.Equal(0, Left().Places);
                return;
            }
            const int Other = 500; // no less than the rest of such a row takes
            if (Left().Bytes / (29_000 + Other) is > 0 and var large) Fill((int)large, 29_000);
            while (Left().Bytes is > Other and var bytes) Fill(1, (int)Math.Min(29_000, bytes - Other));
            Assert.InRange(Left().Bytes, 0, Other);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APoolFullOfContractCalls_TakesAPeersPaymentsWithdrawalsAndExits_AndKeepsThem(bool byBytes)
        {
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                var older = await CreateVault(H1 - 50);
                await Start();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var (olderLock, lockId) = (await Lock(older.Uid, 0.002M), await Lock(vault.Uid, 0.004M));
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => !vfxExit
                    ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = Burner }, "")
                    : (false, null, "No matching burn event emitted by the bridge contract");
                var paid = NewBurn();
                await Mine(Exit(paid, BtcDest, (olderLock, older.Uid, 0.002M)));

                // A call that finds no room among as many of its kind, its sender having as much waiting as any other, and a payment right after it.
                FillThePool(TransactionType.VBTC_V2_TRANSFER, byBytes);
                var call = Transfer(vault.Uid, 0.0001M);
                if (!byBytes) Assert.False(await APeerSends(call)); // by bytes it is smaller than what the others have waiting, and gets in
                Assert.True(await APeerSends(await Payment(0.2M, TransactionRating.A)));
                var kept = new List<VfxTx>();
                foreach (var tx in new[]
                {
                    await Payment(0.1M, TransactionRating.A), await Payment(0.05M, TransactionRating.B), await Payment(0.005M, TransactionRating.C), await Payment(0.0005M, TransactionRating.D),
                    Request(vault.Uid, 0.001M), Exit(NewBurn(), BtcDest, (lockId, vault.Uid, 0.004M)), ExitComplete(paid, new string('b', 64)),
                })
                {
                    FillThePool(TransactionType.SC_TX, byBytes);
                    var held = MempoolEvictionUtility.GetAdmissionStats();
                    Assert.False(MempoolEvictionUtility.CanAddToMempool(tx, held.count, held.sizeBytes).canAdd);
                    Assert.True(await APeerSends(tx), $"a pool full of contract calls refused the {tx.TransactionType} of {tx.Amount} VFX");
                    kept.Add(tx);
                }

                // More calls from other senders, enough to find the pool full several times over.
                for (var i = 0; i < (byBytes ? 400 : 1_500); i++)
                    MempoolEvictionUtility.TryAdmitAndInsert(Filler(TransactionType.SC_TX, $"xLater{i}", byBytes ? 29_000 : 2), TransactionData.GetPool());
                Assert.All(kept, tx => Assert.True(InPool(tx), $"the {tx.TransactionType} of {tx.Amount} VFX was thrown out for contract calls"));
                var (places, bytes) = MempoolEvictionUtility.GetMempoolStats();
                Assert.True(places <= Globals.MaxMempoolEntries && bytes <= Globals.MaxMempoolSizeBytes);
            }
            finally
            {
                BaseBridgeService.BurnEventsForTests = priorEvents;
                TransactionData.GetPool().DeleteAllSafe();
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>The payment's own part is no privilege: payments that filled an empty pool give back what they have above it.</summary>
        [Fact]
        public async Task APoolFullOfPayments_TakesAPeersContractCallAndWithdrawalRequest()
        {
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                foreach (var tx in new[] { Transfer(vault.Uid, 0.0001M), Request(vault.Uid, 0.001M, feeRate: 11) })
                {
                    FillThePool(TransactionType.TX);
                    Assert.True(await APeerSends(tx), $"a pool full of payments refused the {tx.TransactionType}");
                }
                Assert.True(TransactionData.GetPool().Count(x => x.TransactionType == TransactionType.TX) >= Globals.MaxMempoolEntries / 2);
            }
            finally
            {
                TransactionData.GetPool().DeleteAllSafe();
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }
    }
}
