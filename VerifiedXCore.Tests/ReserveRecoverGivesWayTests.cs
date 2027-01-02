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
    public partial class ReserveRecoverGivesWayTests : IDisposable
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

        private static Transaction Sign(Transaction tx, (PrivateKey Key, string Pub) signer, long? timestamp = null)
        {
            tx.Timestamp = timestamp ?? TimeUtil.GetTime();
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        /// <summary>A Recover() as the wallet builds it, signed by the reserve's key and its recovery key.</summary>
        private Transaction Recover(long nonce, (PrivateKey Key, string Pub)? recoveryKey = null, long? signedAt = null, long? timestamp = null)
        {
            var sigTime = signedAt ?? TimeUtil.GetTime();
            var key = recoveryKey ?? _recovery;
            var sig = SignatureService.CreateSignature($"{sigTime}{_recoveryAddress}", key.Key, key.Pub);
            return Sign(new Transaction
            {
                FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = sig, SignatureTime = sigTime }),
            }, _vault, timestamp);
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
        public async Task SenderRoom_AFullReserveCanStillRecover()
        {
            var pool = TransactionData.GetPool();
            var sends = Enumerable.Range(0, 150).Select(i => ReserveSend(i)).ToList();
            Assert.Equal(150, pool.InsertBulk(sends));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var next = ReserveSend(150);
            Assert.Contains("150", SenderWaitingLimit.Refusal(next, pool));
            Assert.False(await PeerTakes(next));
            var recover = Recover(151);
            Assert.True(await PeerTakes(recover));
            Assert.Equal(Sorted(recover), Pooled());
            Assert.Contains(await TransactionData.ProcessTxPool(), tx => tx.Hash == recover.Hash);
        }

        /// <summary>Other reserves' callbacks, eight of each, have every place of the pool: they end at a deadline too, and make room for an owner's Recover().</summary>
        [Fact]
        public async Task ARecover_IsTakenByAPoolFullOfOtherReservesCallbacks_AndStays()
        {
            var pool = TransactionData.GetPool();
            static Transaction CallBackOf(string reserve, int i) => new()
            {
                Hash = $"callback-{i}", FromAddress = reserve, ToAddress = "Reserve_Base", Amount = 0M, Fee = 1M, Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = $"payment-{i}" }), TransactionRating = TransactionRating.A, Signature = "x",
            };
            pool.InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries).Select(i => CallBackOf($"xRBX{i / 8}", i)));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var recover = Recover(0);
            Assert.True(await PeerTakes(recover));

            for (var i = 0; i < 1_200; i++)
                MempoolEvictionUtility.TryAdmitAndInsert(CallBackOf($"xRBXlater{i}", Globals.MaxMempoolEntries + i), pool);
            Assert.NotNull(pool.FindOne(x => x.Hash == recover.Hash));
        }

        /// <summary>
        /// A CallBack() that names no payment, valid in a block though it calls nothing back, is not taken: one of each of many
        /// addresses would fill the part of the pool that recoveries and withdrawals wait in.
        /// </summary>
        [Theory]
        [InlineData("")]
        [InlineData(null)]
        public async Task ACallBackThatNamesNoPayment_IsTakenByNoRouteIntoThePool(string? payment)
        {
            var callBack = CallBack(payment!);
            Assert.True((await TransactionValidatorService.VerifyTX(callBack)).Item1);
            Assert.False(await PeerTakes(callBack));
            Assert.False(await TransactionData.AddToPool(callBack));
            var body = JsonConvert.SerializeObject(callBack).Replace(JsonConvert.ToString(callBack.Data), callBack.Data);
            Assert.Contains("names the payment it calls back", await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(body));
            Assert.Empty(Pooled());
        }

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

        /// <summary>The route that submits a transaction signed elsewhere answers as peers do: what its reserve's waiting sends spend is not added to a Recover().</summary>
        [Fact]
        public async Task ARecoverSubmittedRaw_BesideSendsThatNoLongerFitTogether_IsSent_AndTakesTheirPlace()
        {
            Waiting(ReserveSend(0, 600M), ReserveSend(1, 300M));
            var accounts = StateData.GetAccountStateTrei();
            var reserve = accounts.FindOne(x => x.Key == _reserve);
            reserve.Balance = 700M;
            accounts.UpdateSafe(reserve);
            Assert.True(await TransactionData.DoubleSpendReplayCheck(ReserveSend(2)));
            var recover = Recover(2);
            Assert.False(await TransactionData.DoubleSpendReplayCheck(recover));

            // As a wallet submits it: Data as the JSON value it is.
            var body = JsonConvert.SerializeObject(recover).Replace(JsonConvert.ToString(recover.Data), recover.Data);
            using var peers = new PeersTakeEverySend();
            var answer = await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(body);

            Assert.Contains("\"Result\":\"Success\"", answer);
            Assert.Equal(Sorted(recover), Pooled());
        }

        /// <summary>
        /// A raw Recover() no peer took is answered as the wallet's own is: not as sent, with its hash, and it waits. Peers that said nothing
        /// may have it: then it is not known whether it reached one. Submitted again once a peer takes it, it is answered as sent.
        /// </summary>
        [Theory]
        [InlineData(2, 0, "was not sent")]
        [InlineData(1, 1, "It is not known whether")]
        public async Task ARecoverSubmittedRaw_ThatNoPeerTakes_IsAnsweredAsTheWalletsOwnIs(int refused, int silent, string says)
        {
            var recover = Recover(0);
            var body = JsonConvert.SerializeObject(recover).Replace(JsonConvert.ToString(recover.Data), recover.Data);
            using var peers = new PeersTakeEverySend(); // and puts back what was asked before
            TransactionData.HearPeers = _ => Task.FromResult(new VerifiedXCore.P2P.P2PClient.RelayAnswers(0, refused, silent));

            var answer = Newtonsoft.Json.Linq.JObject.Parse(await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(body));

            Assert.Equal(("Fail", recover.Hash), ((string)answer["Result"]!, (string)answer["Hash"]!));
            Assert.Contains(says, (string)answer["Message"]!);
            Assert.Equal(Sorted(recover), Pooled());

            TransactionData.HearPeers = _ => Task.FromResult(new VerifiedXCore.P2P.P2PClient.RelayAnswers(1, 0, 0));
            Assert.Contains("\"Result\":\"Success\"", await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(body));
            Assert.Equal(Sorted(recover), Pooled());
        }

        /// <summary>It is in the pool and goes out: a read of the pool that fails right after the insert does not make the answer "not sent", nor a peer's.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARecoverThatWaits_IsAnsweredAsSent_WhenThePoolCanNotBeReadRightAfterItsInsert(bool raw)
        {
            var recover = Recover(0);
            using var peers = new PeersTakeEverySend();
            MempoolEvictionUtility.BeforeGivingWayForTests = () => throw new IOException("the pool can not be read");
            try
            {
                if (raw)
                    Assert.Contains("\"Result\":\"Success\"", await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(
                        JsonConvert.SerializeObject(recover).Replace(JsonConvert.ToString(recover.Data), recover.Data)));
                else
                    Assert.True(await PeerTakes(recover));
            }
            finally { MempoolEvictionUtility.BeforeGivingWayForTests = null; }

            Assert.Equal(Sorted(recover), Pooled());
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

        private Transaction CallBack(string ofHash, int nonce = 0, int padding = 0) => Sign(new Transaction
        {
            FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
            Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = ofHash })[..^1] + new string(' ', padding) + "}",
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

        /// <summary>Nor does it matter which of the two comes first, by whatever way: a CallBack() refused while a Recover() waits would be missing once that has lapsed, and a producer would leave it out.</summary>
        [Theory]
        [InlineData("a peer sent it")]
        [InlineData("submitted signed")]
        [InlineData("this node's own")]
        public async Task ACallBackThatComesAfterItsReservesRecover_WaitsBesideIt(string way)
        {
            var recover = Recover(1);
            Assert.True(await PeerTakes(recover));
            var callBack = CallBack(PendingPayment('a'));
            Assert.True(way switch
            {
                "a peer sent it" => await PeerTakes(callBack),
                "submitted signed" => (await TransactionData.AdmitSubmitted(callBack, async () => await TransactionValidatorService.VerifyTX(callBack) is (false, var refused) ? refused : null)).Added,
                _ => await TransactionData.AddToPool(callBack),
            });
            Assert.Equal(Sorted(callBack, recover), Pooled());
            Assert.Equal(new[] { recover.Hash }, TransactionData.ClosingPasses(TransactionData.GetPool().FindAll().ToList()).Select(x => x.Hash).ToArray());
            Assert.False(await PeerTakes(ReserveSend(2)));                                         // nothing else of the reserve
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
            var pool = TransactionData.GetPool();
            lock (MempoolEvictionUtility.AdmitLock)
                Assert.Null(MempoolEvictionUtility.WaitingRecoverRefusal(cheap, pool));
            Assert.Equal(before, MempoolEvictionUtility.RecoverCheckLookups);
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(cheap, pool, out var full));
            Assert.Contains("150", full);

            // Keep the same large callbacks, leaving room to reach fee and recovery checks at admission.
            foreach (var row in pool.Find(x => x.FromAddress == _reserve).Skip(30).ToList())
            {
                Assert.True(pool.Delete(row.Id));
                MempoolEvictionUtility.NoteRemoved(row);
            }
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
        public async Task ACopyOfAWaitingRecoverSignedAtTheSameTime_IsRefused_AndTheFirstStays()
        {
            var signedAt = TimeUtil.GetTime();
            var first = Recover(0, signedAt: signedAt);
            Assert.True(await PeerTakes(first));

            var copy = Recover(1, signedAt: signedAt, timestamp: TimeUtil.GetTime() - 5);
            Assert.NotEqual(first.Hash, copy.Hash);
            Assert.False(await PeerTakes(copy));
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(copy, TransactionData.GetPool())); // and under the lock
            Assert.Equal(Sorted(first), Pooled());
        }

        [Fact]
        public async Task AWaitingRecoverPastItsTime_GivesWayToTheOwnersNewOne()
        {
            // A signature can expire while the transaction is already waiting.
            var dead = Recover(0, signedAt: TimeUtil.GetTime() - 597);
            Waiting(dead);
            await Task.Delay(4_000);

            var fresh = Recover(1);
            Assert.True(await PeerTakes(fresh));

            Assert.Equal(Sorted(fresh), Pooled());
        }

        /// <summary>No block takes a Recover() signed more than ten minutes ago: its reserve's next transaction is taken beside it, by a peer and on the raw route.</summary>
        [Theory]
        [InlineData(597, true)]
        [InlineData(500, false)]
        public async Task AWaitingRecoverPastItsTime_KeepsNoOtherTransactionOfItsReserveOut(int signedSecondsAgo, bool taken)
        {
            var recover = Recover(0, signedAt: TimeUtil.GetTime() - signedSecondsAgo);
            Waiting(recover);
            await Task.Delay(4_000); // only the first signature has expired
            var (atAPeer, raw) = (ReserveSend(1), ReserveSend(2, 0.0002M));

            Assert.Equal(taken, await PeerTakes(atAPeer));
            var answer = await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(JsonConvert.SerializeObject(raw));

            Assert.Contains(taken ? "\"Result\":\"Success\"" : "\"Result\":\"Fail\"", answer);
            Assert.Equal(taken ? Sorted(recover, atAPeer, raw) : Sorted(recover), Pooled());
        }

        [Fact]
        public async Task AWaitingRecoverSignedEarlier_GivesWayToANewerOne_AndAnEarlierOneDoesNotDisplaceANewer()
        {
            var earlier = Recover(0, signedAt: TimeUtil.GetTime() - 120);
            var newer = Recover(1, signedAt: TimeUtil.GetTime() - 60);
            Waiting(earlier);

            Assert.True(await PeerTakes(newer));
            Assert.Equal(Sorted(newer), Pooled());

            Assert.False(await PeerTakes(earlier));
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(earlier, TransactionData.GetPool(), out var why));
            Assert.Contains("Recover()", why);
            Assert.Equal(Sorted(newer), Pooled());
        }

        /// <summary>The time a waiting Recover() is ranked by is read as VerifyTX reads it, a number or a text of one; Data that gives no time gives none here, and nothing throws.</summary>
        [Theory]
        [InlineData("{\"SignatureTime\":1766000000}", 1766000000L)]
        [InlineData("{\"SignatureTime\":\"1766000000\"}", 1766000000L)]
        [InlineData("{\"SignatureTime\":\"2026-12-17T20:53:20+01:00\"}", null)] // date-shaped text stays text, in every time zone
        [InlineData("{\"SignatureTime\":\"soon\"}", null)]
        [InlineData("{\"SignatureTime\":[1766000000]}", null)]
        [InlineData("{\"SignatureTime\":99999999999999999999}", null)]
        [InlineData("{\"SignatureTime\":null}", null)]
        [InlineData("{\"Function\":\"Recover()\"}", null)]
        [InlineData("[1766000000]", null)]
        [InlineData("not JSON", null)]
        [InlineData("", null)]
        public void ARecoversSigningTime_IsReadAsVerifyTxReadsIt(string data, long? time) =>
            Assert.Equal(time, SameBlockDebitGuard.RecoverSignatureTime(new Transaction { TransactionType = TransactionType.RESERVE, Data = data }));

        [Theory]
        [InlineData(120)] // signed earlier, still valid
        [InlineData(700)] // past its time
        public void InAFullPoolOfProtectedEntries_ANewerRecover_TakesTheWaitingOnesPlace(int waitingSignedSecondsAgo)
        {
            var pool = TransactionData.GetPool();
            var waiting = Recover(0, signedAt: TimeUtil.GetTime() - waitingSignedSecondsAgo, timestamp: 100);
            waiting.TransactionRating = TransactionRating.A;
            pool.InsertBulk(new[] { waiting });
            // The rest of the pool: other reserves' CallBack()s, each its reserve's only one, so none may be displaced.
            pool.InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries - 1).Select(i => new Transaction
            {
                Hash = $"fill{i}", FromAddress = $"xRBXfiller{i}", ToAddress = "Reserve_Base",
                Amount = 0M, Fee = 1M, Timestamp = 200 + i, TransactionType = TransactionType.RESERVE, TransactionRating = TransactionRating.A,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = $"p{i}" }),
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();

            var newer = Recover(1);
            newer.TransactionRating = TransactionRating.A;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(newer, pool, out var why), why);

            var (waitingHash, newerHash) = (waiting.Hash, newer.Hash);
            Assert.Null(pool.FindOne(x => x.Hash == waitingHash));
            Assert.NotNull(pool.FindOne(x => x.Hash == newerHash));
            Assert.Equal(Globals.MaxMempoolEntries, pool.Count());
        }

        [Fact]
        public void InAFullPool_AReservesRecover_IsKeptAheadOfItsOwnEarlierCallBacks()
        {
            var pool = TransactionData.GetPool();
            var callBacks = Enumerable.Range(0, 8).Select(i =>
            {
                var c = CallBack(i.ToString("x64"));
                c.Timestamp = 1 + i;
                c.TransactionRating = TransactionRating.A;
                return c;
            }).ToList();
            var recover = Recover(9, timestamp: 100);
            recover.TransactionRating = TransactionRating.A;
            pool.InsertBulk(callBacks.Append(recover));
            // The rest of the pool: other reserves' CallBack()s, no reserve with more than this one.
            var filler = Globals.MaxMempoolEntries - callBacks.Count - 1;
            pool.InsertBulk(Enumerable.Range(0, filler).Select(i => new Transaction
            {
                Hash = $"fill{i}", FromAddress = $"xRBXfiller{i / 8}", ToAddress = "Reserve_Base",
                Amount = 0M, Fee = 1M, Timestamp = 200 + i, TransactionType = TransactionType.RESERVE, TransactionRating = TransactionRating.A,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = $"p{i}" }),
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();

            var another = new Transaction
            {
                Hash = "another", FromAddress = "xRBXanother", ToAddress = "Reserve_Base", Amount = 0M, Fee = 1M, Timestamp = 300_000,
                TransactionType = TransactionType.RESERVE, TransactionRating = TransactionRating.A,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "pending" }),
            };
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(another, pool, out var why), why);

            Assert.Equal(Globals.MaxMempoolEntries, pool.Count());
            Assert.NotNull(pool.FindOne(x => x.Hash == recover.Hash));
            Assert.All(callBacks.Take(7), c => Assert.NotNull(pool.FindOne(x => x.Hash == c.Hash))); // one of those that have eight lost its latest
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
