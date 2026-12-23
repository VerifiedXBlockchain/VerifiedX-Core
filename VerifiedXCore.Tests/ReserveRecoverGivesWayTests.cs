using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block carries a reserve's Recover() as the reserve's only transaction. A valid Recover() entering a pool takes the
    /// place of its reserve's other waiting transactions, instead of being refused beside them; a producer takes it ahead of
    /// them; and the wallet's report of it is in ReserveRecoverWalletAnswerTests. Block validity is unchanged.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ReserveRecoverGivesWayTests : IDisposable
    {
        private const long Gate = 1000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorGate;
        private readonly (PrivateKey Key, string Pub) _vault;
        private readonly string _reserve;
        private readonly (PrivateKey Key, string Pub) _recovery;
        private readonly string _recoveryAddress;
        private readonly (PrivateKey Key, string Pub) _other;
        private readonly string _otherAddress;

        public ReserveRecoverGivesWayTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"recover_gives_way_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorGate = Globals.ReserveRecoverRulesHeight;
            Globals.ReserveRecoverRulesHeight = Gate;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Gate + 1 };
            MempoolEvictionUtility.InvalidateAdmissionStats();

            do
            {
                _vault = NewKey();
                _reserve = ReserveAccount.GetHumanAddress(_vault.Pub);
            } while (!_reserve.StartsWith("xRBX", StringComparison.Ordinal));
            _recovery = NewKey();
            _recoveryAddress = AccountData.GetHumanAddress(_recovery.Pub);
            _other = NewKey();
            _otherAddress = AccountData.GetHumanAddress(_other.Pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _reserve, Balance = 1000M, Nonce = 0, RecoveryAccount = _recoveryAddress });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _otherAddress, Balance = 1000M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.LastBlock = _priorLastBlock;
            Globals.ReserveRecoverRulesHeight = _priorGate;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            return (key, "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
        }

        private static Transaction Sign(Transaction tx, (PrivateKey Key, string Pub) signer)
        {
            tx.Timestamp = TimeUtil.GetTime();
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        /// <summary>A Recover() as the wallet builds it, signed by the reserve's key and its recovery key.</summary>
        private Transaction Recover(long nonce, (PrivateKey Key, string Pub)? recoveryKey = null)
        {
            var sigTime = TimeUtil.GetTime();
            var key = recoveryKey ?? _recovery;
            var sig = SignatureService.CreateSignature($"{sigTime}{_recoveryAddress}", key.Key, key.Pub);
            return Sign(new Transaction
            {
                FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = sig, SignatureTime = sigTime }),
            }, _vault);
        }

        private Transaction ReserveSend(long nonce, decimal amount = 0.0001M) => Sign(new Transaction
        {
            FromAddress = _reserve, ToAddress = _otherAddress, Amount = amount, Nonce = nonce, TransactionType = TransactionType.TX,
            UnlockTime = TimeUtil.GetReserveTime(),
        }, _vault);

        private Transaction OtherSend(long nonce) => Sign(new Transaction
        {
            FromAddress = _otherAddress, ToAddress = _reserve, Amount = 1M, Nonce = nonce, TransactionType = TransactionType.TX,
        }, _other);

        private static int _peer;

        /// <summary>A transaction relayed to this node by a peer, through the hub method peers call (P2PServer.SendTxToMempool).</summary>
        private static async Task<bool> PeerTakes(Transaction tx)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            var n = ++_peer;
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse($"172.29.{n / 250}.{n % 250 + 1}"));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            var answer = await new P2PServer { Context = context.Object }.SendTxToMempool(tx);
            return answer is "ATMP" or "AIMP";
        }

        private static void Waiting(params Transaction[] txs)
        {
            foreach (var tx in txs)
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));
        }

        private static string[] Pooled() => TransactionData.GetPool().FindAll().Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal).ToArray();

        private static string[] Sorted(params Transaction[] txs) => txs.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal).ToArray();

        [Fact]
        public async Task AValidRecover_IsTakenBesideItsReservesWaitingSends_AndTakesTheirPlace()
        {
            var send = ReserveSend(0);
            var callBackOrSecondSend = ReserveSend(1, 0.0002M);
            var other = OtherSend(0);
            Waiting(send, callBackOrSecondSend, other);

            var recover = Recover(2);
            Assert.True(await PeerTakes(recover));

            Assert.Equal(Sorted(recover, other), Pooled());
        }

        [Fact]
        public async Task OnceARecoverWaits_ANewSendOfItsReserve_IsRefused()
        {
            var recover = Recover(0);
            Assert.True(await PeerTakes(recover));

            Assert.True(await TransactionData.DoubleSpendReplayCheck(ReserveSend(1)));
            Assert.Equal(Sorted(recover), Pooled());
        }

        [Fact]
        public async Task ASendCheckedBeforeItsReservesRecoverCameIn_IsNotLetInBesideIt()
        {
            var send = ReserveSend(0);
            Assert.False(await TransactionData.DoubleSpendReplayCheck(send)); // checked while no Recover() waits

            var recover = Recover(1);
            Assert.True(await PeerTakes(recover));                             // the Recover() comes in meanwhile

            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(send, TransactionData.GetPool(), out var reason));
            Assert.Contains("Recover()", reason);
            Assert.Equal(Sorted(recover), Pooled());
        }

        private Transaction CallBack(string ofHash, int padding = 0) => Sign(new Transaction
        {
            FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
            Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = ofHash, Pad = new string('p', padding) }),
        }, _vault);

        [Fact]
        public async Task AWaitingCallBackOfTheReserve_StaysBesideItsRecover_AndTheBlockTakesTheRecover()
        {
            var callBack = CallBack(new string('a', 64));
            Waiting(callBack);

            var recover = Recover(1);
            Assert.True(await PeerTakes(recover));

            Assert.Equal(Sorted(callBack, recover), Pooled());
            var chosen = TransactionData.ClosingPasses(new List<Transaction> { callBack, recover });
            Assert.Equal(new[] { recover.Hash }, chosen.Select(x => x.Hash).ToArray());
        }

        [Fact]
        public void TheRecoverCheckUnderTheAdmissionLock_ReadsNoWaitingTransaction()
        {
            for (var i = 0; i < 200; i++)
                Assert.True(TransactionData.GetPool().InsertSafe(CallBack(i.ToString("x64"), padding: 20_000)) != null);
            var other = OtherSend(0);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(other, TransactionData.GetPool())); // the pool is read once, at its first admission

            var cheap = ReserveSend(0);
            cheap.Fee = 0.0000001M;
            cheap.Build();
            cheap.Signature = SignatureService.CreateSignature(cheap.Hash, _vault.Key, _vault.Pub);
            var before = MempoolEvictionUtility.RecoverCheckLookups;
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(cheap, TransactionData.GetPool(), out var why));
            Assert.Contains("fee", why, StringComparison.OrdinalIgnoreCase);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(ReserveSend(1), TransactionData.GetPool()));
            Assert.Equal(before, MempoolEvictionUtility.RecoverCheckLookups);

            var recover = Recover(2);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(recover, TransactionData.GetPool()));
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(ReserveSend(3, 0.0003M), TransactionData.GetPool()));
            Assert.Equal(before + 1, MempoolEvictionUtility.RecoverCheckLookups);
        }

        [Fact]
        public async Task ASecondRecoverOfAReserve_IsRefusedBesideTheFirst_WhichStays()
        {
            var first = Recover(0);
            Assert.True(await PeerTakes(first));
            await Task.Delay(1100); // another signature time, so another transaction

            var second = Recover(1);
            Assert.NotEqual(first.Hash, second.Hash);
            Assert.False(await PeerTakes(second));
            Assert.Equal(Sorted(first), Pooled());
        }

        [Fact]
        public async Task ARecoverWithoutItsRecoveryKey_ReplacesNothing()
        {
            var send = ReserveSend(0);
            Waiting(send);

            Assert.False(await PeerTakes(Recover(1, recoveryKey: NewKey())));

            Assert.Equal(Sorted(send), Pooled());
        }

        [Fact]
        public async Task AReservesOrdinarySends_StillWaitSideBySide()
        {
            var first = ReserveSend(0);
            Waiting(first);
            var second = ReserveSend(1, 0.0002M);

            Assert.False(await TransactionData.DoubleSpendReplayCheck(second));
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(second, TransactionData.GetPool()));

            Assert.Equal(Sorted(first, second), Pooled());
        }

        [Fact]
        public async Task ThisNodesOwnRecover_TakesThePlaceOfItsReservesWaitingSend()
        {
            var send = ReserveSend(0);
            var other = OtherSend(0);
            Waiting(send, other);

            var recover = Recover(1);
            Assert.True(await TransactionData.AddToPool(recover));

            Assert.Equal(Sorted(recover, other), Pooled());
        }

        [Fact]
        public void AProposal_TakesTheRecover_AndLeavesItsReservesOtherTransactionsForLater()
        {
            var send = ReserveSend(0);
            var recover = Recover(1);
            var other = OtherSend(0);

            var chosen = TransactionData.ClosingPasses(new List<Transaction> { send, recover, other });

            Assert.Equal(Sorted(recover, other), chosen.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal).ToArray());
        }

        [Fact]
        public void ABlock_StillCarriesARecoverAsItsReservesOnlyTransaction()
        {
            var send = ReserveSend(0);
            var recover = Recover(1);
            foreach (var order in new[] { new[] { send, recover }, new[] { recover, send } })
            {
                var state = new SameBlockDebitGuard.State { BlockHeight = Gate + 2 };
                Assert.True(order.Select(tx => SameBlockDebitGuard.TryRegister(tx, state).Ok).Any(ok => !ok));
            }
        }
    }
}
