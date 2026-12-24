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
    /// A producer's block is not left empty by pool transactions that fail when it checks them: the room they held in its
    /// 1 MB cut is filled from the rest of the pool (TransactionData.ProcessTxPool, MempoolSizeUtility.Refill). A reserve's
    /// Recover() enters a pool only with time left for the next blocks to take it, the pool's upkeep removes one past its
    /// time, and the proposal's closing passes cannot drop a Recover() for what another transaction of its reserve carries.
    /// All node-local: block validity is unchanged.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ReserveRecoverBlockRoomTests : IDisposable
    {
        private const long Gate = 1000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly (long Recover, long TypeDefined) _priorHeights;
        private readonly Reserve _owner;
        private readonly (PrivateKey Key, string Pub) _other;
        private readonly string _otherAddress;

        private sealed record Reserve((PrivateKey Key, string Pub) Vault, string Address, (PrivateKey Key, string Pub) Recovery, string RecoveryAddress);

        public ReserveRecoverBlockRoomTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"recover_block_room_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorHeights = (Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight);
            Globals.ReserveRecoverRulesHeight = Gate;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Gate + 1 };
            MempoolEvictionUtility.InvalidateAdmissionStats();

            _owner = NewReserve();
            _other = NewKey();
            _otherAddress = AccountData.GetHumanAddress(_other.Pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _otherAddress, Balance = 1000M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.LastBlock = _priorLastBlock;
            (Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight) = _priorHeights;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            return (key, "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
        }

        private static Reserve NewReserve()
        {
            (PrivateKey Key, string Pub) vault;
            string address;
            do
            {
                vault = NewKey();
                address = ReserveAccount.GetHumanAddress(vault.Pub);
            } while (!address.StartsWith("xRBX", StringComparison.Ordinal));
            var recovery = NewKey();
            var recoveryAddress = AccountData.GetHumanAddress(recovery.Pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 1000M, Nonce = 0, RecoveryAccount = recoveryAddress });
            return new Reserve(vault, address, recovery, recoveryAddress);
        }

        private static Transaction Sign(Transaction tx, (PrivateKey Key, string Pub) signer, long? timestamp = null)
        {
            tx.Timestamp = timestamp ?? TimeUtil.GetTime();
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        /// <summary>A Recover() as the wallet builds it, its recovery signature made at <paramref name="signedAt"/>; <paramref name="padding"/> extra characters of Data.</summary>
        private static Transaction Recover(Reserve r, long nonce, long? signedAt = null, long? timestamp = null, int padding = 0)
        {
            var sigTime = signedAt ?? TimeUtil.GetTime();
            var sig = SignatureService.CreateSignature($"{sigTime}{r.RecoveryAddress}", r.Recovery.Key, r.Recovery.Pub);
            object data = padding == 0
                ? new { Function = "Recover()", r.RecoveryAddress, RecoverySigScript = sig, SignatureTime = sigTime }
                : new { Function = "Recover()", r.RecoveryAddress, RecoverySigScript = sig, SignatureTime = sigTime, Pad = new string('p', padding) };
            return Sign(new Transaction
            {
                FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(data),
            }, r.Vault, timestamp);
        }

        private Transaction OtherSend(long nonce) => Sign(new Transaction
        {
            FromAddress = _otherAddress, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = nonce, TransactionType = TransactionType.TX,
        }, _other);

        private static int _peer;

        /// <summary>A transaction relayed to this node by a peer, through the hub method peers call (P2PServer.SendTxToMempool).</summary>
        private static async Task<bool> PeerTakes(Transaction tx)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            var n = ++_peer;
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse($"172.30.{n / 250}.{n % 250 + 1}"));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            var answer = await new P2PServer { Context = context.Object }.SendTxToMempool(tx);
            return answer is "ATMP" or "AIMP";
        }

        /// <summary>Put in the pool as it stands, rated: a row the pool holds however it got there (an older node's admission, or one that aged in the pool).</summary>
        private static void Pooled(Transaction tx)
        {
            tx.TransactionRating = TransactionRating.A;
            Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));
        }

        private static bool InPool(Transaction tx) => TransactionData.GetPool().Exists(x => x.Hash == tx.Hash);

        /// <summary>Fills the pool past one block's cut (MempoolSizeUtility.PriorityLaneBytes) with others' waiting payments.</summary>
        private static void PoolOverOneCut()
        {
            var now = TimeUtil.GetTime();
            TransactionData.GetPool().InsertBulk(Enumerable.Range(0, 40).Select(i => new Transaction
            {
                Hash = $"fill{i:x60}", FromAddress = $"xFill{i}", ToAddress = "xSomeone", Amount = 1M, Fee = 0.0001M, Nonce = 0, Timestamp = now,
                TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A, Data = new string('d', 27_000), Signature = "s",
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Assert.True(MempoolEvictionUtility.GetAdmissionStats().sizeBytes > MempoolSizeUtility.PriorityLaneBytes);
        }

        /// <summary>
        /// Recover()s of other reserves past their time fill the producer's whole 1 MB cut, and sort ahead of the owner's
        /// (older timestamps, the same priority place). Checked, they fail and leave the pool; the room they held is filled
        /// from the rest, so the block carries the owner's valid Recover() and an ordinary payment.
        /// </summary>
        [Fact]
        public async Task CandidatesThatFailWhenChecked_GiveTheirRoomToTheRestOfThePool()
        {
            var now = TimeUtil.GetTime();
            var dead = new List<Transaction>();
            const int count = 40;
            for (var i = 0; i < count; i++)
            {
                // Sized so that together they leave less of the 1 MB than a Recover() takes.
                var r = NewReserve();
                Transaction Sized(int padding)
                {
                    var tx = Recover(r, 0, signedAt: now - 700, timestamp: now - 3000 + i, padding: padding);
                    tx.TransactionRating = TransactionRating.A;
                    tx.Id = LiteDB.ObjectId.NewObjectId();
                    return tx;
                }
                var row = Sized(1);
                var size = i < count - 1 ? (MempoolSizeUtility.PriorityLaneBytes - 100) / (count - 1) : 5_000; // the cut rounds to 1.00 MB: the last fills what that leaves over
                row = Sized(1 + (int)(size - MempoolSizeUtility.CandidateBytes(row)));
                Pooled(row);
                dead.Add(row);
            }
            Assert.InRange(TransactionData.GetPool().FindAll().Sum(MempoolSizeUtility.CandidateBytes) - MempoolSizeUtility.PriorityLaneBytes, 4_700, 5_000);
            var owners = Recover(_owner, 0);
            Assert.True(await PeerTakes(owners));
            var payment = OtherSend(0);
            Assert.True(await PeerTakes(payment));
            Assert.DoesNotContain(MempoolSizeUtility.SizeMempoolDown(TransactionData.GetPool().FindAll().ToList()), x => x.Hash == owners.Hash);

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { owners.Hash, payment.Hash }.OrderBy(h => h, StringComparer.Ordinal), chosen.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal));
            Assert.All(dead, tx => Assert.False(InPool(tx)));
        }

        [Fact]
        public async Task APoolThatFitsTheCut_IsTakenWhole_AsBefore()
        {
            var owners = Recover(_owner, 0);
            Assert.True(await PeerTakes(owners));
            var payments = Enumerable.Range(0, 5).Select(i => OtherSend(i)).ToList();
            foreach (var p in payments) Assert.True(await PeerTakes(p));

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(payments.Append(owners).Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal), chosen.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal));
        }

        [Fact]
        public void TheRefillTakesNoEvidence_NoSecondPriorityPlaceForASender_AndNothingOfferedBefore()
        {
            var now = TimeUtil.GetTime();
            Transaction Rated(Transaction tx) { tx.TransactionRating = TransactionRating.A; return tx; }
            var owners = Rated(Recover(_owner, 0, timestamp: now - 10));
            var second = Rated(Recover(_owner, 1, timestamp: now));   // the same sender's, later
            var payment = Rated(OtherSend(0));
            payment.Timestamp = now - 5;                               // ordinary, between the two
            // Evidence the lane would rank (rank 4) if a refill offered evidence at all.
            var evidence = new Transaction { FromAddress = "xEvidence", TransactionType = TransactionType.VALIDATOR_EVIDENCE, TransactionRating = TransactionRating.A, Hash = "e", Timestamp = 1 };

            var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { evidence, second, owners, payment });
            Assert.Equal(new[] { owners.Hash }, cut.Refill(1000, 1).Select(x => x.Hash)); // at most the rows asked for: the lane's first
            // The next refill, the block having kept the owner's first: no evidence, and no second priority place for the sender
            // (it would come first).
            Assert.Equal(new[] { payment.Hash, second.Hash }, cut.Refill(1000, 10, served: new HashSet<string> { _owner.Address }).Select(x => x.Hash));
            Assert.Empty(cut.Refill(0, 10)); // each is offered once

            // A sender whose priority place the block did not keep (its first failed) gets one in the refill.
            var again = new MempoolSizeUtility.BlockCut(new List<Transaction> { evidence, second, owners, payment });
            Assert.Equal(new[] { owners.Hash }, again.Refill(1000, 1).Select(x => x.Hash));
            Assert.Equal(new[] { second.Hash, payment.Hash }, again.Refill(1000, 10, served: new HashSet<string>()).Select(x => x.Hash));

            var first = new MempoolSizeUtility.BlockCut(new List<Transaction> { evidence, second, owners, payment }).First();
            Assert.Equal(new[] { owners.Hash, payment.Hash, second.Hash }, first.Select(x => x.Hash)); // the first cut alike
            Assert.Empty(new MempoolSizeUtility.BlockCut(new List<Transaction> { second }).Refill(MempoolSizeUtility.PriorityLaneBytes + 10_000, 10));
        }

        [Theory]
        [InlineData(0, true)]     // as the wallet sends it
        [InlineData(470, true)]   // 130 s left
        [InlineData(500, false)]  // 100 s left: the next blocks could miss it
        [InlineData(700, false)]  // past its time
        public async Task ARecoverEntersThePool_OnlyWithTimeLeftForTheNextBlocks(long signedSecondsAgo, bool taken)
        {
            PoolOverOneCut();
            var recover = Recover(_owner, 0, signedAt: TimeUtil.GetTime() - signedSecondsAgo);

            Assert.Equal(taken, await PeerTakes(recover));
            Assert.Equal(taken, InPool(recover));
            Assert.Equal(taken, MempoolEvictionUtility.RecoverNearExpiryRefusal(recover) == null);
        }

        [Theory]
        [InlineData(0, true)]      // as the wallet sends it
        [InlineData(3470, true)]   // 130 s of its hour left
        [InlineData(3500, false)]  // 100 s left: the next blocks could miss it
        [InlineData(3700, false)]  // past its hour
        public async Task ATransactionEntersThePool_OnlyWithTimeLeftOfItsHour(long stampedSecondsAgo, bool taken)
        {
            PoolOverOneCut();
            var now = TimeUtil.GetTime();
            var payment = Sign(new Transaction
            {
                FromAddress = _otherAddress, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
            }, _other, now - stampedSecondsAgo);
            var recover = Recover(_owner, 0, timestamp: now - stampedSecondsAgo);

            Assert.Equal((taken, taken), (await PeerTakes(payment), await PeerTakes(recover)));
            Assert.Equal((taken, taken), (InPool(payment), InPool(recover)));
        }

        [Fact]
        public async Task ThePoolsUpkeep_RemovesARecoverPastItsTime_AndKeepsALiveOne()
        {
            var dead = Recover(NewReserve(), 0, signedAt: TimeUtil.GetTime() - 700);
            Pooled(dead);
            var live = Recover(_owner, 0);
            Assert.True(await PeerTakes(live));

            await StartupService.ClearStaleMempool();

            Assert.False(InPool(dead));
            Assert.True(InPool(live));
        }

        /// <summary>A pending reserve payment of the owner's that settles at <paramref name="settles"/>, and a CallBack() of it.</summary>
        private Transaction CallBackOfAPaymentSettlingAt(long settles, long nonce = 0)
        {
            var paymentHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            Assert.True(ReserveTransactions.SaveReserveTx(new ReserveTransactions
            {
                Hash = paymentHash, FromAddress = _owner.Address, ToAddress = _otherAddress, Amount = 1M, Fee = 0.00001M, Nonce = 0,
                ConfirmTimestamp = settles, UnlockTime = settles, Timestamp = TimeUtil.GetTime() - 100, TransactionType = TransactionType.TX,
                ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            }));
            return Sign(new Transaction
            {
                FromAddress = _owner.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = paymentHash }),
            }, _owner.Vault);
        }

        [Theory]
        [InlineData(600, true)]   // ten minutes before its payment settles
        [InlineData(130, true)]
        [InlineData(100, false)]  // the next blocks could miss it
        public async Task ACallBackEntersThePool_OnlyWithTimeLeftBeforeItsPaymentSettles(long secondsLeft, bool taken)
        {
            PoolOverOneCut();
            var callBack = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + secondsLeft);

            Assert.Equal(taken, await PeerTakes(callBack));
            Assert.Equal(taken, InPool(callBack));
        }

        /// <summary>
        /// A pool within one block's cut: the producer checks all of it for its next block, so a transaction near its time
        /// holds nobody's place and is taken as before.
        /// </summary>
        [Fact]
        public async Task InAPoolWithinOneCut_TransactionsNearTheirTime_AreTakenAsBefore()
        {
            var now = TimeUtil.GetTime();
            var payment = Sign(new Transaction
            {
                FromAddress = _otherAddress, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
            }, _other, now - 3500);
            var recover = Recover(_owner, 0, signedAt: now - 500);
            var callBack = CallBackOfAPaymentSettlingAt(now + 100);

            Assert.True(await PeerTakes(payment));
            Assert.True(await PeerTakes(recover));
            Assert.Null(MempoolEvictionUtility.ExpiryRefusal(callBack));
        }

        /// <summary>This node's own submissions (TransactionData.AddToPool) meet the same margins as a peer's.</summary>
        [Fact]
        public async Task ThisNodesOwnSubmissions_MeetTheSameMargins()
        {
            PoolOverOneCut();
            var now = TimeUtil.GetTime();
            Transaction Payment(long nonce, long stamped) => Sign(new Transaction
            {
                FromAddress = _otherAddress, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = nonce, TransactionType = TransactionType.TX,
            }, _other, stamped);

            Assert.False(await TransactionData.AddToPool(Payment(0, now - 3500)));
            Assert.False(await TransactionData.AddToPool(Recover(_owner, 0, signedAt: now - 500)));
            Assert.True(await TransactionData.AddToPool(Payment(1, now)));
            Assert.True(await TransactionData.AddToPool(Recover(_owner, 1)));
        }

        /// <summary>
        /// The upkeep's removal of a dead Recover() leaves this node's wallet balances alone: an account's balance less its
        /// payments still waiting is not reset to its confirmed balance for it.
        /// </summary>
        [Fact]
        public async Task ThePoolsUpkeep_RemovingADeadRecover_LeavesWalletBalancesAlone()
        {
            var mine = NewKey();
            var myAddress = AccountData.GetHumanAddress(mine.Pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = myAddress, Balance = 1000M, Nonce = 0 });
            AccountData.GetAccounts().InsertSafe(new Account { Address = myAddress, PublicKey = mine.Pub, PrivateKey = "unused", Balance = 990M }); // 10 VFX sent, not yet in a block
            Pooled(Recover(NewReserve(), 0, signedAt: TimeUtil.GetTime() - 700));

            await StartupService.ClearStaleMempool();

            Assert.Equal(0, TransactionData.GetPool().Count());
            Assert.Equal(990M, AccountData.GetAccounts().FindOne(x => x.Address == myAddress).Balance);
        }

        [Fact]
        public async Task ThePoolsUpkeep_RemovesACallBackOfASettledPayment_AndKeepsALiveOne()
        {
            var settled = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() - 5);
            Pooled(settled);
            var live = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600, nonce: 1);
            Assert.True(await PeerTakes(live));

            await StartupService.ClearStaleMempool();

            Assert.False(InPool(settled));
            Assert.True(InPool(live));
        }

        /// <summary>A CallBack() whose payment settled before the upkeep ran (its row Confirmed, no longer Pending) goes too.</summary>
        [Theory]
        [InlineData(ReserveTransactionStatus.Confirmed)]
        [InlineData(ReserveTransactionStatus.CalledBack)]
        public async Task ThePoolsUpkeep_RemovesACallBackOfAPaymentNoLongerPending(ReserveTransactionStatus finished)
        {
            var callBack = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600);
            Assert.True(await PeerTakes(callBack));
            var live = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600, nonce: 1);
            Pooled(live);
            var hash = (string)Newtonsoft.Json.Linq.JObject.Parse(callBack.Data)["Hash"]!;
            var row = ReserveTransactions.GetTransactions(hash)!;
            row.ReserveTransactionStatus = finished; // the payment settles (or is called back) before the upkeep runs
            Assert.True(ReserveTransactions.GetReserveTransactionsDb()!.UpdateSafe(row));
            Assert.Equal(finished, ReserveTransactions.GetTransactions(hash)!.ReserveTransactionStatus);

            await StartupService.ClearStaleMempool();

            Assert.False(InPool(callBack));
            Assert.True(InPool(live));
        }

        [Fact]
        public void AWithdrawalRequestThisNodeHolds_KeepsTheLastMinutesOfItsHour()
        {
            var request = new Transaction { Hash = "held-request", FromAddress = _otherAddress, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, Timestamp = TimeUtil.GetTime() - 3500 };
            var other = new Transaction { Hash = "other-request", FromAddress = _otherAddress, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, Timestamp = TimeUtil.GetTime() - 3500 };
            DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Carried>(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CollectionName)
                .Insert(new VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Carried { TxHash = request.Hash, TxJson = "{}" });

            Assert.Null(MempoolEvictionUtility.AgeLimitNearRefusal(request));
            Assert.NotNull(MempoolEvictionUtility.AgeLimitNearRefusal(other));
        }

        /// <summary>
        /// More failing candidates than one proposal checks: the producer stops at MaxCandidatesCheckedPerBlock, checks none
        /// twice, and the rest wait for the next proposal.
        /// </summary>
        [Fact]
        public async Task TheCandidatesCheckedForOneBlock_AreBounded()
        {
            var prior = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 50;
            try
            {
                // 30 KB each: about 34 in the first cut, the rest of the 50 in refills.
                var now = TimeUtil.GetTime();
                var dead = Enumerable.Range(0, 80).Select(i => Recover(NewReserve(), 0, signedAt: now - 700, timestamp: now - 3000 + i, padding: 30_000)).ToList();
                foreach (var tx in dead) tx.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertBulk(dead);
                Assert.InRange(MempoolSizeUtility.SizeMempoolDown(dead).Count, 30, 40);

                var chosen = await TransactionData.ProcessTxPool();

                Assert.Empty(chosen);
                Assert.Equal(80 - 50, TransactionData.GetPool().Count());
            }
            finally
            {
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = prior;
            }
        }

        /// <summary>A RESERVE transaction of the owner's whose data names Mint(): as a wallet signs one, it passes validation (it moves nothing).</summary>
        /// <summary>
        /// A sender whose candidates fail their checks: after MaxLeftOutPerSenderPerBlock of them its later ones wait for the
        /// next block unchecked, and the room goes to others.
        /// </summary>
        [Fact]
        public async Task ASendersFailingCandidates_AreCheckedAFewTimesABlock_NotForEveryOneItSent()
        {
            var now = TimeUtil.GetTime();
            var row = StateData.GetSpecificAccountStateTrei(_otherAddress)!;
            var failing = Enumerable.Range(0, 10).Select(i => Sign(new Transaction
            {
                FromAddress = _otherAddress, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = i, TransactionType = TransactionType.TX,
            }, _other, now - 100 + i)).ToList();
            foreach (var tx in failing) Pooled(tx);
            row.Balance = 0M; // its balance spent since they were taken
            StateData.GetAccountStateTrei().UpdateSafe(row);
            var owners = Recover(_owner, 0);
            Assert.True(await PeerTakes(owners));

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { owners.Hash }, chosen.Select(x => x.Hash));
            Assert.Equal(10 - MempoolSizeUtility.MaxLeftOutPerSenderPerBlock, failing.Count(InPool));
        }

        private Transaction ReserveCreationRow(long nonce, string uid) => Sign(new Transaction
        {
            FromAddress = _owner.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
            UnlockTime = TimeUtil.GetReserveTime(), Data = JsonConvert.SerializeObject(new { Function = "Mint()", ContractUID = uid }),
        }, _owner.Vault);

        /// <summary>
        /// Below Globals.TypeDefinedFieldsHeight a RESERVE transaction whose data names Mint() counts as a contract creation,
        /// and the pass that keeps one creation per contract drops a sender's later transactions with the second. Two such
        /// rows of the reserve, taken by a peer before its Recover(), no longer keep the Recover() out of the producer's block.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARecoversReserve_ItsOtherTransactionsLeaveTheProposalFirst(bool belowTypeDefinedFields)
        {
            Globals.TypeDefinedFieldsHeight = belowTypeDefinedFields ? long.MaxValue : Gate;
            var first = ReserveCreationRow(0, "abc:1");
            var second = ReserveCreationRow(1, "abc:1");
            Assert.True(await PeerTakes(first));
            Assert.True(await PeerTakes(second));
            var recover = Recover(_owner, 2);
            Assert.True(await PeerTakes(recover));
            var payment = OtherSend(0);
            Assert.True(await PeerTakes(payment));

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { recover.Hash, payment.Hash }.OrderBy(h => h, StringComparer.Ordinal), chosen.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal));
        }

        [Fact]
        public async Task WithoutARecover_TheSecondCreationOfAContract_StillWaits()
        {
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            var first = ReserveCreationRow(0, "abc:1");
            var second = ReserveCreationRow(1, "abc:1");
            Assert.True(await PeerTakes(first));
            Assert.True(await PeerTakes(second));

            Assert.Equal(new[] { first.Hash }, (await TransactionData.ProcessTxPool()).Select(x => x.Hash));
            Assert.True(InPool(second));
        }
    }
}
