using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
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
    /// A producer's block is not left empty by pool transactions that fail when it checks them: room is taken only by what it
    /// approves, each lane from its own part (TransactionData.ProcessTxPool, MempoolSizeUtility.Lane). A reserve's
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

        internal static (Transaction Recovery, Transaction Payment) RecoveryAndPayment() =>
            (Recover(NewReserve(), 0), Paying(Funded(), TimeUtil.GetTime()));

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
        /// Recover()s of other reserves past their time, together a whole 1 MB, sort ahead of the owner's (older timestamps, the
        /// same priority place). Each leaves the pool when its turn comes and takes no room, so the block carries the owner's
        /// valid Recover() and an ordinary payment.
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

        /// <summary>
        /// Each candidate is in one lane: a reserve's Recover() in the priority lane, one place per sender (the same sender's
        /// second goes among the rest); an ordinary payment among the payments.
        /// </summary>
        [Fact]
        public void TheCut_PutsEachCandidateInItsLane_OnePriorityPlaceASender()
        {
            var now = TimeUtil.GetTime();
            Transaction Rated(Transaction tx) { tx.TransactionRating = TransactionRating.A; return tx; }
            var owners = Rated(Recover(_owner, 0, timestamp: now - 10));
            var second = Rated(Recover(_owner, 1, timestamp: now));   // the same sender's, later
            var payment = Rated(OtherSend(0));

            var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { second, owners, payment });

            Assert.Equal(new[] { owners.Hash }, cut.Order(MempoolSizeUtility.Lane.Priority).Select(x => x.Hash));
            Assert.Equal(new[] { payment.Hash }, cut.Order(MempoolSizeUtility.Lane.Payments).Select(x => x.Hash));
            Assert.Equal(new[] { second.Hash }, cut.Order(MempoolSizeUtility.Lane.Rest).Select(x => x.Hash));
            Assert.Equal(new[] { owners.Hash, payment.Hash, second.Hash }, cut.First().Select(x => x.Hash));
        }

        /// <summary>
        /// The rest lane takes its candidates a group at a time (the contract or token each calls) and, in a group, a sender at a
        /// time: each group's first comes before any group's second. The groups take their places alternately by when this node
        /// first saw one of their rows and by the lowest SHA-256 of the previous block's hash and the group, so the group seen
        /// first leads whatever the hash and the next changes from block to block. A plain payment's Data names no contract:
        /// its group is its sender's.
        /// </summary>
        [Fact]
        public void TheRestLane_TakesGroupsInTurns_ByArrivalAndByAHashNobodyChooses()
        {
            var now = TimeUtil.GetTime();
            var height = Globals.LastBlock.Height + 1;
            var rows = new List<Transaction>();
            foreach (var token in new[] { "aa:1", "bb:1", "cc:1", "dd:1" })
                for (var i = 0; i < 3; i++)
                    rows.Add(TokenCall(Funded(), token, "xSomeone", now - 100 + rows.Count)); // each group's rows one after another

            var secondGroups = new HashSet<string>();
            for (var seed = 0; seed < 20; seed++)
            {
                var order = MempoolSizeUtility.TakeInTurns(rows, height, $"hash{seed}");
                Assert.Equal(rows.Count, order.Count);
                Assert.Equal(4, order.Take(4).Select(t => MempoolSizeUtility.GroupsOf(t, height).Single()).Distinct().Count()); // one of each group first
                Assert.Equal("aa:1", MempoolSizeUtility.GroupsOf(order[0], height).Single()); // the group seen first
                secondGroups.Add(MempoolSizeUtility.GroupsOf(order[1], height).Single());
            }
            Assert.True(secondGroups.Count > 1);

            var payment = OtherSend(0);
            payment.Data = JsonConvert.SerializeObject(new { ContractUID = "aa:1" });
            Assert.Equal(new[] { $"TX {payment.FromAddress}" }, MempoolSizeUtility.GroupsOf(payment, height));
        }

        [Theory]
        [InlineData("TransferVBTCV2()")]
        [InlineData("TransferVBTCMultiV2()")]
        [InlineData("Transfer()")]
        [InlineData("Sale_Complete()")]
        [InlineData("M_Sale_Complete()")]
        [InlineData("Burn()")]
        public void VaultReadingPayments_LeaveTheOrdinarySendInItsOwnLane(string function)
        {
            var old = Globals.StoredBodyReadCountHeight;
            try
            {
                Globals.StoredBodyReadCountHeight = long.MaxValue;
                var payment = OtherSend(0);
                payment.TransactionRating = TransactionRating.A;
                var reads = TokenCall(Funded(), "a:1", _otherAddress, TimeUtil.GetTime(), TransactionType.TX, function);
                var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { reads, payment });
                Assert.Same(payment, Assert.Single(cut.Order(MempoolSizeUtility.Lane.Payments)));
                Assert.Same(reads, Assert.Single(cut.Order(MempoolSizeUtility.Lane.Rest)));
            }
            finally { Globals.StoredBodyReadCountHeight = old; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MeasuredTime_LockOnTheSameVaultGetsATurnBeforeTheRemainingTransfers(bool multi)
        {
            var height = Globals.StoredBodyReadCountHeight;
            using var restore = SlowRemovalsAndChecks();
            try
            {
                Globals.StoredBodyReadCountHeight = long.MaxValue;
                const string vault = "0123456789abcdef0123456789abcd01:1790600001";
                var now = TimeUtil.GetTime();
                for (var i = 0; i < 20; i++)
                {
                    var sender = Funded();
                    var tx = TokenCall(sender, vault, _otherAddress, now - 100 + i, TransactionType.VBTC_V2_TRANSFER, "TransferVBTCV2()");
                    if (multi)
                    {
                        tx.Data = VerifiedXCore.Bitcoin.Services.VBTCService.BuildMultiTransferTxData(sender.Address, _otherAddress, 0.3M,
                            new List<VerifiedXCore.Bitcoin.Models.VBTCV2MultiTransferInput>
                            {
                                new() { SCUID = "0123456789abcdef0123456789abcd02:1790600002", Amount = 0.1M },
                                new() { SCUID = vault, Amount = 0.2M },
                            });
                        Sign(tx, (sender.Key, sender.Pub), now - 100 + i);
                    }
                    Pooled(tx);
                }
                var requested = TokenCall(Funded(), vault, _otherAddress, now, TransactionType.VBTC_V2_BRIDGE_LOCK, "VBTCBridgeLock()");
                Pooled(requested);
                var lane = MempoolSizeUtility.Lane.Rest;
                // These are turns for the precheck. No contract needs to exist for the producer to read the order.
                for (var seed = 0; ; seed++)
                {
                    Assert.InRange(seed, 0, 100);
                    Globals.LastBlock = new Block { Height = Gate + 1, Hash = $"turns{seed}" };
                    if (LaneOrder(lane).IndexOf(requested.Hash) >= 5) break;
                }
                var seen = new List<string>();
                var share = MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 8;
                long elapsed = 0;
                TransactionData.ProposalMilliseconds = () => elapsed;
                TransactionData.FullCheckingForTests = null;
                MempoolEvictionUtility.NoteRemovedForTests = null;
                TransactionData.PrecheckingForTests = tx =>
                {
                    seen.Add(tx.Hash);
                    elapsed += seen.Count == 1 ? share - 1 : 1;
                };
                await TransactionData.ProcessTxPool();
                Assert.Equal(requested.Hash, seen[2]);
                Assert.True(seen.Count > 3);
            }
            finally { Globals.StoredBodyReadCountHeight = height; }
        }

        [Fact]
        public void MeasuredTime_TheEighthOfferReachesTheOldestReadyMarkAcrossKinds()
        {
            var now = TimeUtil.GetTime();
            var lane = MempoolSizeUtility.Lane.Rest;
            var time = new ProposalCheckTime(lane);
            var older = TokenCall(Funded(), "a:1", _otherAddress, now, TransactionType.ADNR, "AdnrCreate()");
            var newer = TokenCall(Funded(), "b:1", _otherAddress, now - 1, TransactionType.NFT_SALE, "Sale_Complete()");
            foreach (var tx in new[] { older, newer })
            {
                Pooled(tx);
                CandidateFacts.Of(tx).WaitedAt = "earlier proposal";
            }
            var spent = TokenCall(Funded(), "c:1", _otherAddress, now, TransactionType.ADNR, "AdnrCreate()");
            time.Took(spent, CandidateFacts.Of(spent), MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 8);
            var turns = new[] { (newer, true), (older, false) }.Concat(Enumerable.Range(0, 16)
                .Select(i => (TokenCall(Funded(), "d:1", _otherAddress, now + i), false))).ToList();
            var open = turns.Select(t => t.Item1).ToHashSet();
            var seen = new List<Transaction>();
            foreach (var (tx, _) in time.Order(turns, open.Contains, () => false, _ => { }))
            {
                time.Offered(CandidateFacts.Of(tx).WaitedAt != null);
                Assert.True(open.Remove(tx));
                seen.Add(tx);
            }
            Assert.Same(older, seen[MempoolSizeUtility.MarkedRowsLookEvery - 1]);
            Assert.Same(newer, seen[MempoolSizeUtility.MarkedRowsLookEvery * 2 - 1]);
            Assert.Empty(open);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MeasuredTime_KeepPredecessorsWhenReturningForSharedRoom(bool fitsShared)
        {
            var sender = Funded();
            var now = TimeUtil.GetTime();
            var paid = TokenCall(sender, "a:1", _otherAddress, now);
            var next = TokenCall(sender, "b:1", _otherAddress, now + 1, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, "VBTCWithdrawalRequest()");
            var cheaper = TokenCall(Funded(), "c:1", _otherAddress, now + 2, TransactionType.NFT_TX, "Transfer()");
            var free = Paying(Funded(), now + 3);
            var turns = new[] { (paid, true), (next, false), (cheaper, true), (free, false) };
            var lane = MempoolSizeUtility.Lane.Rest;
            var time = new ProposalCheckTime(lane);
            var first = TokenCall(Funded(), "a:1", _otherAddress, now - 1);
            time.Took(first, CandidateFacts.Of(first), MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 8);
            var open = turns.Select(t => t.Item1).ToHashSet();
            var taken = new List<Transaction>();
            void Pass(bool shared)
            {
                var holdReaders = false;
                foreach (var (tx, byPrice) in time.Order(turns, open.Contains, () => false, _ => { }))
                {
                    Assert.Equal(tx == paid || tx == cheaper, byPrice);
                    if (byPrice && holdReaders) continue;
                    if (tx == paid && !shared) { holdReaders = fitsShared; continue; }
                    time.Offered(false);
                    open.Remove(tx);
                    taken.Add(tx);
                }
            }

            Pass(false);
            Assert.Equal(fitsShared ? new[] { free } : new[] { free, cheaper }, taken);
            Pass(true);
            Assert.Equal(fitsShared ? new[] { free, paid, next, cheaper } : new[] { free, cheaper, paid, next }, taken);
            Assert.Empty(open);
        }

        [Fact]
        public void MeasuredTime_SelectionStopsBeforeTheFirstOfferWhenTheDeadlinePasses()
        {
            var lane = MempoolSizeUtility.Lane.Payments;
            var time = new ProposalCheckTime(lane);
            var first = Paying(Funded(), TimeUtil.GetTime());
            time.Took(first, CandidateFacts.Of(first), MempoolSizeUtility.ProposalTimeMs);
            var elapsed = 0L;
            var selection = 0L;
            using var restore = SlowRemovalsAndChecks();
            TransactionData.ProposalMilliseconds = () => elapsed;
            IEnumerable<(Transaction, bool)> Rows()
            {
                ++elapsed;
                yield return (first, false);
                ++elapsed;
                yield return (Paying(Funded(), TimeUtil.GetTime()), false);
                throw new InvalidOperationException("Selection continued after the deadline");
            }
            Assert.Empty(time.Order(Rows(), _ => true, () => elapsed >= 2, ms => selection += ms));
            Assert.Equal(2, selection);
        }

        [Fact]
        public async Task RestTurns_CheckTheEarlierTransferBeforeTheSameSendersWithdrawal()
        {
            var sender = Funded();
            var now = TimeUtil.GetTime();
            var transfer = TokenCall(sender, "a:1", _otherAddress, now - 1, TransactionType.VBTC_V2_TRANSFER, "TransferVBTCV2()");
            var withdrawal = TokenCall(sender, "a:1", _otherAddress, now, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, "WithdrawalRequest()");
            withdrawal.Nonce = 1;
            Sign(withdrawal, (sender.Key, sender.Pub), now);
            var seen = new List<string>();
            var prior = TransactionData.PrecheckingForTests;
            var height = Globals.StoredBodyReadCountHeight;
            try
            {
                Globals.StoredBodyReadCountHeight = long.MaxValue;
                Pooled(withdrawal);
                Pooled(transfer);
                var order = new[] { transfer.Hash, withdrawal.Hash };
                Assert.Equal(order, LaneOrder(MempoolSizeUtility.Lane.Rest));
                TransactionData.PrecheckingForTests = t => seen.Add(t.Hash);
                await TransactionData.ProcessTxPool();
                Assert.Equal(order, seen);
            }
            finally
            {
                TransactionData.PrecheckingForTests = prior;
                Globals.StoredBodyReadCountHeight = height;
            }
        }

        [Fact]
        public void RestTurns_KeepAPricedReaderBeforeItsSendersLaterTransferAndWithdrawal()
        {
            var old = Globals.StoredBodyReadCountHeight;
            try
            {
                Globals.StoredBodyReadCountHeight = long.MaxValue;
                var sender = Funded();
                var now = TimeUtil.GetTime();
                var read = TokenCall(sender, "a:1", _otherAddress, now - 3, TransactionType.NFT_SALE, "Sale_Complete()");
                var transfer = TokenCall(sender, "a:1", _otherAddress, now - 2, TransactionType.VBTC_V2_TRANSFER, "TransferVBTCV2()");
                var withdrawal = TokenCall(sender, "a:1", _otherAddress, now - 1, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, "WithdrawalRequest()");
                var ordinary = TokenCall(Funded(), "b:1", _otherAddress, now);
                var turns = TransactionData.RestTurns(new[] { read, ordinary, transfer, withdrawal });
                Assert.Equal(new[] { ordinary, read, transfer, withdrawal }, turns.Select(t => t.Tx));
                Assert.Same(read, Assert.Single(turns.Where(t => t.ByPrice)).Tx);
            }
            finally { Globals.StoredBodyReadCountHeight = old; }
        }

        [Fact]
        public void RestTurns_WithdrawalsAndPaidReadsTakeTurnsBesideTransfers()
        {
            var old = Globals.StoredBodyReadCountHeight;
            try
            {
                Globals.StoredBodyReadCountHeight = long.MaxValue;
                Transaction Call(TransactionType type, string name) =>
                    TokenCall(Funded(), "a:1", _otherAddress, TimeUtil.GetTime(), type, name);
                var transfers = Enumerable.Range(0, 3).Select(_ => Call(TransactionType.VBTC_V2_TRANSFER, "TransferVBTCV2()")).ToList();
                var withdrawal = Call(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, "WithdrawalRequest()");
                var cheap = Call(TransactionType.NFT_SALE, "Sale_Complete()");
                var dear = Call(TransactionType.NFT_SALE, "Sale_Complete()");
                dear.Fee = cheap.Fee * 2;
                dear.Build();
                var rows = transfers.Concat(new[] { cheap, dear, withdrawal }).ToList();
                var turns = TransactionData.RestTurns(rows);
                Assert.Equal(new[] { withdrawal, transfers[0], dear, transfers[1], cheap, transfers[2] }, turns.Select(t => t.Tx));
                Assert.Equal(new[] { dear, cheap }, turns.Where(t => t.ByPrice).Select(t => t.Tx));
            }
            finally { Globals.StoredBodyReadCountHeight = old; }
        }

        /// <summary>
        /// A proposal's clock as on a slow machine: a precheck that judges whether a candidate can still be valid costs
        /// <paramref name="precheckMs"/>, removing a candidate from the pool <paramref name="removalMs"/>, and every full check,
        /// whatever it finds, <paramref name="fullCheckMs"/>, and reading a row's facts <paramref name="factsMs"/>.
        /// </summary>
        private static IDisposable SlowRemovalsAndChecks(long precheckMs = 5, long fullCheckMs = 25, long removalMs = 25, long factsMs = 0)
        {
            var (priorClock, priorRemoved, priorChecking, priorPrecheck, priorFacts) = (TransactionData.ProposalMilliseconds, MempoolEvictionUtility.NoteRemovedForTests, TransactionData.FullCheckingForTests, TransactionData.PrecheckingForTests, CandidateFacts.ReadingForTests);
            long clock = 0;
            TransactionData.ProposalMilliseconds = () => Interlocked.Read(ref clock);
            MempoolEvictionUtility.NoteRemovedForTests = () => Interlocked.Add(ref clock, removalMs);
            TransactionData.FullCheckingForTests = _ => Interlocked.Add(ref clock, fullCheckMs);
            TransactionData.PrecheckingForTests = _ => Interlocked.Add(ref clock, precheckMs);
            if (factsMs > 0) CandidateFacts.ReadingForTests = _ => Interlocked.Add(ref clock, factsMs);
            return new Restore(() => (TransactionData.ProposalMilliseconds, MempoolEvictionUtility.NoteRemovedForTests, TransactionData.FullCheckingForTests, TransactionData.PrecheckingForTests, CandidateFacts.ReadingForTests) = (priorClock, priorRemoved, priorChecking, priorPrecheck, priorFacts));
        }

        private static List<string> LaneOrder(MempoolSizeUtility.Lane lane) =>
            new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock?.Hash).Order(lane).Select(t => t.Hash).ToList();

        private sealed class Restore : IDisposable { private readonly Action _undo; public Restore(Action undo) => _undo = undo; public void Dispose() => _undo(); }

        /// <summary>
        /// Payments past their hour sort before the payments that can be taken (a tip is chosen that places them so), more than half the
        /// lane's time can precheck at 5 ms each. Once prechecks took that half, the next candidates go to their full checks, so
        /// the live payments are checked and proposed. Removal has its own allowance at the end; what it does not reach waits.
        /// </summary>
        [Fact]
        public async Task DeadPaymentsAhead_DoNotTakeTheTimeOfTheLivePayments()
        {
            using var slow = SlowRemovalsAndChecks();
            var now = TimeUtil.GetTime();
            var dead = Enumerable.Range(0, 300).Select(i => Paying(Funded(), now - Globals.MaxTxAgeSeconds - 400 + i)).ToList();
            foreach (var tx in dead) Pooled(tx);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var payments = Enumerable.Range(0, 5).Select(i => OtherSend(i)).ToList();
            foreach (var p in payments) Assert.True(await PeerTakes(p));
            // Senders take their places by arrival and by the hash of the previous block and the sender in turn: a tip whose
            // hash places the live payments' sender behind most of the dead.
            List<string> order;
            for (var n = 0; ; n++)
            {
                Globals.LastBlock = new Block { Height = Gate + 1, Hash = $"tip{n}" };
                order = LaneOrder(MempoolSizeUtility.Lane.Payments);
                if (dead.Count(d => order.IndexOf(d.Hash) < payments.Min(p => order.IndexOf(p.Hash))) >= 250) break;
            }

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(payments.Select(p => p.Hash).OrderBy(h => h, StringComparer.Ordinal), chosen.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal));
            Assert.InRange(dead.Count(InPool), 0, dead.Count - 1); // removed, or waiting for a later proposal
        }

        /// <summary>
        /// Recover()s past their time, more than half the priority lane's time can precheck at 5 ms each, sort before the owner's
        /// live one (the lane's order is asserted): it is still checked and proposed.
        /// </summary>
        [Fact]
        public async Task ExpiredRecoversAhead_DoNotTakeTheTimeOfALiveOne()
        {
            using var slow = SlowRemovalsAndChecks();
            var now = TimeUtil.GetTime();
            var expired = Enumerable.Range(0, 300).Select(i => Recover(NewReserve(), 0, signedAt: now - 700, timestamp: now - 3000 + i)).ToList();
            foreach (var tx in expired) Pooled(tx);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            // A live one whose reserve the hash places late too: it comes after most of the expired ones in the lane's order.
            Transaction owners;
            do
            {
                owners = Recover(NewReserve(), 0);
                owners.TransactionRating = TransactionRating.A;
            }
            while (new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().Append(owners).ToList(), Globals.LastBlock?.Hash)
                .Order(MempoolSizeUtility.Lane.Priority).ToList().IndexOf(owners) < expired.Count * 3 / 4);
            Assert.True(await PeerTakes(owners));
            var order = LaneOrder(MempoolSizeUtility.Lane.Priority);
            Assert.True(order.IndexOf(owners.Hash) > expired.Count / 2, "the live one comes after most of the expired ones");

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { owners.Hash }, chosen.Select(x => x.Hash));
            Assert.InRange(expired.Count(InPool), 0, expired.Count - 1);
        }

        /// <summary>
        /// A candidate of the rest lane that names no contract takes its turns with its sender's: a reserve's CallBack() with that
        /// reserve's, a name with its owner's, not with every row of its type.
        /// </summary>
        [Fact]
        public void ACandidateThatNamesNoContract_TakesItsTurnsWithItsSender()
        {
            var height = Globals.LastBlock.Height + 1;
            Transaction Row(string from, TransactionType type, object data) => new() { FromAddress = from, TransactionType = type, Hash = Guid.NewGuid().ToString("N"), Data = JsonConvert.SerializeObject(data) };
            var callBackA = Row("xRBXa", TransactionType.RESERVE, new { Function = "CallBack()", Hash = "h1" });
            var callBackB = Row("xRBXb", TransactionType.RESERVE, new { Function = "CallBack()", Hash = "h2" });
            var nameA = Row("xOwnerA", TransactionType.ADNR, new { Function = "AdnrCreate()", Name = "alice" });
            var nameB = Row("xOwnerB", TransactionType.ADNR, new { Function = "AdnrCreate()", Name = "bob" });

            Assert.NotEqual(MempoolSizeUtility.GroupsOf(callBackA, height), MempoolSizeUtility.GroupsOf(callBackB, height));
            Assert.NotEqual(MempoolSizeUtility.GroupsOf(nameA, height), MempoolSizeUtility.GroupsOf(nameB, height));
            Assert.Equal(MempoolSizeUtility.GroupsOf(callBackA, height), MempoolSizeUtility.GroupsOf(Row("xRBXa", TransactionType.RESERVE, new { Function = "CallBack()", Hash = "h3" }), height));
        }

        /// <summary>
        /// The priority lane gives the Recover()s waiting their places alternately by when this node first saw them, oldest first,
        /// and by the lowest SHA-256 of the previous block's hash and the reserve: the first, third, fifth places go to the first
        /// seen in turn whatever the hash, and Recover()s added later, once the hash is known, take none of those places from them.
        /// The other half changes from block to block. They are taken in the opposite order of their timestamps: when they came
        /// counts, not what they say.
        /// </summary>
        [Fact]
        public void TheRecoversWaiting_TakePlacesByArrivalAndByAHashNobodyChooses()
        {
            var now = TimeUtil.GetTime();
            Transaction Rated(Transaction tx) { tx.TransactionRating = TransactionRating.A; return tx; }
            // Seen newest timestamp first.
            var waiting = Enumerable.Range(0, 10).Select(i => Rated(Recover(NewReserve(), 0, timestamp: now - i))).ToList();
            var added = Enumerable.Range(0, 8).Select(i => Rated(Recover(NewReserve(), 0, timestamp: now - 100 - i))).ToList();
            var seen = waiting.Concat(added).Select(t => t.Hash).ToList();
            foreach (var tx in waiting) Pooled(tx);
            var waitingRows = TransactionData.GetPool().FindAll().ToList();
            foreach (var tx in added) Pooled(tx);
            var allRows = TransactionData.GetPool().FindAll().ToList();
            Assert.True(waiting.Last().Timestamp < waiting.First().Timestamp);
            var secondPlaces = new HashSet<string>();
            for (var seed = 0; seed < 20; seed++)
                foreach (var pool in new[] { waitingRows, allRows })
                {
                    var lane = new MempoolSizeUtility.BlockCut(pool, $"hash{seed}").Order(MempoolSizeUtility.Lane.Priority).ToList();
                    Assert.Equal(pool.Count, lane.Count);
                    // Every other place, from the first, goes to the first seen of those not yet placed.
                    for (var place = 0; place < lane.Count; place += 2)
                    {
                        var firstSeenLeft = pool.Where(x => lane.FindIndex(l => l.Hash == x.Hash) >= place).OrderBy(x => seen.IndexOf(x.Hash)).First();
                        Assert.Equal(firstSeenLeft.Hash, lane[place].Hash);
                    }
                    if (pool == waitingRows) secondPlaces.Add(lane[1].Hash);
                }
            Assert.True(secondPlaces.Count > 1);
        }

        // ── The producer's rules, each with a test that fails without it ───────────────────────────────────────────────

        /// <summary>
        /// A row's text is read once, when the mempool takes it (CandidateFacts): three proposals over the same pool, payments with
        /// dense Data and reserves' Recover()s among it, parse no row's text outside their full checks (every read of a row's
        /// Data is counted, Transaction.TextReadForTests), nor read its facts again.
        /// </summary>
        [Fact]
        public async Task ARowsText_IsReadOnceByTheMempool_NotByEachProposal()
        {
            var now = TimeUtil.GetTime();
            var rows = Enumerable.Range(0, 20).Select(i => Paying(Funded(), now - 100 + i, 20_000)).ToList();
            rows.AddRange(Enumerable.Range(0, 5).Select(i => Recover(NewReserve(), 0, timestamp: now - 50 + i)));
            var before = CandidateFacts.ReadsForTests;
            foreach (var tx in rows) Assert.True(await PeerTakes(tx));
            var admitted = CandidateFacts.ReadsForTests - before;
            Assert.InRange(admitted, rows.Count, rows.Count); // one read each, at admission
            var outside = 0;
            Transaction.TextReadForTests = () => { if (TransactionData.ProposingOutsideTheChecks) Interlocked.Increment(ref outside); };
            try { for (var i = 0; i < 3; i++) await TransactionData.ProcessTxPool(); }
            finally { Transaction.TextReadForTests = null; }
            Assert.Equal(0, outside);
            Assert.Equal(before + admitted, CandidateFacts.ReadsForTests);
        }

        /// <summary>
        /// Payments of senders who can no longer pay sort first, more than half the payments lane's time can precheck at 25 ms
        /// each. The lane does not stop when that half is used: the candidates that follow go to their full checks, and the
        /// payment behind them is proposed.
        /// </summary>
        [Fact]
        public async Task ALaneWhosePrechecksTookHalfItsTime_GoesOnWithFullChecks()
        {
            using var slow = SlowRemovalsAndChecks(precheckMs: 25, fullCheckMs: 1, removalMs: 1);
            var now = TimeUtil.GetTime();
            var broke = Enumerable.Range(0, 300).Select(i => Paying(Funded(10M), now - 500 + i)).ToList();
            foreach (var tx in broke) Pooled(tx);
            foreach (var tx in broke)
            {
                var row = StateData.GetSpecificAccountStateTrei(tx.FromAddress)!;
                row.Balance = 0.0001M; // spent elsewhere since
                StateData.GetAccountStateTrei().UpdateSafe(row);
            }
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var payment = OtherSend(0);
            Assert.True(await PeerTakes(payment));

            var fullChecks = 0;
            TransactionData.FullCheckingForTests = _ => fullChecks++;
            var chosen = await TransactionData.ProcessTxPool();
            TransactionData.FullCheckingForTests = null;

            Assert.Contains(chosen, x => x.Hash == payment.Hash);
            Assert.True(fullChecks > 1, "the broke ones that followed were checked in full");
        }

        /// <summary>
        /// Removing dead candidates has an allowance of its own at the end of the proposal: with each full check taking a
        /// quarter of the lanes' time, at least MinRemovalsPerBlock dead ones still leave the pool. A second proposal at the same
        /// tip does not judge them again (their verdict is kept with their facts). (Past the whole proposal's time the removals
        /// keep only their own share: AProposalWithEveryPartUsedUp_EndsWithinItsWholeTime.)
        /// </summary>
        [Fact]
        public async Task DeadRowsGoDownInEveryProposal_AndTheirVerdictIsKeptWhileTheTipStands()
        {
            using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: MempoolSizeUtility.ProposalTimeMs / 4, removalMs: 2);
            var now = TimeUtil.GetTime();
            var dead = Enumerable.Range(0, 400).Select(i => Paying(Funded(), now - Globals.MaxTxAgeSeconds - 600 + i)).ToList();
            foreach (var tx in dead) Pooled(tx);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var payments = Enumerable.Range(0, 3).Select(i => OtherSend(i)).ToList();
            foreach (var p in payments) Assert.True(await PeerTakes(p));
            var prechecked = new HashSet<string>();
            var priorSeam = TransactionData.PrecheckingForTests;
            TransactionData.PrecheckingForTests = tx => { priorSeam?.Invoke(tx); prechecked.Add(tx.Hash); };

            await TransactionData.ProcessTxPool();

            var left = dead.Count(InPool);
            Assert.InRange(left, 0, dead.Count - MempoolSizeUtility.MinRemovalsPerBlock);
            Assert.True(left > 0, "some wait for a later proposal");
            var waiting = dead.Where(InPool).ToList();
            prechecked.Clear();
            await TransactionData.ProcessTxPool(); // the same tip
            Assert.DoesNotContain(waiting, d => prechecked.Contains(d.Hash)); // their verdict was kept
            Assert.True(dead.Count(InPool) < left);
        }

        /// <summary>
        /// A payment whose Data a block reads as Mint() of a contract a waiting call names goes behind the payments lane's others
        /// from the start, older as it is; so does a row a proposal found waiting.
        /// </summary>
        [Fact]
        public void ARowThatWaits_GoesBehindItsLanesOthers()
        {
            var prior = Globals.TypeDefinedFieldsHeight;
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            try
            {
                var now = TimeUtil.GetTime();
                var call = TokenCall(Funded(), "mm:1", "xSomeone", now - 500, TransactionType.NFT_TX, "Transfer()", asArray: true);
                var naming = Paying(Funded(), now - 400);
                naming.Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = "mm:1" } });
                var waited = Paying(Funded(), now - 300);
                var ordinary = Enumerable.Range(0, 3).Select(i => Paying(Funded(), now - 200 + i)).ToList();
                var rows = new List<Transaction> { call, naming, waited };
                rows.AddRange(ordinary);
                foreach (var r in rows) r.TransactionRating = TransactionRating.A;
                CandidateFacts.Of(waited).WaitedAt = "an earlier tip";

                var order = new MempoolSizeUtility.BlockCut(rows, "h").Order(MempoolSizeUtility.Lane.Payments).Select(t => t.Hash).ToList();

                Assert.Equal(ordinary.Select(o => o.Hash).OrderBy(h => h), order.Take(ordinary.Count).OrderBy(h => h)); // in their places
                Assert.Equal(new[] { naming.Hash, waited.Hash }.OrderBy(h => h), order.Skip(ordinary.Count).OrderBy(h => h));
            }
            finally { Globals.TypeDefinedFieldsHeight = prior; }
        }

        /// <summary>
        /// Finality votes, burn attestations and exit controls come before the Recover()s in the priority lane, within a part of
        /// their own: behind 300 Recover()s and full lanes, a block has room for them.
        /// </summary>
        [Fact]
        public void VotesBurnAttestationsAndExitControls_ComeBeforeTheRecovers()
        {
            Transaction Row(string from, TransactionType type, string data, int size, long at)
            {
                var tx = new Transaction { FromAddress = from, ToAddress = "R", TransactionType = type, TransactionRating = TransactionRating.A, Timestamp = at, Hash = Guid.NewGuid().ToString("N"), Signature = "", Data = data };
                tx.Signature = new string('s', Math.Max(0, size - (int)MempoolSizeUtility.CandidateBytes(tx)));
                return tx;
            }
            var rows = new List<Transaction>();
            for (var i = 0; i < 300; i++) rows.Add(Row("xRBX" + i, TransactionType.RESERVE, "{\"Function\":\"Recover()\"}", 1_000, 1));
            for (var i = 0; i < 1200; i++) rows.Add(Row("P" + i, TransactionType.TX, "", 1_000, 2));
            for (var i = 0; i < 600; i++) rows.Add(Row("C" + i, TransactionType.NFT_TX, "[{\"Function\":\"Update()\",\"ContractUID\":\"" + i + ":1\"}]", 1_000, 2));
            var ahead = new[] { TransactionType.FINALITY_VOTES, TransactionType.VBTC_V2_BURN_ATTESTATION, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL }
                .Select(t => Row(VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.SystemAddress, t, "{}", 2_100, 5)).ToList();
            rows.AddRange(ahead);

            var cut = new MempoolSizeUtility.BlockCut(rows, "h");
            var lane = cut.Order(MempoolSizeUtility.Lane.Priority).ToList();

            Assert.All(ahead, a => Assert.True(lane.IndexOf(a) < lane.FindIndex(t => t.TransactionType == TransactionType.RESERVE)));
            var first = cut.First();
            Assert.All(ahead, a => Assert.Contains(a, first));
        }

        /// <summary>
        /// A payment whose sender can no longer pay is found dead in the pass and counts for nobody, in both orders: a later
        /// payment of the same sender it can still afford is not deleted for being counted beside it. Balance 5: the dead one
        /// costs 6, the live one 3. Dead first: the live one is proposed. Live first: it waits (counted beside the dead one not yet
        /// found), and the next proposal takes it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APaymentStillAffordable_IsNotDeletedForADeadOneOfItsSender(bool deadFirst)
        {
            var now = TimeUtil.GetTime();
            var sender = Funded(10M);
            Transaction Pay(decimal amount, long at)
            {
                var tx = new Transaction { FromAddress = sender.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = amount.ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX, Timestamp = at };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
                return tx;
            }
            var dead = Pay(6M, deadFirst ? now - 200 : now - 100);
            var live = Pay(3M, deadFirst ? now - 100 : now - 200);
            Assert.True(await PeerTakes(dead));
            Assert.True(await PeerTakes(live));
            var row = StateData.GetSpecificAccountStateTrei(sender.Address)!;
            row.Balance = 5M; // a confirmed debit elsewhere
            StateData.GetAccountStateTrei().UpdateSafe(row);

            var first = await TransactionData.ProcessTxPool();

            Assert.DoesNotContain(first, x => x.Hash == dead.Hash);
            Assert.True(InPool(live)); // never deleted
            if (deadFirst)
                Assert.Contains(first, x => x.Hash == live.Hash);
            else
                Assert.Contains(await TransactionData.ProcessTxPool(), x => x.Hash == live.Hash);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhileDownloading_AnExpiredRecoveryCannotDisplaceTheReservesWaitingPayment(bool v2)
        {
            var payment = Sign(new Transaction
            {
                FromAddress = _owner.Address, ToAddress = _otherAddress, Amount = (2M).ToNormalizeDecimal(), Nonce = 0,
                TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, _owner.Vault);
            Pooled(payment);
            var downloading = v2 ? Globals.BlocksDownloadV2Slim : Globals.BlocksDownloadSlim;
            Assert.True(await downloading.WaitAsync(TimeSpan.FromSeconds(3)));
            try
            {
                var expired = Recover(_owner, 0, signedAt: TimeUtil.GetTime() - 901);
                Assert.False(await PeerTakes(expired));
                Assert.True(InPool(payment));
                Assert.False(await TransactionData.AddToPool(expired));
                Assert.True(InPool(payment));
                Assert.False(InPool(expired));
                Assert.True(await PeerTakes(Recover(_owner, 0)));
            }
            finally { downloading.Release(); }
        }

        /// <summary>
        /// Admission takes a Recover() however near the end of its ten minutes, a transaction however near the end of its
        /// hour, and a CallBack() however near its payment's settling, as before: the producer removes one that is past its
        /// time before its full check (ProposalPrecheck), so none holds a place in its cut.
        /// </summary>
        [Fact]
        public async Task TransactionsNearTheirTime_AreTaken_AndThosePastIt_LeaveTheProposalUnchecked()
        {
            PoolOverOneCut();
            var now = TimeUtil.GetTime();
            Assert.True(await PeerTakes(CallBackOfAPaymentSettlingAt(now + 10)));
            Assert.True(await PeerTakes(Recover(_owner, 0, signedAt: now - 590)));
            Assert.True(await PeerTakes(Sign(new Transaction
            {
                FromAddress = _otherAddress, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
            }, _other, now - 3590)));
            Assert.True(await TransactionData.AddToPool(Recover(NewReserve(), 0, signedAt: now - 590))); // this node's own, alike

            var precheck = new ProposalPrecheck(Globals.LastBlock.Height + 1);
            Assert.Null(precheck.DeadReason(Recover(_owner, 1, signedAt: now - 590)));
            Assert.NotNull(precheck.DeadReason(Recover(_owner, 1, signedAt: now - 601)));
            Assert.NotNull(precheck.DeadReason(CallBackOfAPaymentSettlingAt(now, nonce: 2)));
            var stale = Sign(new Transaction
            {
                FromAddress = _otherAddress, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = 1, TransactionType = TransactionType.TX,
            }, _other, now - Globals.MaxTxAgeSeconds - 1);
            Assert.NotNull(precheck.DeadReason(stale));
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

        /// <summary>
        /// The pool's periodic cleanup (MempoolEvictionUtility.CleanupMempool) removes by the same deadline rule as the start-up
        /// pass: a Recover() past its signature's ten minutes and a CallBack() of a settled payment go, a live CallBack() stays.
        /// </summary>
        [Fact]
        public void ThePoolsCleanup_RemovesARecoverAndACallBackPastTheirDeadlines()
        {
            var dead = Recover(NewReserve(), 0, signedAt: TimeUtil.GetTime() - 700);
            var settled = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() - 5);
            var live = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600, nonce: 1);
            foreach (var tx in new[] { dead, settled, live }) Pooled(tx);

            MempoolEvictionUtility.CleanupMempool();

            Assert.False(InPool(dead));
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
                // 30 KB each, more than the block. Each fails only its full check (its signature), so each costs one of the
                // checks.
                var now = TimeUtil.GetTime();
                var dead = Enumerable.Range(0, 80).Select(i => BadlySigned(Funded(), 0, now - 3000 + i, 30_000)).ToList();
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
            var sender = Funded();
            var failing = Enumerable.Range(0, 10).Select(i => BadlySigned(sender, i, now - 100 + i, 0)).ToList();
            foreach (var tx in failing) Pooled(tx);
            var owners = Recover(_owner, 0);
            Assert.True(await PeerTakes(owners));

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { owners.Hash }, chosen.Select(x => x.Hash));
            Assert.Equal(10 - MempoolSizeUtility.MaxLeftOutPerSenderPerBlock, failing.Count(InPool));
        }

        /// <summary>
        /// As above, with each of the sender's failing candidates calling a contract of its own: the rest lane gives each contract
        /// a turn of its own (MempoolSizeUtility.TakeInTurns), and the sender's candidates are still checked only
        /// MaxLeftOutPerSenderPerBlock times a block.
        /// </summary>
        [Fact]
        public async Task ASendersFailingCandidates_OnContractsOfTheirOwn_AreCheckedAFewTimesABlock()
        {
            var now = TimeUtil.GetTime();
            var sender = Funded();
            var other = NewKey();
            var failing = Enumerable.Range(0, 10).Select(i =>
            {
                var tx = new Transaction
                {
                    FromAddress = sender.Address, ToAddress = "Token_Base", Amount = 0M, Nonce = i, TransactionType = TransactionType.FTKN_TX, Timestamp = now - 100 + i,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "TokenTransfer()", ContractUID = $"{i:x32}:1", FromAddress = sender.Address, ToAddress = "y", Amount = 1M } }),
                };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, other.Key, other.Pub); // refused by its full check
                return tx;
            }).ToList();
            foreach (var tx in failing) Pooled(tx);
            Assert.Equal(10, failing.Select(t => CandidateFacts.Of(t).Groups.Single()).Distinct().Count()); // ten turns of their own
            var seam = TransactionData.FullCheckingForTests;
            var checkedInFull = 0;
            TransactionData.FullCheckingForTests = t => { seam?.Invoke(t); if (t.FromAddress == sender.Address) Interlocked.Increment(ref checkedInFull); };
            try { await TransactionData.ProcessTxPool(); }
            finally { TransactionData.FullCheckingForTests = seam; }
            Assert.Equal(MempoolSizeUtility.MaxLeftOutPerSenderPerBlock, checkedInFull);
            Assert.Equal(10 - MempoolSizeUtility.MaxLeftOutPerSenderPerBlock, failing.Count(InPool));
        }

        private static (PrivateKey Key, string Pub, string Address) Funded(decimal balance = 1000M)
        {
            var key = NewKey();
            var address = AccountData.GetHumanAddress(key.Pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = balance, Nonce = 0 });
            return (key.Key, key.Pub, address);
        }

        /// <summary>A payment of a funded sender with a signature of another key: it passes every check but its signature.</summary>
        private static Transaction BadlySigned((PrivateKey Key, string Pub, string Address) from, long nonce, long timestamp, int padding)
        {
            var tx = new Transaction
            {
                FromAddress = from.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = nonce,
                TransactionType = TransactionType.TX, Timestamp = timestamp,
                Data = padding == 0 ? null : JsonConvert.SerializeObject(new { Pad = new string('p', padding) }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            var other = NewKey();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, other.Key, other.Pub);
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        /// <summary>
        /// Candidates that the producer removes or leaves waiting before their full check are not counted against the checks
        /// of a block: with room for 5 checks, 40 whose senders cannot pay, 40 more payments naming Mint() of one contract
        /// (below Globals.TypeDefinedFieldsHeight a block creates it once), and 40 token transfers and 40 mints (from
        /// Globals.TokenMintRulesHeight) of a paused token, all older, do not keep out a payment and the owner's Recover().
        /// </summary>
        [Fact]
        public async Task CandidatesLeftOutForAReasonTheyShare_UseNoneOfTheBlocksChecks()
        {
            var prior = (MempoolSizeUtility.MaxCandidatesCheckedPerBlock, Globals.TypeDefinedFieldsHeight, Globals.TokenMintRulesHeight);
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 5;
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            Globals.TokenMintRulesHeight = 0;
            try
            {
                var now = TimeUtil.GetTime();
                Transaction Payment((PrivateKey Key, string Pub, string Address) from, long timestamp, object? data = null, TransactionType type = TransactionType.TX, string? to = null)
                {
                    var tx = new Transaction
                    {
                        FromAddress = from.Address, ToAddress = to ?? AccountData.GetHumanAddress(NewKey().Pub), Amount = type == TransactionType.TX ? 1.0M : 0.0M,
                        Nonce = 0, TransactionType = type, Timestamp = timestamp, Data = data == null ? null : JsonConvert.SerializeObject(data),
                    };
                    tx.Fee = FeeCalcService.CalculateTXFee(tx);
                    tx.Build();
                    tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
                    tx.TransactionRating = TransactionRating.A;
                    return tx;
                }
                // Each about 26 KB: those of one kind are more than a block, and the payment, after them, gets in only if none
                // of them used a check.
                var pad = new string('p', 26_000);
                var broke = Enumerable.Range(0, 40).Select(i => Payment(Funded(0M), now - 3000 + i, new { Pad = pad })).ToList();
                var creations = Enumerable.Range(0, 40).Select(i => Payment(Funded(), now - 2900 + i, new { Function = "Mint()", ContractUID = "ab:1", Pad = pad })).ToList();
                const string token = "cd:1";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = token, MinterAddress = _otherAddress, OwnerAddress = _otherAddress, ContractData = "x",
                    TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { ContractOwner = _otherAddress, IsPaused = true },
                });
                var paused = Enumerable.Range(0, 40).Select(i => Payment(Funded(), now - 2800 + i,
                    new[] { new { Function = "TokenTransfer()", ContractUID = token, FromAddress = "x", ToAddress = "y", Amount = 1M, Pad = pad } }, TransactionType.FTKN_TX, "Token_Base")).ToList();
                paused.AddRange(Enumerable.Range(0, 40).Select(i => Payment(Funded(), now - 2750 + i,
                    new[] { new { Function = "TokenMint()", ContractUID = token, FromAddress = "x", Amount = 1M, Pad = pad } }, TransactionType.FTKN_TX, "Token_Base")));
                // Recover()s of reserves the block before emptied: they cannot pay their fee.
                var swept = Enumerable.Range(0, 10).Select(i =>
                {
                    var r = NewReserve();
                    var row = StateData.GetSpecificAccountStateTrei(r.Address)!;
                    row.Balance = 0M;
                    StateData.GetAccountStateTrei().UpdateSafe(row);
                    return Recover(r, 0, timestamp: now - 3100 + i, padding: 26_000);
                }).ToList();
                broke.AddRange(swept);
                // Then small ones of senders with nothing to pay with, still older than the payment.
                broke.AddRange(Enumerable.Range(0, 60).Select(i => Payment(Funded(0M), now - 2700 + i)));
                foreach (var tx in broke.Concat(creations).Concat(paused)) Pooled(tx);
                Assert.True(broke.Sum(MempoolSizeUtility.CandidateBytes) > MempoolSizeUtility.PriorityLaneBytes);
                var owners = Recover(_owner, 0);
                Assert.True(await PeerTakes(owners));
                var payment = OtherSend(0);
                Assert.True(await PeerTakes(payment));

                var chosen = await TransactionData.ProcessTxPool();

                var hashes = chosen.Select(x => x.Hash).ToHashSet();
                Assert.Contains(owners.Hash, hashes);
                Assert.Contains(payment.Hash, hashes);
                Assert.Single(chosen, x => creations.Any(c => c.Hash == x.Hash)); // the contract created once
                Assert.All(broke.Concat(paused), tx => Assert.False(InPool(tx)));    // they can no longer be valid
                Assert.All(creations, tx => Assert.True(InPool(tx)));               // the one proposed and the rest, waiting
            }
            finally
            {
                (MempoolSizeUtility.MaxCandidatesCheckedPerBlock, Globals.TypeDefinedFieldsHeight, Globals.TokenMintRulesHeight) = prior;
            }
        }

        /// <summary>
        /// Reserve payments that were valid when they came and no longer unlock 21 hours past the producer's clock (a clock rule
        /// of the full check, ClockRules.ReserveUnlockTimeRefusal) leave the proposal before their full check: with room for 10
        /// checks, 30 of them from 30 reserves, older and more than a cut, do not keep out a payment.
        /// </summary>
        [Fact]
        public async Task ReservePaymentsThatNoLongerUnlockLateEnough_UseNoneOfTheBlocksChecks()
        {
            var prior = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 10;
            try
            {
                // Each within the admission size limit, taken by a peer ten seconds inside the rule (its unlock time set as it is
                // made, so however long the others take to be admitted), and dead by the producer's pass after the wait.
                var now = TimeUtil.GetTime();
                var dying = new List<Transaction>();
                for (var i = 0; i < 40; i++)
                {
                    var r = NewReserve();
                    var tx = Sign(new Transaction
                    {
                        FromAddress = r.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (0.1M).ToNormalizeDecimal(), Nonce = 0,
                        TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(-3) + 10,
                        Data = JsonConvert.SerializeObject(new { Pad = new string('p', 28_000) }),
                    }, r.Vault, now - 3000 + i);
                    Assert.True(await PeerTakes(tx));
                    dying.Add(tx);
                }
                var unlock = dying.Max(t => t.UnlockTime!.Value);
                while (TimeUtil.GetReserveTime(-3) <= unlock) await Task.Delay(200);
                Assert.All(dying, tx => Assert.NotNull(ClockRules.ProducerRefusal(tx)));
                Assert.True(dying.Sum(MempoolSizeUtility.CandidateBytes) > MempoolSizeUtility.PriorityLaneBytes);
                var payment = OtherSend(0);
                Assert.True(await PeerTakes(payment));

                var chosen = await TransactionData.ProcessTxPool();

                Assert.Equal(new[] { payment.Hash }, chosen.Select(x => x.Hash));
                Assert.All(dying, tx => Assert.False(InPool(tx)));
            }
            finally
            {
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = prior;
            }
        }

        /// <summary>
        /// A transaction already in a block queued above the tip is left in the pool unchecked, as the producer's loop leaves it:
        /// at the tip its sender may not cover it yet (the queued block funds it).
        /// </summary>
        [Fact]
        public async Task ATransactionOfABlockQueuedAboveTheTip_IsNotRemovedByThePrecheck()
        {
            var height = Globals.LastBlock.Height + 1;
            var queued = BadlySigned(Funded(0M), 0, TimeUtil.GetTime(), 0); // its sender cannot pay at the tip
            Pooled(queued);
            Globals.NetworkBlockQueue[height] = new Block { Height = height, Transactions = new List<Transaction> { queued } };
            try
            {
                await TransactionData.ProcessTxPool();
                Assert.True(InPool(queued));
            }
            finally
            {
                Globals.NetworkBlockQueue.TryRemove(height, out _);
            }
        }

        /// <summary>
        /// A reserve's Recover() past its time, waiting beside its reserve's valid CallBack() (no upkeep ran yet): the producer
        /// removes the Recover() before its full check, and the CallBack(), withheld beside it, is a candidate again and proposed.
        /// </summary>
        [Fact]
        public async Task ACallBackWithheldBesideAnExpiredRecover_IsProposedOnceTheRecoverIsRemoved()
        {
            var callBack = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600);
            Assert.True(await PeerTakes(callBack));
            var expired = Recover(_owner, 1, signedAt: TimeUtil.GetTime() - 700);
            Pooled(expired);

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { callBack.Hash }, chosen.Select(x => x.Hash));
            Assert.False(InPool(expired));
        }

        /// <summary>What the producer's precheck and the pool's upkeep remove comes off admission's byte total at once.</summary>
        [Fact]
        public async Task RowsTheProducerAndTheUpkeepRemove_ComeOffAdmissionsByteTotal()
        {
            var priorTtl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1); // no recount in between
            try
            {
                var broke = BadlySigned(Funded(0M), 0, TimeUtil.GetTime(), 20_000); // its sender cannot pay
                var expired = Recover(NewReserve(), 0, signedAt: TimeUtil.GetTime() - 700, padding: 20_000);
                var failsItsCheck = BadlySigned(Funded(), 0, TimeUtil.GetTime(), 20_000); // removed by the loop's own full check
                foreach (var tx in new[] { broke, expired, failsItsCheck }) { Pooled(tx); }
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var before = MempoolEvictionUtility.GetAdmissionStats().sizeBytes;
                Assert.True(before > 60_000);

                await TransactionData.ProcessTxPool();                // two before their full check, one by it
                Assert.Equal(0, TransactionData.GetPool().Count());
                Assert.True(MempoolEvictionUtility.GetAdmissionStats().sizeBytes < before - 60_000);

                var expiredAgain = Recover(NewReserve(), 0, signedAt: TimeUtil.GetTime() - 700, padding: 20_000);
                Pooled(expiredAgain);
                MempoolEvictionUtility.InvalidateAdmissionStats();
                before = MempoolEvictionUtility.GetAdmissionStats().sizeBytes;
                await StartupService.ClearStaleMempool();
                var after = MempoolEvictionUtility.GetAdmissionStats().sizeBytes;
                Assert.True(after < before - 20_000);
                MempoolEvictionUtility.NoteRemoved(expiredAgain); // removed by the other path too: nothing more comes off
                Assert.Equal(after, MempoolEvictionUtility.GetAdmissionStats().sizeBytes);

                // The periodic cleanup, by the same deadline rule.
                var expiredOnceMore = Recover(NewReserve(), 0, signedAt: TimeUtil.GetTime() - 700, padding: 20_000);
                Pooled(expiredOnceMore);
                MempoolEvictionUtility.InvalidateAdmissionStats();
                before = MempoolEvictionUtility.GetAdmissionStats().sizeBytes;
                MempoolEvictionUtility.CleanupMempool();
                Assert.False(InPool(expiredOnceMore));
                Assert.True(MempoolEvictionUtility.GetAdmissionStats().sizeBytes < before - 20_000);
            }
            finally
            {
                MempoolEvictionUtility.AdmissionSizeCacheTtl = priorTtl;
            }
        }

        /// <summary>
        /// The producer reads a TopicVote()'s topic as its full check reads it: a vote on an ended topic is found whether its
        /// topic id is written in another case or as a number, and a vote that is not an object is left to its full check.
        /// The Recover() and CallBack() clock rules through the same entry point.
        /// </summary>
        [Fact]
        public void TheProducersClockRules_ReadAVoteAsItsFullCheckDoes_AndNeverThrow()
        {
            const string ended = "12345";
            Assert.True(TopicTrei.SaveTopic(new TopicTrei { TopicUID = ended, TopicName = "t", TopicDescription = "d", VotingEndDate = DateTime.UtcNow.AddHours(-1) }));
            Transaction Vote(string voteJson) => new()
            {
                FromAddress = _otherAddress, ToAddress = "Vote_Base", TransactionType = TransactionType.VOTE, Timestamp = TimeUtil.GetTime(),
                Data = "{\"Function\":\"TopicVote()\",\"Vote\":" + voteJson + "}",
            };
            Assert.NotNull(ClockRules.ProducerRefusal(Vote("{\"TopicUID\":\"12345\"}")));
            Assert.NotNull(ClockRules.ProducerRefusal(Vote("{\"topicuid\":\"12345\"}")));
            Assert.NotNull(ClockRules.ProducerRefusal(Vote("{\"TopicUID\":12345}")));
            foreach (var notAnObject in new[] { "\"x\"", "null", "5", "[1]" })
                Assert.Null(ClockRules.ProducerRefusal(Vote(notAnObject)));

            Assert.NotNull(ClockRules.ProducerRefusal(Recover(_owner, 0, signedAt: TimeUtil.GetTime() - 601)));
            Assert.Null(ClockRules.ProducerRefusal(Recover(_owner, 0, signedAt: TimeUtil.GetTime() - 590)));
            Assert.NotNull(ClockRules.ProducerRefusal(CallBackOfAPaymentSettlingAt(TimeUtil.GetTime())));
            Assert.Null(ClockRules.ProducerRefusal(CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 60, nonce: 1)));
        }

        /// <summary>A private transaction the producer removes before its full check gives back the nullifiers it claimed in the pool.</summary>
        [Fact]
        public async Task APrivateTransactionRemovedBeforeItsFullCheck_GivesBackItsNullifierClaims()
        {
            var stale = new Transaction
            {
                Hash = "stale-private-transfer", FromAddress = "Shielded_Pool", ToAddress = "Shielded_Pool", TransactionType = TransactionType.VFX_PRIVATE_TRANSFER,
                Timestamp = TimeUtil.GetTime() - Globals.MaxTxAgeSeconds - 60, Signature = "s", Data = "{}",
            };
            Pooled(stale);
            const string nullifier = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
            Assert.True(VerifiedXCore.Privacy.MempoolNullifierTracker.TryRegisterForMempool(stale.Hash, "VFX", new[] { nullifier }, out var why), why);
            var key = VerifiedXCore.Privacy.MempoolNullifierTracker.MakeKey("VFX", nullifier);
            Assert.True(VerifiedXCore.Privacy.MempoolNullifierTracker.IsClaimedByPendingTx(key));

            await TransactionData.ProcessTxPool();

            Assert.False(InPool(stale));
            Assert.False(VerifiedXCore.Privacy.MempoolNullifierTracker.IsClaimedByPendingTx(key));
        }

        /// <summary>
        /// This node's own Recover(), sent by its wallet (TransactionData.SubmitOwnRecover), runs past its ten minutes unmined:
        /// the pool's upkeep removes it and gives its fee back to the reserve's wallet balance, read from the state as an
        /// ordinary account's is, once (a second pass changes nothing). Its record stays pending until UpdateWalletTXTask finds
        /// it past its hour.
        /// </summary>
        [Fact]
        public async Task ThisNodesOwnExpiredRecover_IsRemoved_AndItsFeeGoesBackToTheReserveOnce()
        {
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = 1000M });
            var recover = Recover(_owner, 0, signedAt: TimeUtil.GetTime() - 597);
            recover.TransactionRating = TransactionRating.A;
            recover.TransactionStatus = TransactionStatus.Pending;
            await TransactionData.SubmitOwnRecover(recover); // no peer here: it waits in this node's pool
            Assert.True(InPool(recover));
            Assert.Equal(1000M - recover.Fee, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);

            while (TimeUtil.GetTime() - 600 <= SameBlockDebitGuard.RecoverSignatureTime(recover)) await Task.Delay(200);
            await StartupService.ClearStaleMempool();

            Assert.False(InPool(recover));
            var held = StateData.GetSpecificAccountStateTrei(_owner.Address)!.Balance;
            Assert.Equal(held, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance); // the fee is back
            await StartupService.ClearStaleMempool();
            Assert.Equal(held, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance); // once
            Assert.Equal(TransactionStatus.Pending, TransactionData.GetAll().FindOne(x => x.Hash == recover.Hash)!.TransactionStatus);
        }

        /// <summary>
        /// When this node's record of a reserve's own transaction goes stale (UpdateWalletTXTask marks it failed), the reserve's
        /// wallet balance is worked out again: the state's, less what its transactions still waiting in the pool use.
        /// </summary>
        [Fact]
        public async Task AReservesOwnTransactionGoneStale_HasItsWalletBalanceWorkedOutAgain()
        {
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = 1M });
            Transaction Sent(string name, decimal amount, decimal fee, long timestamp) => new()
            {
                Hash = name + Guid.NewGuid().ToString("N"), FromAddress = _owner.Address, ToAddress = _otherAddress, Amount = -amount, Fee = -fee,
                TransactionType = TransactionType.TX, Timestamp = timestamp, TransactionStatus = TransactionStatus.Pending,
            };
            var stale = Sent("stale", 10M, 0.5M, TimeUtil.GetTime() - Globals.MaxTxAgeSeconds - 60);
            var waiting = Sent("waiting", 5M, 0.25M, TimeUtil.GetTime());
            TransactionData.GetAll().InsertSafe(stale);
            TransactionData.GetAll().InsertSafe(waiting);
            TransactionData.GetPool().InsertSafe(JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(waiting))!);

            await TransactionData.UpdateWalletTXTask();

            Assert.Equal(TransactionStatus.Failed, TransactionData.GetAll().FindOne(x => x.Hash == stale.Hash)!.TransactionStatus);
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            var reserve = ReserveAccount.GetReserveAccountSingle(_owner.Address)!;
            Assert.Equal(state.Balance - 5.25M, reserve.AvailableBalance);
            Assert.Equal(state.LockedBalance + 5M, reserve.LockedBalance);
        }

        /// <summary>
        /// A reserve's Recover() that passes the precheck and fails its full check (a recovery signature of another key) leaves
        /// the pool, and its reserve's CallBack(), withheld beside it, is proposed in the same block.
        /// </summary>
        [Fact]
        public async Task ACallBackWithheldBesideARecoverThatFailsItsFullCheck_IsProposed()
        {
            var callBack = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600);
            Assert.True(await PeerTakes(callBack));
            var wrongKey = new Reserve(_owner.Vault, _owner.Address, NewKey(), _owner.RecoveryAddress); // signs as the recovery address, with another key
            var badlySigned = Recover(wrongKey, 1);
            Assert.Null(new ProposalPrecheck(Globals.LastBlock.Height + 1).DeadReason(badlySigned));
            Pooled(badlySigned);

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(new[] { callBack.Hash }, chosen.Select(x => x.Hash));
            Assert.False(InPool(badlySigned));
        }

        /// <summary>A precheck that throws leaves its candidate to the full check; the proposal goes on and takes it.</summary>
        [Fact]
        public async Task APrecheckThatThrows_LeavesTheCandidateToItsFullCheck_AndTheProposalGoesOn()
        {
            var first = OtherSend(0);
            Assert.True(await PeerTakes(first));
            var owners = Recover(_owner, 0);
            Assert.True(await PeerTakes(owners));
            TransactionData.PrecheckingForTests = tx => { if (tx.Hash == first.Hash) throw new InvalidOperationException("a read failed"); };
            try
            {
                var chosen = await TransactionData.ProcessTxPool();
                Assert.Equal(new[] { first.Hash, owners.Hash }.OrderBy(h => h, StringComparer.Ordinal), chosen.Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal));
            }
            finally
            {
                TransactionData.PrecheckingForTests = null;
            }
        }

        /// <summary>
        /// A recount of admission's byte total that comes while a removed row is being taken off it waits for that, so the row
        /// is taken off once: the total after both is the pool's real size.
        /// </summary>
        [Fact]
        public void ARecountDuringARemoval_DoesNotTakeTheRowOffTwice()
        {
            var removed = BadlySigned(Funded(), 0, TimeUtil.GetTime(), 10_000);
            var kept = BadlySigned(Funded(), 0, TimeUtil.GetTime(), 10_000);
            Pooled(removed);
            Pooled(kept);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            MempoolEvictionUtility.GetAdmissionStats();
            TransactionData.GetPool().DeleteManySafe(x => x.Hash == removed.Hash);
            Task<long>? recount = null;
            MempoolEvictionUtility.NoteRemovedForTests = () =>
            {
                recount = Task.Run(() => { MempoolEvictionUtility.InvalidateAdmissionStats(); return MempoolEvictionUtility.GetAdmissionStats().sizeBytes; });
                recount.Wait(300); // a recount that could run here would count the pool without the row before it is taken off
            };
            try
            {
                MempoolEvictionUtility.NoteRemoved(removed);
            }
            finally
            {
                MempoolEvictionUtility.NoteRemovedForTests = null;
            }
            var real = TransactionData.GetPool().FindAll().Sum(MempoolSizeUtility.CandidateBytes);
            Assert.True(recount!.Wait(5_000));
            Assert.Equal(real, recount.Result);
            Assert.Equal(real, MempoolEvictionUtility.GetAdmissionStats().sizeBytes);
        }

        /// <summary>A contract call: its Data an object, as the wallet builds a token call (TokenContractService), or with <paramref name="asArray"/> a one-element array.</summary>
        private Transaction TokenCall((PrivateKey Key, string Pub, string Address) from, string contract, string to, long timestamp, TransactionType type = TransactionType.FTKN_TX, string function = "TokenTransfer()", bool asArray = false)
        {
            var call = new { Function = function, ContractUID = contract, FromAddress = from.Address, ToAddress = to, Amount = 1M };
            var tx = new Transaction
            {
                FromAddress = from.Address, ToAddress = type == TransactionType.FTKN_TX ? to : from.Address, Amount = 0.0M, Nonce = 0, TransactionType = type, Timestamp = timestamp,
                Data = asArray ? JsonConvert.SerializeObject(new[] { call }) : JsonConvert.SerializeObject(call),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        /// <summary>
        /// The payment is always checked and proposed. The transfers of a token whose
        /// key was revealed leave before any full checks. An unreadable transfer still
        /// needs its full check, so the rows beyond the limit must wait.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TransfersThatFailTheirFullCheck_LeaveThePaymentsTheirChecks(bool unreadable)
        {
            var prior = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            var (clock, checking) = (TransactionData.ProposalMilliseconds, TransactionData.FullCheckingForTests);
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 25;
            TransactionData.ProposalMilliseconds = () => 0;
            try
            {
                const string token = "cd:2";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = token, MinterAddress = _otherAddress, OwnerAddress = _otherAddress, ContractData = "x", KeyRevealed = !unreadable,
                    TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { ContractOwner = _otherAddress, TokenName = "T", TokenTicker = "T" },
                });
                var now = TimeUtil.GetTime();
                var group = Enumerable.Range(0, 30).Select(i =>
                {
                    var sender = Funded();
                    if (!unreadable)
                    {
                        var row = StateData.GetSpecificAccountStateTrei(sender.Address)!;
                        row.TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(token, "T", "T", 1M, 2, 0) };
                        StateData.GetAccountStateTrei().UpdateSafe(row);
                    }
                    return TokenCall(sender, token, AccountData.GetHumanAddress(NewKey().Pub), now - 3000 + i, asArray: unreadable);
                }).ToList();
                var precheck = new ProposalPrecheck(Globals.LastBlock.Height + 1);
                if (unreadable) Assert.All(group, tx => Assert.Null(precheck.DeadReason(tx)));
                else Assert.All(group, tx => Assert.Equal("the token key is revealed", precheck.DeadReason(tx)));
                var refusal = (await TransactionValidatorService.VerifyTX(group[0])).Item2;
                Assert.Contains(unreadable ? "could not be parsed" : "Key has been revealed", refusal, StringComparison.OrdinalIgnoreCase);
                foreach (var tx in group) Pooled(tx);
                var payment = OtherSend(0);
                Assert.True(await PeerTakes(payment));

                var checkedInFull = new HashSet<string>(StringComparer.Ordinal);
                TransactionData.FullCheckingForTests = tx => { checking?.Invoke(tx); lock (checkedInFull) checkedInFull.Add(tx.Hash); };
                var chosen = await TransactionData.ProcessTxPool();

                Assert.Contains(chosen, x => x.Hash == payment.Hash);
                Assert.Contains(payment.Hash, checkedInFull);
                Assert.Equal(unreadable ? 24 : 0, group.Count(t => checkedInFull.Contains(t.Hash)));
                Assert.Equal(unreadable ? 6 : 0, group.Count(InPool));
                Assert.All(group, t =>
                {
                    Assert.DoesNotContain(chosen, x => x.Hash == t.Hash);
                    Assert.Equal(unreadable && !checkedInFull.Contains(t.Hash), InPool(t));
                });
            }
            finally
            {
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = prior;
                (TransactionData.ProposalMilliseconds, TransactionData.FullCheckingForTests) = (clock, checking);
            }
        }

        private static Transaction Paying((PrivateKey Key, string Pub, string Address) from, long timestamp, int padding = 0)
        {
            var tx = BadlySigned(from, 0, timestamp, padding);
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>
        /// A recovery taking the proposal's ordinary check time leaves the payments
        /// their part and the room that the other lanes did not use. All thirty fit
        /// before the absolute deadline, more than fit in the payment part alone.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AFirstLaneThatTakesAllTheTime_LeavesThePaymentsTheirPart(bool slow)
        {
            var (priorClock, priorRefusal) = (TransactionData.ProposalMilliseconds, TransactionData.FullCheckRefusalForTests);
            long clock = 0;
            TransactionData.ProposalMilliseconds = () => clock;
            var owners = Recover(_owner, 0);
            TransactionData.FullCheckRefusalForTests = tx =>
            {
                if (slow && tx.Hash == owners.Hash) clock += MempoolSizeUtility.ProposalTimeMs; // its check takes the whole time
                return null;
            };
            try
            {
                Assert.True(await PeerTakes(owners));
                var now = TimeUtil.GetTime();
                var payments = Enumerable.Range(0, 30).Select(i => Paying(Funded(), now - 50 + i, 27_000)).ToList();
                foreach (var p in payments) Pooled(p);
                var firstHash = payments[0].Hash;
                var size = MempoolSizeUtility.CandidateBytes(TransactionData.GetPool().FindOne(x => x.Hash == firstHash));
                var inTheirPart = (int)(MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Payments) / size);
                Assert.InRange(inTheirPart, 1, payments.Count - 1); // their part holds fewer than the block

                var chosen = await TransactionData.ProcessTxPool();

                var hashes = chosen.Select(x => x.Hash).ToHashSet();
                Assert.Contains(owners.Hash, hashes);
                Assert.Equal(slow ? MempoolSizeUtility.ProposalTimeMs : 0L, clock);
                Assert.All(payments, payment => Assert.Contains(payment.Hash, hashes));
            }
            finally
            {
                (TransactionData.ProposalMilliseconds, TransactionData.FullCheckRefusalForTests) = (priorClock, priorRefusal);
            }
        }

        /// <summary>
        /// Mints of a contract the state already holds, from many senders: the precheck removes them as the full check refuses
        /// them (LedgerIntegrityRules.CreationRefusedByState), using none of the block's checks.
        /// </summary>
        [Fact]
        public async Task MintsOfAContractAlreadyMinted_LeaveThePoolUnchecked()
        {
            var prior = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 5;
            try
            {
                const string minted = "ef:3";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = minted, MinterAddress = _otherAddress, OwnerAddress = _otherAddress, ContractData = "x" });
                var now = TimeUtil.GetTime();
                var mints = Enumerable.Range(0, 30).Select(i => TokenCall(Funded(), minted, "x", now - 3000 + i, TransactionType.NFT_MINT, "Mint()", asArray: true)).ToList();
                Assert.All(mints, tx => Assert.NotNull(new ProposalPrecheck(Globals.LastBlock.Height + 1).DeadReason(tx)));
                foreach (var tx in mints) Pooled(tx);
                var payment = OtherSend(0);
                Assert.True(await PeerTakes(payment));

                var chosen = await TransactionData.ProcessTxPool();

                Assert.Equal(new[] { payment.Hash }, chosen.Select(x => x.Hash));
                Assert.All(mints, tx => Assert.False(InPool(tx)));
            }
            finally
            {
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = prior;
            }
        }

        /// <summary>
        /// From Globals.RecoveryTokensNamedHeight a Recover() may name a token to leave its recovery address, and the closing
        /// passes then leave out every transfer of that token to the address. Valid, they stay in the pool. With room for 25
        /// checks, 40 of them settle as one group: after 20 are left out the rest go behind, and a payment after them is taken.
        /// </summary>
        [Fact]
        public async Task TransfersOfATokenARecoverNames_DoNotUseUpTheBlocksChecks()
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight, MempoolSizeUtility.MaxCandidatesCheckedPerBlock);
            var next = Globals.LastBlock.Height + 1;
            Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = Globals.RecoveryTokensNamedHeight = next;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 25;
            try
            {
                const string token = "0123456789abcdef0123456789abcd01:1790600001";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = token, MinterAddress = _otherAddress, OwnerAddress = _otherAddress, ContractData = "x",
                    TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { ContractOwner = _otherAddress, TokenName = "T", TokenTicker = "T", TokenMintable = true, DecimalPlaces = 2 },
                });
                var now = TimeUtil.GetTime();
                var named = new RecoveryTokens(new[] { "ffffffffffffffffffffffffffffff01:1790600002" }, new[] { token });
                var sig = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(now, _owner.RecoveryAddress, _owner.Address, named), _owner.Recovery.Key, _owner.Recovery.Pub);
                var recover = Sign(new Transaction
                {
                    FromAddress = _owner.Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                    Data = JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = _owner.RecoveryAddress, RecoverySigScript = sig, SignatureTime = now, Tokens = new { named.Take, named.Leave } }),
                }, _owner.Vault, now - 3200);
                Assert.True(await PeerTakes(recover));
                var transfers = Enumerable.Range(0, 40).Select(i =>
                {
                    var k = NewKey();
                    var address = AccountData.GetHumanAddress(k.Pub);
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
                    {
                        Key = address, Balance = 1M, Nonce = 0,
                        TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(token, "T", "T", 10M, 2, next) },
                    });
                    return Sign(new Transaction
                    {
                        FromAddress = address, ToAddress = _owner.RecoveryAddress, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.FTKN_TX,
                        Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = token, FromAddress = address, ToAddress = _owner.RecoveryAddress, Amount = 1M }),
                    }, k, now - 3000 + i);
                }).ToList();
                foreach (var tx in transfers) Assert.True(await PeerTakes(tx));
                var payment = OtherSend(0);
                Assert.True(await PeerTakes(payment));

                var chosen = await TransactionData.ProcessTxPool();

                var hashes = chosen.Select(x => x.Hash).ToHashSet();
                Assert.Contains(recover.Hash, hashes);
                Assert.Contains(payment.Hash, hashes);
                Assert.DoesNotContain(transfers, t => hashes.Contains(t.Hash));
                Assert.All(transfers, t => Assert.True(InPool(t))); // valid: they wait for a later block
            }
            finally
            {
                (Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight, MempoolSizeUtility.MaxCandidatesCheckedPerBlock) = prior;
            }
        }

        /// <summary>
        /// Every sender's first comes before any sender's second, whatever their ratings: the second of a pair the block cannot
        /// take together waits behind every ordinary payment, a small one rated lower among them.
        /// </summary>
        [Fact]
        public void ASendersSecond_ComesAfterEveryOthersFirst_OfAnyRating()
        {
            var now = TimeUtil.GetTime();
            var pairs = Funded();
            var first = BadlySigned(pairs, 0, now - 100, 0);
            var second = BadlySigned(pairs, 1, now - 99, 0);
            var small = BadlySigned(Funded(), 0, now, 0);
            small.TransactionRating = TransactionRating.C; // as a payment under 0.1 VFX is rated

            var order = MempoolSizeUtility.SizeMempoolDown(new List<Transaction> { first, second, small }).Select(x => x.Hash).ToList();

            Assert.Equal(new[] { first.Hash, small.Hash, second.Hash }, order);
        }

        /// <summary>The rest of the pool is taken a sender at a time: one sender's backlog of earlier dates does not all come first.</summary>
        [Fact]
        public void TheRestOfThePool_IsTakenASenderAtATime()
        {
            var now = TimeUtil.GetTime();
            var many = Funded();
            var backlog = Enumerable.Range(0, 3).Select(i => BadlySigned(many, i, now - 100 + i, 0)).ToList();
            var single = BadlySigned(Funded(), 0, now, 0);

            var order = MempoolSizeUtility.SizeMempoolDown(backlog.Append(single).ToList()).Select(x => x.Hash).ToList();

            Assert.Equal(new[] { backlog[0].Hash, single.Hash, backlog[1].Hash, backlog[2].Hash }, order);
        }

        /// <summary>
        /// A sender's place among the others is kept by the first of its rows this node saw: a lower nonce of its that came later
        /// takes the sender's first turn, but does not move the sender behind one seen in between.
        /// </summary>
        [Fact]
        public void ASendersPlace_IsKeptByItsFirstRowSeen_NotMovedByALowerNonceThatCameLater()
        {
            var now = TimeUtil.GetTime();
            var sender = Funded();
            var seenFirst = BadlySigned(sender, 1, now - 100, 0);
            var between = BadlySigned(Funded(), 0, now - 50, 0);
            var lowerLater = BadlySigned(sender, 0, now - 10, 0);

            var order = MempoolSizeUtility.InPlaces(new List<Transaction> { lowerLater, between, seenFirst }, t => t.FromAddress, "a tip", byNonce: true).Select(t => t.Hash).ToList();

            Assert.Equal(new[] { lowerLater.Hash, between.Hash, seenFirst.Hash }, order);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AReturnedMove_KeepsTheOwnersTurns_AndUsesTheOrderInForce(bool nonces)
        {
            var prior = Globals.TXHeightRule4;
            try
            {
                var tip = Globals.LastBlock.Height;
                Globals.TXHeightRule4 = nonces ? tip - 1 : tip;
                var now = TimeUtil.GetTime();
                var owner = Funded();
                var other = Funded();
                Transaction Move((PrivateKey Key, string Pub, string Address) by, long nonce, long time, string to) =>
                    Sign(new Transaction
                    {
                        Id = LiteDB.ObjectId.NewObjectId(), FromAddress = by.Address, ToAddress = by.Address,
                        Nonce = nonce, TransactionType = TransactionType.VBTC_V2_S3C_VAULT_MOVE,
                        Data = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MoveData("vault:1", new[] { to }),
                    }, (by.Key, by.Pub), time);

                var latest = Move(owner, 0, now, other.Address);
                var between = Move(other, 0, now - 5, owner.Address);
                var returned = Move(owner, 1, now - 60, _otherAddress);
                var rows = new List<Transaction> { latest, between, returned };
                var order = MempoolSizeUtility.TakeInTurns(rows, tip + 1, "a tip");
                Assert.Equal(nonces ? new[] { latest, between, returned } : new[] { returned, between, latest }, order);
                // The proposal's turns put a sender's rows in the order of their nonces, and leave these as they are.
                Assert.Equal(nonces ? new[] { latest, returned } : new[] { returned, latest },
                    TransactionData.RestTurns(order).Select(t => t.Tx).Where(t => t.FromAddress == owner.Address));

                // The owner alone can pass both full checks. The closing passes have
                // to choose just one move before the block is put in validation order.
                var both = order.Where(t => t.FromAddress == owner.Address).ToList();
                var selected = Assert.Single(TransactionData.ClosingPasses(both));
                Assert.Equal(nonces ? latest.Hash : returned.Hash, selected.Hash);
            }
            finally { Globals.TXHeightRule4 = prior; }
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

        /// <summary>
        /// Many waiting transactions of one sender: a proposal judges each beside what it took of that sender, and does not read
        /// the sender's other waiting rows for each of them, so a candidate's look does not grow with what its sender has waiting.
        /// </summary>
        [Theory]
        [InlineData(100)]
        [InlineData(600)]
        public async Task OneSendersManyWaiting_AreNotEachJudgedBesideAllTheOthers(int count)
        {
            var sender = Funded(1_000_000M);
            var now = TimeUtil.GetTime();
            for (var i = 0; i < count; i++)
                Pooled(Sign(new Transaction
                {
                    FromAddress = sender.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (0.01M).ToNormalizeDecimal(), Nonce = i,
                    TransactionType = TransactionType.TX,
                }, (sender.Key, sender.Pub), now - 600 + i % 500));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var before = TransactionData.WaitingRowsReadForTests;

            var chosen = await TransactionData.ProcessTxPool();

            Assert.NotEmpty(chosen);
            Assert.Equal(0, TransactionData.WaitingRowsReadForTests - before);
        }

        /// <summary>
        /// Fields of Globals that end in Height but follow the node as it runs (a validator's last block, the height its validator
        /// list was synced to) are no rules: the tip going on several blocks, with the field set to it each time, reads no waiting
        /// row's text again.
        /// </summary>
        [Theory]
        [InlineData(nameof(Globals.ValidatorLastBlockHeight))]
        [InlineData(nameof(Globals.ValidatorListSyncedHeight))]
        public async Task AFieldThatFollowsTheTip_DoesNotMakeTheProducerReadRowsAgain(string field)
        {
            var info = typeof(Globals).GetField(field)!;
            var prior = (long)info.GetValue(null)!;
            try
            {
                var now = TimeUtil.GetTime();
                foreach (var tx in Enumerable.Range(0, 20).Select(i => Paying(Funded(), now - 100 + i))) Assert.True(await PeerTakes(tx));
                await TransactionData.ProcessTxPool();
                var before = CandidateFacts.ReadsForTests;
                for (var block = 0; block < 5; block++)
                {
                    Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1, Hash = $"next{block}" };
                    info.SetValue(null, Globals.LastBlock.Height);
                    await TransactionData.ProcessTxPool();
                }
                Assert.Equal(before, CandidateFacts.ReadsForTests);
            }
            finally { info.SetValue(null, prior); }
        }

        /// <summary>
        /// Every long field of Globals named *Height that the node assigns outside its start-up (the network heights, the config,
        /// Program, the custom network's heights) is either left out of the rule heights the producer's facts follow, or listed
        /// as a rule set at run time, each with its reason (CandidateFacts.FollowsTheNode, CandidateFacts.RulesSetAtRunTime).
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryHeightTheNodeSetsAtRunTime_IsLeftOutOrNamedAsARule()
        {
            var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(SourceFile()))!, "VerifiedXCore");
            var startUp = new[] { "GlobalsNetworkHeights.cs", Path.Combine("Config", "Config.cs"), "Program.cs" };
            var longHeights = typeof(Globals).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                .Where(f => f.FieldType == typeof(long) && f.Name.EndsWith("Height", StringComparison.Ordinal)).Select(f => f.Name).ToHashSet();
            var assigned = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                if (relative.Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj" || startUp.Contains(relative)) continue;
                var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(File.ReadAllText(file));
                string? NameOf(Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax e) => e switch
                {
                    Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax m when m.Expression.ToString() is "Globals" or "VerifiedXCore.Globals" => m.Name.Identifier.Text,
                    Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax i when relative.StartsWith("Globals", StringComparison.Ordinal) => i.Identifier.Text,
                    _ => null,
                };
                foreach (var node in tree.GetRoot().DescendantNodes())
                {
                    var target = node switch
                    {
                        Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax a => NameOf(a.Left),
                        Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax p => NameOf(p.Operand),
                        Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax p when p.OperatorToken.Text is "++" or "--" => NameOf(p.Operand),
                        Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax g when g.RefKindKeyword.Text is "ref" or "out" => NameOf(g.Expression),
                        _ => null,
                    };
                    if (target != null && longHeights.Contains(target)) assigned.Add(target);
                }
            }
            Assert.Contains(nameof(Globals.ValidatorLastBlockHeight), assigned); // the search finds what it is for
            var named = CandidateFacts.FollowsTheNode.Keys.Concat(CandidateFacts.RulesSetAtRunTime.Keys).ToHashSet();
            Assert.Empty(assigned.Where(n => !named.Contains(n)));
            Assert.All(CandidateFacts.FollowsTheNode.Concat(CandidateFacts.RulesSetAtRunTime), kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value)));
            Assert.Contains(nameof(Globals.CertEnforceHeight), CandidateFacts.RulesSetAtRunTime.Keys);
        }

        private static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

        /// <summary>
        /// A pool with a row of every type, its facts read as the mempool took it: a proposal reads no row's text outside the
        /// full checks and the closing passes over what it took (Transaction.TextReadForTests, counted where
        /// TransactionData.ProposingOutsideTheChecks). Also with the contract read rules in force (the readers' order) and a
        /// block after the one the facts were read in.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AProposal_ReadsNoRowsTextOutsideItsChecks(bool readRules, bool aBlockLater)
        {
            var prior = (Globals.ContractBlockReadBudgetHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight, Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight);
            if (readRules)
                Globals.ContractBlockReadBudgetHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = 1;
            try { await EveryTypeOnce(aBlockLater); }
            finally { (Globals.ContractBlockReadBudgetHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight, Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight) = prior; }
        }

        private async Task EveryTypeOnce(bool aBlockLater)
        {
            var now = TimeUtil.GetTime();
            foreach (var type in Enum.GetValues<TransactionType>())
                foreach (var data in new[]
                {
                    JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = "xAddr", RecoverySigScript = "s", SignatureTime = now }),
                    JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = "abc:1", ToAddress = "xTo", Pad = new string('p', 3_000) } }),
                    JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = "def:1", Amount = 1M, Pad = Enumerable.Repeat(0, 1_000) }),
                })
                {
                    var r = NewReserve();
                    var tx = Sign(new Transaction
                    {
                        FromAddress = type == TransactionType.RESERVE ? r.Address : Funded().Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub),
                        Amount = 0.0M, Nonce = 0, TransactionType = type, Data = data, UnlockTime = TimeUtil.GetReserveTime(),
                    }, r.Vault, now - 100);
                    Pooled(tx);
                    CandidateFacts.Of(tx);
                }
            // Evidence of a double vote that the lanes' order takes first (MempoolSizeUtility.TakeEvidence): its signer and kind in its facts.
            var signer = Funded();
            string Voted(string target) => new FinalityVote
            {
                ChainId = "a-chain:0", SourceEpoch = 1, SourceHash = new string('1', 64),
                TargetEpoch = 2, TargetHash = target, TargetCommitment = new string('c', 64), Voter = signer.Address,
            }.Text;
            var evidence = Sign(new Transaction
            {
                FromAddress = signer.Address, ToAddress = signer.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.VALIDATOR_EVIDENCE,
                Data = JsonConvert.SerializeObject(new
                {
                    Signer = signer.Address, Kind = SlashingEvidence.FinalityDoubleKind,
                    A = new { Text = Voted(new string('a', 64)), Signature = "a" }, B = new { Text = Voted(new string('b', 64)), Signature = "b" },
                }),
            }, (signer.Key, signer.Pub), now - 100);
            Pooled(evidence);
            Assert.Equal((signer.Address, SlashingEvidence.FinalityDoubleKind), (CandidateFacts.Of(evidence).Evidence?.Signer, CandidateFacts.Of(evidence).Evidence?.Kind));
            Assert.Contains(new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock?.Hash).Order(MempoolSizeUtility.Lane.Priority), t => t.Hash == evidence.Hash);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var where = new List<string>();
            Transaction.TextReadForTests = () =>
            {
                if (!TransactionData.ProposingOutsideTheChecks) return;
                lock (where) where.Add(string.Join(" < ", new System.Diagnostics.StackTrace().GetFrames().Skip(2)
                    .Select(f => f.GetMethod()).Where(m => m?.DeclaringType?.Namespace?.StartsWith("VerifiedXCore") == true && m.DeclaringType.Namespace != "VerifiedXCore.Tests")
                    .Take(9).Select(m => $"{m!.DeclaringType!.Name}.{m.Name}")));
            };
            if (aBlockLater) Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1, Hash = "a block later" };
            try { await TransactionData.ProcessTxPool(); }
            finally { Transaction.TextReadForTests = null; }

            // The one read allowed: the lanes' order sizes each evidence it reaches by its whole row (MempoolSizeUtility.TakeEvidence),
            // once for each, here the one double vote.
            var sizing = where.Count(w => w.StartsWith("MempoolSizeUtility.TakeEvidence", StringComparison.Ordinal));
            var elsewhere = where.Where(w => !w.StartsWith("MempoolSizeUtility.TakeEvidence", StringComparison.Ordinal)).ToList();
            Assert.True(elsewhere.Count == 0, $"{elsewhere.Count} reads: " + string.Join(" | ", elsewhere.GroupBy(w => w).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} x {g.Key}")));
            Assert.Equal(1, sizing);
        }

        [Fact]
        public async Task AfterARestart_ACallbackWaitsUntilItsReservesOtherCallHasBeenRead()
        {
            var callback = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600);
            var recovery = Recover(_owner, 1);
            Pooled(callback);
            Pooled(recovery);
            var payment = OtherSend(0);
            Pooled(payment);
            CandidateFacts.ForgetAllForTests();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            CandidateFacts.Note(payment);
            var clock = 0L;
            var prior = (TransactionData.ProposalMilliseconds, CandidateFacts.ReadingForTests);
            try
            {
                TransactionData.ProposalMilliseconds = () => Interlocked.Read(ref clock);
                CandidateFacts.ReadingForTests = _ => Interlocked.Add(ref clock, MempoolSizeUtility.FactsReadMsPerProposal);
                var first = await TransactionData.ProcessTxPool();
                Assert.True(CandidateFacts.Holds(callback.Hash));
                Assert.False(CandidateFacts.Holds(recovery.Hash));
                Assert.Contains(first, t => t.Hash == payment.Hash);
                Assert.DoesNotContain(first, t => t.Hash == callback.Hash);
                Assert.True(InPool(callback) && InPool(recovery));
                var second = await TransactionData.ProcessTxPool();
                Assert.Contains(second, t => t.Hash == recovery.Hash);
                Assert.DoesNotContain(second, t => t.Hash == callback.Hash);
            }
            finally { (TransactionData.ProposalMilliseconds, CandidateFacts.ReadingForTests) = prior; }
        }

        /// <summary>
        /// After a restart the pool holds rows whose facts are not read yet. A proposal reads some of them, for at most
        /// MempoolSizeUtility.FactsReadMsPerProposal of its clock, finality votes, attestations and exit controls first and then
        /// the oldest; the rest do not compete and wait for the next proposal, which reads more. A row read is not read again.
        /// </summary>
        [Fact]
        public async Task AfterARestart_AProposalReadsSomeRowsFactsAndTheRestWait()
        {
            var clock = 0L;
            var (priorClock, priorRead) = (TransactionData.ProposalMilliseconds, CandidateFacts.ReadingForTests);
            try
            {
                var now = TimeUtil.GetTime();
                var rows = Enumerable.Range(0, 60).Select(i => Paying(Funded(), now - 600 + i)).ToList();
                foreach (var tx in rows) Pooled(tx);
                CandidateFacts.ForgetAllForTests(); // as after a restart
                MempoolEvictionUtility.InvalidateAdmissionStats();
                TransactionData.ProposalMilliseconds = () => Interlocked.Read(ref clock);
                CandidateFacts.ReadingForTests = _ => Interlocked.Add(ref clock, MempoolSizeUtility.FactsReadMsPerProposal / 20); // 20 a proposal
                var before = CandidateFacts.ReadsForTests;

                var first = await TransactionData.ProcessTxPool();

                var readFirst = CandidateFacts.ReadsForTests - before;
                Assert.InRange(readFirst, 20, 21);
                Assert.All(first, t => Assert.Contains(t.Hash, rows.Take((int)readFirst).Select(r => r.Hash))); // the oldest, read
                Assert.All(rows.Skip((int)readFirst), r => Assert.True(InPool(r))); // waiting, not dropped
                foreach (var t in first) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash);
                var second = await TransactionData.ProcessTxPool();
                Assert.InRange(CandidateFacts.ReadsForTests - before, 40, 42);
                Assert.NotEmpty(second);
            }
            finally { (TransactionData.ProposalMilliseconds, CandidateFacts.ReadingForTests) = (priorClock, priorRead); }
        }

        /// <summary>
        /// The start-up read of the pool's facts (MempoolCleanupService.ReadPoolFacts) reads, a pass at a time inside
        /// DbBackgroundWork, the facts of every row the pool kept, until none is left.
        /// </summary>
        [Fact]
        public void TheStartUpRead_ReadsEveryRowsFacts()
        {
            var now = TimeUtil.GetTime();
            var rows = Enumerable.Range(0, 30).Select(i => Paying(Funded(), now - 600 + i)).ToList();
            foreach (var tx in rows) Pooled(tx);
            CandidateFacts.ForgetAllForTests();
            Assert.DoesNotContain(rows, r => CandidateFacts.Holds(r.Hash));
            var passes = 0;
            while (MempoolCleanupService.ReadPoolFacts() is var left && left != 0) { Assert.True(left > 0); Assert.True(++passes < 30); }
            Assert.All(rows, r => Assert.True(CandidateFacts.Holds(r.Hash)));
        }

        /// <summary>
        /// A row's facts read its text once for each way it is read (an array, which text that is an object is found not to be at its first
        /// character, an object, an object whose dates stay text, a token, and the scan for text written as a date that no date can
        /// hold), however many facts ask for it: a dense row of any kind is read at most five times (TextReads), where each fact parsed it again before.
        /// </summary>
        [Fact]
        public void ARowsFacts_ReadItsTextOnceForEachWayItIsRead()
        {
            var pad = Enumerable.Repeat(0, 14_000);
            foreach (var (type, data) in new[]
            {
                (TransactionType.TX, JsonConvert.SerializeObject(new { Pad = pad })),
                (TransactionType.FTKN_TX, JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = "abc:1", Amount = 1M, Pad = pad })),
                (TransactionType.RESERVE, JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = "xA", Pad = pad })),
                (TransactionType.NFT_TX, JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = "abc:1", Pad = pad } })),
            })
            {
                var tx = new Transaction { Hash = Guid.NewGuid().ToString("N"), FromAddress = "xA", ToAddress = "xB", TransactionType = type, Data = data, Timestamp = 1 };
                var (parsed, asked) = (TextReads.ParsesForTests, TextReads.AskedForTests);
                CandidateFacts.Of(tx);
                Assert.True(TextReads.AskedForTests - asked > 3, $"{type}: asked {TextReads.AskedForTests - asked}");
                Assert.InRange(TextReads.ParsesForTests - parsed, 1, 5);
            }
        }

        /// <summary>
        /// Payments with dense Data of 28 KB, older than five honest payments, each full check costing 69 ms: three times what a
        /// dense payment's full check measured once its text is read once a way (23 ms). The payments lane's room is used before
        /// its time, so the five are proposed beside some of the dense ones, in arrival order and with no order of their own.
        /// </summary>
        [Fact]
        public async Task DensePaymentsAhead_AtThreeTimesTheirMeasuredCheck_LeaveTheHonestOnesTheirPlaces()
        {
            using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: 69, removalMs: 1);
            var now = TimeUtil.GetTime();
            var dense = Enumerable.Range(0, 120).Select(i => Paying(Funded(), now - 3000 + i, 28_000)).ToList();
            foreach (var tx in dense) { Pooled(tx); CandidateFacts.Note(tx); }
            var honest = Enumerable.Range(0, 5).Select(i => OtherSend(i)).ToList();
            foreach (var p in honest) Assert.True(await PeerTakes(p));
            MempoolEvictionUtility.InvalidateAdmissionStats();

            var chosen = await TransactionData.ProcessTxPool();

            Assert.All(honest, h => Assert.Contains(chosen, c => c.Hash == h.Hash));
            Assert.Contains(chosen, c => dense.Any(d => d.Hash == c.Hash));
        }

        /// <summary>
        /// The mempool reads a row's facts before it takes its admission lock, so a dense row holds up no other admission: one a
        /// peer relays, and one submitted raw to this node (TransactionData.AdmitSubmitted, the raw routes' way in).
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AdmissionReadsARowsFacts_OutsideItsLock(bool raw)
        {
            var underLock = new List<bool>();
            var prior = CandidateFacts.ReadingForTests;
            CandidateFacts.ReadingForTests = _ => { lock (underLock) underLock.Add(System.Threading.Monitor.IsEntered(MempoolEvictionUtility.AdmitLock)); };
            var tx = Paying(Funded(), TimeUtil.GetTime() - 10, 20_000);
            try
            {
                if (raw) Assert.True((await TransactionData.AdmitSubmitted(tx, async () => (await TransactionValidatorService.VerifyTX(tx)) is (false, var why) ? why : null)).Added);
                else Assert.True(await PeerTakes(tx));
            }
            finally { CandidateFacts.ReadingForTests = prior; }
            Assert.NotEmpty(underLock);
            Assert.DoesNotContain(true, underLock);
        }

        /// <summary>A row the upkeep removes from the pool takes its facts, its waiting mark among them, with it.</summary>
        [Fact]
        public void ARowTheUpkeepRemoves_TakesItsFactsAndItsMarkWithIt()
        {
            var old = Paying(Funded(), TimeUtil.GetTime() - Globals.MaxTxAgeSeconds - 600);
            Pooled(old);
            CandidateFacts.Of(old).WaitedAt = CandidateFacts.TipNow();
            MempoolEvictionUtility.CleanupMempool();
            Assert.False(InPool(old));
            Assert.False(CandidateFacts.Holds(old.Hash));
        }

        /// <summary>
        /// The largest honest burn attestation (131,711 bytes, 512 seats) has room ahead of the Recover()s, beside 60 Recover()s of
        /// 4 KB and the other lanes full to the corners (room only).
        /// </summary>
        [Fact]
        public void TheLargestBurnAttestation_HasRoomBesideManyRecovers()
        {
            var now = TimeUtil.GetTime();
            Transaction Raw(TransactionType type, string from, string data)
            {
                var t = new Transaction { FromAddress = from, ToAddress = "RTo", Amount = 0M, Fee = 0M, Nonce = 0, Timestamp = now - 20, TransactionType = type, TransactionRating = TransactionRating.A, Signature = new string('s', 200), Data = data, Id = LiteDB.ObjectId.NewObjectId() };
                t.Build();
                return t;
            }
            var burn = Raw(TransactionType.VBTC_V2_BURN_ATTESTATION, "Attest", "");
            burn.Data = new string('b', 131_711 - (int)MempoolSizeUtility.CandidateBytes(burn));
            burn.Build();
            Assert.InRange(MempoolSizeUtility.CandidateBytes(burn), 131_600, 131_800);
            var rows = new List<Transaction> { burn };
            for (var i = 0; i < 60; i++) rows.Add(Raw(TransactionType.RESERVE, "xRBX" + i, JsonConvert.SerializeObject(new { Function = "Recover()", Pad = new string('p', 4000) })));
            for (var i = 0; i < 60; i++)
            {
                rows.Add(Raw(TransactionType.TX, "RP" + i, new string('p', 20000)));
                rows.Add(Raw(TransactionType.FTKN_TX, "RR" + i, JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = "u" + i, Pad = new string('p', 20000) })));
            }
            Assert.Contains(new MempoolSizeUtility.BlockCut(rows, "seed").First(), t => t.Hash == burn.Hash);
        }

        /// <summary>
        /// Votes, burn attestations and exit controls come ahead of the Recover()s, within their share of the priority lane's part
        /// (MempoolSizeUtility.AheadOfRecoversLeastBytes or half the part): two burn attestations that together fill the part do not take the room
        /// of a Recover() waiting behind them, with the other lanes full (room only).
        /// </summary>
        [Fact]
        public void BurnAttestationsAhead_KeepWithinTheirShare_AndLeaveTheRecoversRoom()
        {
            var now = TimeUtil.GetTime();
            Transaction Raw(TransactionType type, string from, string data)
            {
                var t = new Transaction { FromAddress = from, ToAddress = "RTo", Amount = 0M, Fee = 0M, Nonce = 0, Timestamp = now - 20, TransactionType = type, TransactionRating = TransactionRating.A, Signature = new string('s', 200), Data = data, Id = LiteDB.ObjectId.NewObjectId() };
                t.Build();
                return t;
            }
            var rows = Enumerable.Range(0, 2).Select(i => Raw(TransactionType.VBTC_V2_BURN_ATTESTATION, "Attest", new string((char)('a' + i), 130_440))).ToList();
            Assert.True(rows.Sum(MempoolSizeUtility.CandidateBytes) > MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Priority) - 2_000);
            var recover = Raw(TransactionType.RESERVE, "xRBXowner", JsonConvert.SerializeObject(new { Function = "Recover()", Pad = new string('p', 8_000) })); // more than the cut's rounding leaves
            rows.Add(recover);
            for (var i = 0; i < 700; i++) // the other lanes full to the corners, in small rows: no room left over for the priority lane
            {
                rows.Add(Raw(TransactionType.TX, "RP" + i, new string('p', 1_200)));
                rows.Add(Raw(TransactionType.FTKN_TX, "RR" + i, JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = "u" + i, Pad = new string('p', 1_200) })));
            }
            var first = new MempoolSizeUtility.BlockCut(rows, "seed").First();
            Assert.Contains(first, t => t.Hash == recover.Hash);
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER)]
        public void ValidatorRows_ShareTheLimitAheadOfRecoveries(TransactionType type)
        {
            const long size = 4096;
            const MempoolSizeUtility.Lane priority = MempoolSizeUtility.Lane.Priority;
            var part = MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, priority);
            var share = Math.Max(part / 2, MempoolSizeUtility.AheadOfRecoversLeastBytes);
            var rows = Enumerable.Range(0, (int)(share / size)).Select(i => new Transaction
            {
                TransactionType = i == 0 ? TransactionType.FINALITY_VOTES : type, FromAddress = "R" + i
            }).ToList();
            var budget = new MempoolSizeUtility.LaneBudget();
            budget.Holds(rows, _ => priority, _ => size);
            var ahead = MempoolSizeUtility.AheadOfRecovers(rows[^1]);
            Assert.False(budget.HasRoom(priority, size, ownPart: true, aheadOfRecovers: ahead));
            Assert.True(budget.HasRoom(priority, 8 * 1024, ownPart: true)); // A recovery still fits.
            Assert.True(budget.HasRoom(priority, size, ownPart: false, aheadOfRecovers: ahead));
        }

        /// <summary>A row its full check refuses leaves the pool, and its facts with it.</summary>
        [Fact]
        public async Task ARowThatLeavesThePool_LeavesItsFactsToo()
        {
            var sender = Funded(10M);
            var tx = Paying(sender, TimeUtil.GetTime() - 10);
            Assert.True(await PeerTakes(tx));
            Assert.True(CandidateFacts.Holds(tx.Hash));
            var row = StateData.GetSpecificAccountStateTrei(sender.Address)!;
            row.Balance = 0M; // it can no longer be paid
            StateData.GetAccountStateTrei().UpdateSafe(row);
            await TransactionData.ProcessTxPool();
            Assert.False(InPool(tx));
            Assert.False(CandidateFacts.Holds(tx.Hash));
        }

        /// <summary>The facts of a row gone from the pool by any route are dropped when the next proposal starts.</summary>
        [Fact]
        public async Task TheFactsOfARowGoneByAnyRoute_AreDroppedByTheNextProposal()
        {
            var tx = Paying(Funded(), TimeUtil.GetTime() - 10);
            Assert.True(await PeerTakes(tx));
            TransactionData.GetPool().DeleteManySafe(x => x.Hash == tx.Hash); // not through the mempool's own removal
            Assert.True(CandidateFacts.Holds(tx.Hash));
            await TransactionData.ProcessTxPool();
            Assert.False(CandidateFacts.Holds(tx.Hash));
        }

        /// <summary>
        /// A transfer or withdrawal request drawing on several vaults, as the wallet's own builders write it (Inputs[].SCUID),
        /// takes its turns in each vault it draws on, read as its full check reads them; in its facts its text is read once.
        /// </summary>
        [Fact]
        public void TransfersAndWithdrawalsOfManyVaults_TakeTheirTurnsInEachVaultTheyDrawOn()
        {
            var height = Globals.LastBlock.Height + 1;
            var (a, b) = ("0123456789abcdef0123456789abcd01:1790600001", "0123456789abcdef0123456789abcd02:1790600002");
            var transfer = new Transaction
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = "xHolder", ToAddress = "xTo", TransactionType = TransactionType.VBTC_V2_TRANSFER, Timestamp = 1,
                Data = VerifiedXCore.Bitcoin.Services.VBTCService.BuildMultiTransferTxData("xHolder", "xTo", 0.3M,
                    new List<VerifiedXCore.Bitcoin.Models.VBTCV2MultiTransferInput> { new() { SCUID = a, Amount = 0.1M }, new() { SCUID = b, Amount = 0.2M } }),
            };
            var withdrawal = new Transaction
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = "xHolder", ToAddress = "xTo", TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, Timestamp = 1,
                Data = VerifiedXCore.Bitcoin.Services.VBTCService.BuildMultiWithdrawalTxData("xHolder", "bc1qexample", 0.3M, 5,
                    new List<VerifiedXCore.Bitcoin.Models.VBTCV2MultiWithdrawalInput> { new() { SCUID = b, Amount = 0.2M }, new() { SCUID = a, Amount = 0.1M } }),
            };
            Assert.Equal(new[] { a, b }, MempoolSizeUtility.GroupsOf(transfer, height));
            Assert.Equal(new[] { b, a }, MempoolSizeUtility.GroupsOf(withdrawal, height));
            Assert.Equal(new[] { a, b }, CandidateFacts.Of(transfer).Groups);
        }

        /// <summary>
        /// A payment that waited for a reason of its own (its Data reads as Mint() of a contract a waiting call names) is marked
        /// and goes behind its lane's others. The call leaves, and 100 new payments come each block while the lane has time for
        /// 20 checks: one look in MempoolSizeUtility.MarkedRowsLookEvery goes to the marked rows, so it is taken in the first
        /// proposal after its reason went, within 8 looks of the lane.
        /// </summary>
        [Fact]
        public async Task AMarkedRow_IsReachedAgain_WhileNewRowsKeepComing()
        {
            var prior = Globals.TypeDefinedFieldsHeight;
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            try
            {
                var now = TimeUtil.GetTime();
                Transaction Pay(long at, object? data = null)
                {
                    var from = Funded();
                    var tx = new Transaction { FromAddress = from.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX, Timestamp = at, Data = data == null ? null : JsonConvert.SerializeObject(data) };
                    tx.Fee = FeeCalcService.CalculateTXFee(tx);
                    tx.Build();
                    tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
                    tx.TransactionRating = TransactionRating.A;
                    return tx;
                }
                var call = TokenCall(Funded(), "0123456789abcdef0123456789abcd77:1790600001", "xSomeone", now - 500, TransactionType.NFT_TX, "Transfer()", asArray: true);
                var waiting = Pay(now - 400, new[] { new { Function = "Mint()", ContractUID = "0123456789abcdef0123456789abcd77:1790600001" } });
                foreach (var tx in new[] { call, waiting }) { Pooled(tx); CandidateFacts.Note(tx); }
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var first = await TransactionData.ProcessTxPool();
                Assert.DoesNotContain(first, t => t.Hash == waiting.Hash);
                Assert.NotNull(CandidateFacts.Of(waiting).WaitedAt); // marked: it waits for the call

                TransactionData.GetPool().DeleteManySafe(x => x.Hash == call.Hash); // the call leaves: the reason is gone
                Assert.True((await TransactionValidatorService.VerifyTX(waiting)).Item1); // valid now
                using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, MempoolSizeUtility.Lane.Payments) / 20, removalMs: 1);
                for (var block = 1; block <= 3; block++)
                {
                    foreach (var tx in Enumerable.Range(0, 100).Select(i => Pay(now - 100 + i))) { Pooled(tx); CandidateFacts.Note(tx); }
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                    Globals.LastBlock = new Block { Height = Globals.LastBlock.Height, Hash = $"after the call {block}" };
                    var chosen = await TransactionData.ProcessTxPool();
                    if (chosen.Any(t => t.Hash == waiting.Hash)) { Assert.Equal(1, block); return; }
                    foreach (var t in chosen) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash);
                }
                Assert.True(false, "the marked payment was not taken");
            }
            finally { Globals.TypeDefinedFieldsHeight = prior; }
        }

        /// <summary>
        /// Every part of a proposal used up on a slow machine's clock: facts to read for rows kept over a restart (50 ms each),
        /// prechecks (5 ms), full checks (400 ms), removals of dead rows (25 ms), in every lane. The whole proposal, counted from its
        /// start, takes no more than MempoolSizeUtility.MostProposalMs (8 s of the 12 s block) and the one step under way at a limit.
        /// With a load of the pool that takes 6 s, the lanes still have half their time when the checks' deadline comes, and the
        /// deadline ends them. With bridge locks naming one lock id beside the payments, all held but one, the clock also counts
        /// the time that passes, so the closing passes and the held rows offered again take theirs.
        /// </summary>
        [Theory]
        [InlineData(0, 0)]
        [InlineData(6_000, 0)]
        [InlineData(0, 300)]
        public async Task AProposalWithEveryPartUsedUp_EndsWithinItsWholeTime(long loadMs, int heldLocks)
        {
            var (priorClaim, priorLoaded) = (Globals.BridgeLockIdClaimHeight, TransactionData.LoadedForTests);
            try
            {
                var now = TimeUtil.GetTime();
                var rows = new List<Transaction>();
                rows.AddRange(Enumerable.Range(0, 400).Select(i => Paying(Funded(), now - Globals.MaxTxAgeSeconds - 400 + i))); // dead
                rows.AddRange(Enumerable.Range(0, 200).Select(i => Paying(Funded(), now - 300 + i)));
                rows.AddRange(Enumerable.Range(0, 60).Select(i => Recover(NewReserve(), 0, timestamp: now - 200 + i)));
                if (heldLocks > 0)
                {
                    Globals.BridgeLockIdClaimHeight = 1;
                    var locks = LocksOfOneId(heldLocks + 1, now - 250);
                    var (lockOk, lockWhy) = await TransactionValidatorService.VerifyTX(locks[0]);
                    Assert.True(lockOk, lockWhy); // each alone a valid lock
                    rows.AddRange(locks); // seen before the token calls: the rest lane's first turn is the vault's
                }
                rows.AddRange(Enumerable.Range(0, 60).Select(i => TokenCall(Funded(), "0123456789abcdef0123456789abcd5" + (i % 10) + ":1790600001", "xSomeone", now - 100 + i)));
                foreach (var tx in rows) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); } // counted, so each removal costs its time
                foreach (var tx in rows.Where((_, i) => i % 20 == 0)) CandidateFacts.Forget(tx.Hash); // some kept over a restart: their facts to read
                MempoolEvictionUtility.InvalidateAdmissionStats();
                using var slow = SlowRemovalsAndChecks(precheckMs: 5, fullCheckMs: 400, removalMs: 25, factsMs: 50);
                var slowClock = TransactionData.ProposalMilliseconds;
                var loaded = 0L;
                var passing = System.Diagnostics.Stopwatch.StartNew();
                TransactionData.ProposalMilliseconds = () => slowClock() + Interlocked.Read(ref loaded) + (heldLocks > 0 ? passing.ElapsedMilliseconds : 0);
                TransactionData.LoadedForTests = () => Interlocked.Add(ref loaded, loadMs);
                var start = TransactionData.ProposalMilliseconds();
                var chosen = await TransactionData.ProcessTxPool();
                var took = TransactionData.ProposalMilliseconds() - start;
                Assert.NotEmpty(chosen); // within the bound, something is still proposed
                Assert.True(took <= MempoolSizeUtility.MostProposalMs + 400, $"{took} ms");
                Assert.Equal(Globals.BlockTime * 2 / 3, MempoolSizeUtility.MostProposalMs);
                if (heldLocks > 0)
                    Assert.Single(chosen, t => t.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK); // one lock of the id; the others held
            }
            finally { (Globals.BridgeLockIdClaimHeight, TransactionData.LoadedForTests) = (priorClaim, priorLoaded); }
        }

        /// <summary>Signed bridge locks of <paramref name="count"/> holders of one vault's vBTC, each naming the same lock id.</summary>
        private static List<Transaction> LocksOfOneId(int count, long timestamp)
        {
            const string vault = "wholetime:1";
            var contract = new SmartContractStateTrei
            {
                SmartContractUID = vault, OwnerAddress = "xContractOwnerNotAHolder000000001", ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX>(),
            };
            var locks = new List<Transaction>();
            for (var i = 0; i < count; i++)
            {
                var holder = Funded(100M);
                contract.SCStateTreiTokenizationTXes.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = holder.Address, Amount = 1.0M });
                var tx = new Transaction
                {
                    Timestamp = timestamp + i, FromAddress = holder.Address, ToAddress = holder.Address, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                    Data = JsonConvert.SerializeObject(new
                    {
                        Function = "VBTCBridgeLock()", ContractUID = vault, LockId = "one-lock-id", Amount = 0.0003M, AmountSats = 30_000,
                        EvmDestination = "0x" + new string('1', 40),
                    }),
                };
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, holder.Key, holder.Pub);
                locks.Add(tx);
            }
            SmartContractStateTrei.SaveSmartContract(contract);
            return locks;
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task MarkedPayments_TheEarlierPaymentGetsTheBalanceAfterTheCallLeaves(bool measured, bool waitForCall)
        {
            var prior = Globals.TypeDefinedFieldsHeight;
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            try
            {
                var now = TimeUtil.GetTime();
                var sender = Funded(10M);
                const string uid = "0123456789abcdef0123456789abcd77:1790600001";
                var earlier = Paying(sender, now - 400);
                var later = Paying(sender, now - 300);
                if (waitForCall)
                {
                    earlier.Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid } });
                    earlier.Fee = FeeCalcService.CalculateTXFee(earlier);
                    earlier.Build();
                    earlier.Signature = SignatureService.CreateSignature(earlier.Hash, sender.Key, sender.Pub);
                    var call = TokenCall(Funded(), uid, "xSomeone", now - 500, TransactionType.NFT_TX, "Transfer()", asArray: true);
                    foreach (var tx in new[] { call, earlier }) { Pooled(tx); CandidateFacts.Note(tx); }
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                    Assert.DoesNotContain(await TransactionData.ProcessTxPool(), tx => tx.Hash == earlier.Hash);
                    Assert.NotNull(CandidateFacts.Of(earlier).WaitedAt);
                    TransactionData.GetPool().DeleteManySafe(tx => tx.Hash == call.Hash);
                    Pooled(later);
                    CandidateFacts.Note(later);
                }
                else
                {
                    // Both payments waited. The later one arrived first, but the sender's rating and date order still applies.
                    foreach (var tx in new[] { later, earlier })
                    {
                        Pooled(tx);
                        CandidateFacts.Note(tx);
                        CandidateFacts.Of(tx).WaitedAt = "a previous proposal";
                    }
                }
                // A confirmed debit leaves room for either payment on its own.
                var account = StateData.GetSpecificAccountStateTrei(sender.Address)!;
                account.Balance = 1.5M;
                StateData.GetAccountStateTrei().UpdateSafe(account);
                Assert.True(earlier.Amount + earlier.Fee <= account.Balance && later.Amount + later.Fee <= account.Balance);
                Assert.True(earlier.Amount + later.Amount > account.Balance);
                var fresh = Enumerable.Range(0, 10).Select(i => Paying(Funded(), now - 100 + i)).ToList();
                foreach (var tx in fresh) { Pooled(tx); CandidateFacts.Note(tx); }
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var lane = MempoolSizeUtility.Lane.Payments;
                var cut = LaneOrder(lane);
                Assert.Equal(2, cut.Count(h => h == earlier.Hash || h == later.Hash));
                using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: measured ? MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 8 : 1);
                // Closing passes may rearrange the approved rows. Observe offers before that happens.
                var offers = new List<string>();
                var tick = TransactionData.PrecheckingForTests;
                TransactionData.PrecheckingForTests = tx => { tick?.Invoke(tx); offers.Add(tx.Hash); };
                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToList();
                Assert.Contains(earlier.Hash, chosen);
                Assert.DoesNotContain(later.Hash, chosen);
                Assert.True(InPool(later));
                Assert.True(cut.IndexOf(earlier.Hash) < cut.IndexOf(later.Hash));
                Assert.Equal(MempoolSizeUtility.MarkedRowsLookEvery - 1, offers.IndexOf(earlier.Hash));
                Assert.DoesNotContain(later.Hash, offers.Take(MempoolSizeUtility.MarkedRowsLookEvery));
            }
            finally { Globals.TypeDefinedFieldsHeight = prior; }
        }

        /// <summary>
        /// Rows marked as ones that waited are reached in the order this node saw them: with time for one look at the marked rows,
        /// the one seen first is taken and the one seen after it waits, though its place puts it ahead in the lane's order.
        /// </summary>
        [Fact]
        public async Task MarkedRows_AreReachedInTheOrderThisNodeSawThem()
        {
            var now = TimeUtil.GetTime();
            var fresh = Enumerable.Range(0, 40).Select(i => Paying(Funded(), now - 100 + i)).ToList();
            var seenFirst = Paying(Funded(), now - 200);
            var seenAfter = Paying(Funded(), now - 300); // dated earlier
            foreach (var tx in fresh.Append(seenFirst).Append(seenAfter)) { Pooled(tx); CandidateFacts.Note(tx); }
            foreach (var tx in new[] { seenFirst, seenAfter }) CandidateFacts.Of(tx).WaitedAt = "an earlier tip";
            MempoolEvictionUtility.InvalidateAdmissionStats();
            // A tip whose hash gives the one seen after a place ahead of the one seen first in the lane's order.
            for (var n = 0; ; n++)
            {
                Globals.LastBlock = new Block { Height = Gate + 1, Hash = $"tip{n}" };
                var order = new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock.Hash).Order(MempoolSizeUtility.Lane.Payments).Select(t => t.Hash).ToList();
                if (order.IndexOf(seenAfter.Hash) < order.IndexOf(seenFirst.Hash)) break;
            }
            using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: MempoolSizeUtility.ProposalTimeMs / 10, removalMs: 1); // about ten checks
            var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToList();
            Assert.Contains(seenFirst.Hash, chosen);
            Assert.DoesNotContain(seenAfter.Hash, chosen);
        }

        /// <summary>
        /// Each attestation kind's most size holds on both sides, one character apart: a re-key, a payment booking, an exit control,
        /// finality votes and a burn attestation one over its most are refused by a mempool and a proposal for their size, and at
        /// their most are not (text that does not read is not judged for its form here).
        /// </summary>
        [Fact]
        public void EachAttestationKind_IsRefusedOneCharacterOverItsMostSize()
        {
            var height = Globals.LastBlock.Height + 1;
            foreach (var type in new[] { TransactionType.VBTC_V2_VAULT_REKEY, TransactionType.VBTC_V2_PAYMENT_BOOKED, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL,
                         TransactionType.FINALITY_VOTES, TransactionType.VBTC_V2_BURN_ATTESTATION })
            {
                var most = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.MostDataChars(new Transaction { TransactionType = type, Data = "x" })!.Value;
                string? At(int n) => VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.FormRefusal(new Transaction { TransactionType = type, Data = new string('x', n) }, height);
                Assert.Null(At(most));
                Assert.Contains("at most", At(most + 1));
            }
        }

        /// <summary>
        /// A restart: the stores are closed and opened again over the same files, the facts are gone with the process, and the
        /// start-up runs as a node's does (StartupService.ClearStaleMempool, then the start-up read of the pool's facts). A row
        /// past its hour is cleaned, the others keep their places, their facts are read again before the first proposal, and
        /// that proposal takes the payments and reads no row's text outside its checks.
        /// </summary>
        [Fact]
        public async Task AfterARestartOverTheSameStores_TheStartUpCleansAndReadsThePool_BeforeTheFirstProposal()
        {
            var now = TimeUtil.GetTime();
            var payments = Enumerable.Range(0, 5).Select(i => OtherSend(i)).ToList();
            foreach (var p in payments) Assert.True(await PeerTakes(p));
            var old = Paying(Funded(), now - Globals.MaxTxAgeSeconds - 900);
            Pooled(old);

            DbContext.CloseDB();
            CandidateFacts.ForgetAllForTests(); // the process's memory goes with it
            DbContext.Initialize();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            await StartupService.ClearStaleMempool();
            Assert.False(InPool(old));
            Assert.All(payments, p => Assert.True(InPool(p)));
            while (MempoolCleanupService.ReadPoolFacts() is var left && left > 0) { }
            Assert.All(payments, p => Assert.True(CandidateFacts.Holds(p.Hash)));

            var outside = 0;
            Transaction.TextReadForTests = () => { if (TransactionData.ProposingOutsideTheChecks) Interlocked.Increment(ref outside); };
            List<Transaction> chosen;
            try { chosen = await TransactionData.ProcessTxPool(); }
            finally { Transaction.TextReadForTests = null; }
            Assert.All(payments, p => Assert.Contains(chosen, c => c.Hash == p.Hash));
            Assert.Equal(0, outside);
        }

        /// <summary>
        /// The other way round: a reconcile of the reserve's wallet has read its figures, and this node's own Recover() is sent
        /// whole before the reconcile saves them. The reconcile's figures, read before the send, would put the fee back; it sees
        /// the send and works the figures out again, so the fee is off once.
        /// </summary>
        [Fact]
        public async Task ASendDuringAReconcile_LeavesTheFeeTakenOffOnce()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = state.Balance, LockedBalance = state.LockedBalance });
            var recover = Recover(_owner, 0);
            recover.TransactionRating = TransactionRating.A;
            recover.TransactionStatus = TransactionStatus.Pending;
            var (read, letGo, once) = (new TaskCompletionSource(), new TaskCompletionSource(), 0);
            var prior = TransactionData.BeforeReconcileSaveForTests;
            TransactionData.BeforeReconcileSaveForTests = async () =>
            {
                if (Interlocked.Exchange(ref once, 1) == 1) return; // the first reconcile only
                read.SetResult();
                await letGo.Task;
            };
            try
            {
                var reconcile = Task.Run(() => TransactionData.ReconcileReserveWallet(_owner.Address));
                await read.Task;                                    // it has read the figures
                await TransactionData.SubmitOwnRecover(recover);    // the whole send meanwhile
                letGo.SetResult();
                await reconcile;
            }
            finally { TransactionData.BeforeReconcileSaveForTests = prior; }
            Assert.True(InPool(recover));
            Assert.Equal(state.Balance - recover.Fee, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
        }

        /// <summary>
        /// Two reconciles of one reserve at once: the first has read the state and is held before its save, a block credits the
        /// reserve and its own reconcile runs, and the first is let go last. They run one at a time, so the second reads the
        /// state after the first has saved, and the credited balance stands.
        /// </summary>
        [Fact]
        public async Task TwoReconcilesAtOnce_LeaveTheNewerBalance()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = state.Balance, LockedBalance = state.LockedBalance });
            var (read, letGo, once) = (new TaskCompletionSource(), new TaskCompletionSource(), 0);
            var prior = TransactionData.BeforeReconcileSaveForTests;
            TransactionData.BeforeReconcileSaveForTests = async () =>
            {
                if (Interlocked.Exchange(ref once, 1) == 1) return; // the first reconcile only
                read.SetResult();
                await letGo.Task;
            };
            try
            {
                var first = Task.Run(() => TransactionData.ReconcileReserveWallet(_owner.Address));
                await read.Task;                                    // it has read the state
                state.Balance += 5M;                                // a block credits the reserve
                StateData.GetAccountStateTrei().UpdateSafe(state);
                var second = Task.Run(() => TransactionData.ReconcileReserveWallet(_owner.Address)); // the block's own reconcile
                await Task.WhenAny(second, Task.Delay(1_000));      // run alone, it would save now
                letGo.SetResult();                                  // the first is let go last
                await first;
                await second;
            }
            finally { TransactionData.BeforeReconcileSaveForTests = prior; }
            Assert.Equal(state.Balance, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
        }

        /// <summary>
        /// This node's own CallBack() of a reserve payment still waits when the reserve's Recover() is mined, which recovers the
        /// payment and leaves the reserve nothing: the reconcile does not count the CallBack(), which can no longer be valid
        /// (MempoolEvictionUtility.PastItsDeadline), and the wallet shows nothing, not less.
        /// </summary>
        [Fact]
        public async Task AReconcile_DoesNotCountACallBackOfAPaymentNoLongerPending()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = state.Balance });
            var callBack = CallBackOfAPaymentSettlingAt(TimeUtil.GetTime() + 600);
            Pooled(callBack);
            var record = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(callBack))!;
            (record.TransactionStatus, record.Fee) = (TransactionStatus.Pending, -callBack.Fee);
            TransactionData.GetAll().InsertSafe(record);
            await TransactionData.ReconcileReserveWallet(_owner.Address);
            Assert.Equal(state.Balance - callBack.Fee, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance); // waiting: counted

            // The Recover() is mined: the payment is recovered and the reserve's balance goes to its recovery address.
            var payment = ReserveTransactions.GetTransactions((string)Newtonsoft.Json.Linq.JObject.Parse(callBack.Data)["Hash"]!)!;
            payment.ReserveTransactionStatus = ReserveTransactionStatus.Recovered;
            Assert.True(ReserveTransactions.GetReserveTransactionsDb()!.UpdateSafe(payment));
            (state.Balance, state.LockedBalance) = (0M, 0M);
            StateData.GetAccountStateTrei().UpdateSafe(state);
            await TransactionData.ReconcileReserveWallet(_owner.Address);

            Assert.True(InPool(callBack)); // not yet removed by the upkeep
            Assert.Equal(0M, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
        }

        /// <summary>
        /// Two of this node's Recover()s of one reserve: the first is mined and takes the whole balance, the second still waits.
        /// The wallet shows nothing, not less by the second one's fee.
        /// </summary>
        [Fact]
        public async Task AReconcile_ShowsNothing_WhenASecondRecoverWaitsAfterTheFirstIsMined()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = state.Balance });
            var second = Recover(_owner, 1);
            Pooled(second);
            var record = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(second))!;
            (record.TransactionStatus, record.Fee) = (TransactionStatus.Pending, -second.Fee);
            TransactionData.GetAll().InsertSafe(record);
            (state.Balance, state.LockedBalance) = (0M, 0M); // the first Recover() is mined
            StateData.GetAccountStateTrei().UpdateSafe(state);

            await TransactionData.ReconcileReserveWallet(_owner.Address);

            Assert.True(InPool(second));
            Assert.Equal(0M, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
        }

        /// <summary>
        /// A raw vBTC transfer of a reserve of this wallet, waiting in the pool: a reconcile of the reserve runs between its record in
        /// the wallet and its balance write. The reconcile counts the recorded row, and the write would take its fee off a second
        /// time; the send sees the reconcile and works the figures out again, so the fee is off once.
        /// </summary>
        [Fact]
        public async Task AReconcileDuringARawVbtcSend_LeavesTheFeeTakenOffOnce()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = state.Balance, LockedBalance = state.LockedBalance });
            var transfer = Sign(new Transaction { FromAddress = _owner.Address, ToAddress = _otherAddress, Amount = 0M, Nonce = 0, TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = "{\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"a:1\",\"Amount\":0.1}", UnlockTime = TimeUtil.GetReserveTime() }, _owner.Vault);
            Pooled(transfer);
            var prior = TransactionData.BeforeOwnBalanceWriteForTests;
            TransactionData.BeforeOwnBalanceWriteForTests = () => TransactionData.ReconcileReserveWallet(_owner.Address);
            try { await VerifiedXCore.Bitcoin.Controllers.VBTCController.SendRawVbtc(transfer, keepsReserveBalance: true); }
            finally { TransactionData.BeforeOwnBalanceWriteForTests = prior; }
            Assert.Equal(state.Balance - transfer.Fee, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
        }

        [Fact]
        public async Task ARecoveryBeforeTheRawReserveSendIsRecorded_LeavesNoPendingFee()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount
            {
                Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress,
                AvailableBalance = state.Balance, LockedBalance = state.LockedBalance
            });
            var transfer = Sign(new Transaction
            {
                FromAddress = _owner.Address, ToAddress = _otherAddress, Amount = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_TRANSFER, UnlockTime = TimeUtil.GetReserveTime(),
                Data = "{\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"a:1\",\"Amount\":0.1}"
            }, _owner.Vault);
            Pooled(transfer);
            Assert.True(transfer.Fee > 0M);
            var recovery = Recover(_owner, 1);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(recovery, TransactionData.GetPool(), out var reason), reason);
            Assert.True(InPool(recovery));
            Assert.False(InPool(transfer));
            await VerifiedXCore.Bitcoin.Controllers.VBTCController.SendRawVbtc(transfer, keepsReserveBalance: true);
            Assert.Equal(state.Balance, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
            Assert.False(TransactionData.GetAll().Exists(x => x.Hash == transfer.Hash));
        }

        /// <summary>
        /// The deadline check of the pool's passes asks no facts of a row that is no reserve transaction: a waiting payment with no
        /// Data, handed in stripped of its other fields after a rule's height, has its facts not read again from that copy.
        /// </summary>
        [Fact]
        public void TheDeadlineCheck_ReadsNoFactsOfAStrippedCopyOfAPayment()
        {
            var prior = Globals.ContractTextReadCountHeight;
            try
            {
                var payment = Paying(Funded(), TimeUtil.GetTime() - 50);
                Pooled(payment);
                MempoolEvictionUtility.NoteInserted(payment);
                Globals.ContractTextReadCountHeight = Globals.LastBlock.Height + 2;
                CandidateFacts.ReadRuleHeights();
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1, Hash = "a block on" };
                var stripped = new Transaction { Hash = payment.Hash, FromAddress = payment.FromAddress, TransactionType = payment.TransactionType, Amount = payment.Amount, Fee = payment.Fee, Nonce = payment.Nonce };
                var reads = CandidateFacts.ReadsForTests;
                Assert.False(MempoolEvictionUtility.IsDeadlineBound(stripped));
                Assert.Equal(reads, CandidateFacts.ReadsForTests);
            }
            finally { Globals.ContractTextReadCountHeight = prior; CandidateFacts.ReadRuleHeights(); }
        }

        /// <summary>A CallBack() whose Data does not read as an object (a constructor in it) has no deadline, and the periodic cleanup goes on past it.</summary>
        [Fact]
        public void ACallBackWhoseDataDoesNotRead_HasNoDeadline_AndTheCleanupGoesOn()
        {
            var odd = Sign(new Transaction { FromAddress = _owner.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                Data = "{\"Function\":\"CallBack()\",\"Hash\":new (1)}" }, _owner.Vault);
            Assert.Null(MempoolEvictionUtility.CallBackDeadline(odd));
            var dead = Recover(NewReserve(), 0, signedAt: TimeUtil.GetTime() - 700);
            foreach (var tx in new[] { odd, dead }) Pooled(tx);
            MempoolEvictionUtility.CleanupMempool();
            Assert.False(InPool(dead));
        }

        /// <summary>A reserve's waiting transaction kept by its wallet with no status (as a vBTC transfer is) counts as waiting in a reconcile.</summary>
        [Fact]
        public async Task AReconcile_CountsAWaitingRowOfTheWalletWithNoStatus()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = 1M });
            var transfer = Sign(new Transaction { FromAddress = _owner.Address, ToAddress = _otherAddress, Amount = 0M, Nonce = 0, TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = "{\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"a:1\",\"Amount\":0.1}", UnlockTime = TimeUtil.GetReserveTime() }, _owner.Vault);
            Pooled(transfer);
            var record = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(transfer))!;
            (record.TransactionStatus, record.Fee) = (null, -transfer.Fee);
            TransactionData.GetAll().InsertSafe(record);
            await TransactionData.ReconcileReserveWallet(_owner.Address);
            Assert.Equal(state.Balance - transfer.Fee, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
        }

        /// <summary>A reserve's send of 1 VFX, its balance then lowered by another of its transactions mined elsewhere (here: written to the state).</summary>
        private static Transaction AReserveSendLeftUnderItsFloor(long at, decimal leftWith = 1.2M)
        {
            var r = NewReserve();
            var tx = Sign(new Transaction
            {
                FromAddress = r.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (1M).ToNormalizeDecimal(), Nonce = 0,
                TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, r.Vault, at);
            var row = StateData.GetSpecificAccountStateTrei(r.Address)!;
            row.Balance = leftWith; // covers the send, but leaves less than 0.5 VFX
            StateData.GetAccountStateTrei().UpdateSafe(row);
            return tx;
        }

        private static int _minted;

        /// <summary>A contract id (lowercase, as every creation's is), minted since: its contract written to the state.</summary>
        private static string MintedSince()
        {
            var uid = $"ab{Interlocked.Increment(ref _minted):x30}:1790600003";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, MinterAddress = _otherAddressFor, OwnerAddress = _otherAddressFor, ContractData = "x" });
            return uid;
        }

        private static readonly string _otherAddressFor = AccountData.GetHumanAddress(NewKey().Pub); // the minter

        /// <summary>A payment of a funded sender whose Data names <paramref name="uid"/> in capitals.</summary>
        private static Transaction APaymentNamingInCapitals(string uid, long at)
        {
            var from = Funded();
            return Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (0.1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                Data = JsonConvert.SerializeObject(new { n = new { ContractUID = uid.ToUpperInvariant() } }),
            }, (from.Key, from.Pub), at);
        }

        /// <summary>
        /// A transaction valid when it came, made invalid for good by a change of the state another of its sender's transactions
        /// made: the producer's precheck finds it dead with the very refusal its full check gives.
        /// </summary>
        [Theory]
        [InlineData("a reserve's send left under its floor")]
        [InlineData("a payment naming a contract minted since in another spelling")]
        public async Task ARowTheStateMadeInvalid_IsFoundDeadByThePrecheck_AsItsFullCheckFindsIt(string shape)
        {
            var tx = shape switch
            {
                "a reserve's send left under its floor" => AReserveSendLeftUnderItsFloor(TimeUtil.GetTime() - 30),
                "a payment naming a contract minted since in another spelling" => APaymentNamingInCapitals(MintedSince(), TimeUtil.GetTime() - 30),
                _ => throw new ArgumentOutOfRangeException(nameof(shape)),
            };
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Equal(why, new ProposalPrecheck(Globals.LastBlock.Height + 1).DeadReason(tx));
        }

        /// <summary>
        /// Many reserves' sends left under their floor before five honest payments, with room for ten full checks: the precheck
        /// removes them all unchecked and the honest payments are proposed at once.
        /// </summary>
        [Fact]
        public async Task RowsTheStateMadeInvalid_AreRemovedUnchecked_AndHonestPaymentsGoIn()
        {
            var prior = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 10;
            var (seam, clock) = (TransactionData.FullCheckingForTests, TransactionData.ProposalMilliseconds);
            TransactionData.ProposalMilliseconds = () => 0; // a loaded machine's clock would end the lane before its checks
            try
            {
                var now = TimeUtil.GetTime();
                var dead = Enumerable.Range(0, 40).Select(i => AReserveSendLeftUnderItsFloor(now - 300 + i)).ToList();
                var honest = Enumerable.Range(0, 5).Select(i => Paying(Funded(), now - 10 + i)).ToList();
                foreach (var tx in dead.Concat(honest)) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var checkedInFull = new HashSet<string>();
                TransactionData.FullCheckingForTests = t => { seam?.Invoke(t); lock (checkedInFull) checkedInFull.Add(t.Hash); };
                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();
                Assert.All(honest, h => Assert.Contains(h.Hash, chosen));
                Assert.All(dead, d => Assert.DoesNotContain(d.Hash, checkedInFull));
                Assert.All(dead, d => Assert.False(InPool(d)));
            }
            finally { (MempoolSizeUtility.MaxCandidatesCheckedPerBlock, TransactionData.FullCheckingForTests, TransactionData.ProposalMilliseconds) = (prior, seam, clock); }
        }

        /// <summary>An AdnrCreate() of <paramref name="name"/> by a funded sender of its own.</summary>
        private static Transaction ANameClaim(long at, string name)
        {
            var from = Funded();
            return Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = "Adnr_Base", Amount = Globals.ADNRRequiredRBX.ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.ADNR,
                Data = JsonConvert.SerializeObject(new { Function = "AdnrCreate()", Name = name }),
            }, (from.Key, from.Pub), at);
        }

        /// <summary>
        /// Forty senders' claims of one name, that name then mined: the pool offers a proposal one claim of a name at a time
        /// (TransactionData.EarliestRegistrationPerName), so each proposal checks at most one of them in full and that one
        /// leaves the pool, while the honest registrations go in at the first.
        /// </summary>
        [Fact]
        public async Task ClaimsOfOneNameThatWasMined_LeaveOneAProposal_AndHonestRegistrationsGoIn()
        {
            var seam = TransactionData.FullCheckingForTests;
            try
            {
                var now = TimeUtil.GetTime();
                var claims = Enumerable.Range(0, 40).Select(i => ANameClaim(now - 300 + i, "alpha")).ToList();
                Adnr.GetAdnr()!.InsertSafe(new Adnr { Name = "alpha.vfx", Address = AccountData.GetHumanAddress(NewKey().Pub), TxHash = Guid.NewGuid().ToString("N"), Timestamp = 1 });
                var honest = Enumerable.Range(0, 5).Select(i => ANameClaim(now - 10 + i, $"honest{i}")).ToList();
                foreach (var tx in claims.Concat(honest)) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var claimHashes = claims.Select(c => c.Hash).ToHashSet();
                var checkedInFull = 0;
                TransactionData.FullCheckingForTests = t => { seam?.Invoke(t); if (claimHashes.Contains(t.Hash)) Interlocked.Increment(ref checkedInFull); };
                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();
                Assert.All(honest, h => Assert.Contains(h.Hash, chosen));
                Assert.Equal(39, claims.Count(InPool));
                for (var proposal = 2; proposal <= 40; proposal++)
                    await TransactionData.ProcessTxPool();
                Assert.All(claims, c => Assert.False(InPool(c)));
                Assert.InRange(checkedInFull, 1, 40); // at most one a proposal
            }
            finally { TransactionData.FullCheckingForTests = seam; }
        }

        /// <summary>
        /// 300 payments of 300 senders naming one contract in capitals before it was minted, valid when they came and dead for
        /// good once it is (the full check's id rule), dated before fifteen honest payments, with room for 200 full checks: the
        /// precheck finds them dead with one look-up of the id, and the honest payments are proposed at once.
        /// </summary>
        [Fact]
        public async Task PaymentsNamingAContractMintedSinceInAnotherSpelling_AreRemovedUnchecked_AndHonestPaymentsGoIn()
        {
            var prior = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 200;
            var (seam, reads) = (TransactionData.FullCheckingForTests, SmartContractStateTrei.HeaderReadForTests);
            try
            {
                var now = TimeUtil.GetTime();
                var uid = $"ab{Interlocked.Increment(ref _minted):x30}:1790600003";
                var dead = Enumerable.Range(0, 300).Select(i => APaymentNamingInCapitals(uid, now - 3000 + i)).ToList();
                foreach (var tx in dead) Assert.True(await PeerTakes(tx)); // valid: no such contract yet
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, MinterAddress = _otherAddressFor, OwnerAddress = _otherAddressFor, ContractData = "x" });
                var honest = Enumerable.Range(0, 15).Select(i => Paying(Funded(), now - 10 + i)).ToList();
                foreach (var tx in honest) Assert.True(await PeerTakes(tx));
                var checkedInFull = 0;
                var looked = 0;
                TransactionData.FullCheckingForTests = t => { seam?.Invoke(t); if (dead.Any(d => d.Hash == t.Hash)) Interlocked.Increment(ref checkedInFull); };
                SmartContractStateTrei.HeaderReadForTests = u => { reads?.Invoke(u); if (string.Equals(u, uid, StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref looked); };

                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();

                Assert.All(honest, h => Assert.Contains(h.Hash, chosen));
                Assert.Equal(0, checkedInFull);
                Assert.Equal(1, looked); // one look-up of the id for all of them
                Assert.All(dead, d => Assert.False(InPool(d)));
            }
            finally
            {
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = prior;
                (TransactionData.FullCheckingForTests, SmartContractStateTrei.HeaderReadForTests) = (seam, reads);
            }
        }

        /// <summary>
        /// 300 payments of 300 senders, dated 50 minutes back and taken first, that their full check refuses for a reason no
        /// precheck knows (a rule made up here, TransactionData.FullCheckRefusalForTests, as the next unknown one would be),
        /// with room for 200 full checks, and 30 honest payments taken after them: payments take their places by arrival and by
        /// the hash of the previous block and the sender in turn, not by the date their sender wrote, so honest ones are proposed.
        /// </summary>
        [Fact]
        public async Task PaymentsDatedBackThatDieForAnUnknownReason_DoNotTakeEveryPlace()
        {
            var prior = (MempoolSizeUtility.MaxCandidatesCheckedPerBlock, TransactionData.FullCheckRefusalForTests);
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 200;
            try
            {
                var now = TimeUtil.GetTime();
                var dead = Enumerable.Range(0, 300).Select(i => Paying(Funded(), now - 3000 + i)).ToList();
                foreach (var tx in dead) Assert.True(await PeerTakes(tx));
                var honest = Enumerable.Range(0, 30).Select(i => Paying(Funded(), now - 10 + i % 10)).ToList();
                foreach (var tx in honest) Assert.True(await PeerTakes(tx));
                var refused = dead.Select(t => t.Hash).ToHashSet();
                TransactionData.FullCheckRefusalForTests = t => refused.Contains(t.Hash) ? "a reason no precheck knows" : null;

                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();

                Assert.True(honest.Count(h => chosen.Contains(h.Hash)) >= 5, $"{honest.Count(h => chosen.Contains(h.Hash))} of 30 honest payments proposed");
            }
            finally { (MempoolSizeUtility.MaxCandidatesCheckedPerBlock, TransactionData.FullCheckRefusalForTests) = prior; }
        }

        /// <summary>Rows over their kind's limit need no lookups. For the others each id is asked once per proposal, up to the precheck limit.</summary>
        [Theory]
        [InlineData(TransactionType.TX, 4, 4)]
        [InlineData(TransactionType.TX, 20, 0)]
        [InlineData(TransactionType.VBTC_V2_TRANSFER, 20, 20)]
        public void ThePrecheck_AsksTheIdRuleOfABoundedNumberOfARowsIds(TransactionType type, int count, int expected)
        {
            var from = Funded();
            var to = AccountData.GetHumanAddress(NewKey().Pub);
            var ids = Enumerable.Range(0, count).Select(i => $"cd{i:x30}:1790600004").ToArray();
            var transfer = type == TransactionType.VBTC_V2_TRANSFER;
            var tx = Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = to, Amount = transfer ? 0M : (0.1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = type,
                Data = transfer
                    ? VerifiedXCore.Bitcoin.Services.VBTCService.BuildMultiTransferTxData(from.Address, to, count * 0.001M,
                        ids.Select(id => new VerifiedXCore.Bitcoin.Models.VBTCV2MultiTransferInput { SCUID = id, Amount = 0.001M }).ToList())
                    : JsonConvert.SerializeObject(new { n = ids.Select(id => new { ContractUID = id }).ToArray() }),
            }, (from.Key, from.Pub));
            var reads = SmartContractStateTrei.HeaderReadForTests;
            var looked = 0;
            SmartContractStateTrei.HeaderReadForTests = u => { reads?.Invoke(u); if (u.StartsWith("cd", StringComparison.Ordinal)) Interlocked.Increment(ref looked); };
            try
            {
                var facts = CandidateFacts.Of(tx);
                Assert.Equal(count, facts.NamedUids.Length);
                Assert.Equal(expected == 0, facts.OverContractsNamed);
                var precheck = new ProposalPrecheck(Globals.LastBlock.Height + 1);
                Assert.Null(precheck.DeadReason(tx));
                Assert.Equal(expected, looked);
                Assert.Null(precheck.DeadReason(tx));
                Assert.Equal(expected, looked);
            }
            finally { SmartContractStateTrei.HeaderReadForTests = reads; }
        }

        /// <summary>
        /// A reconcile of the reserve's wallet runs while this node's own Recover() is sent, between its insert and its balance
        /// write: the reconcile counts the row as waiting, and the send's write would take its fee off a second time; the send
        /// sees the reconcile and works the figures out again, so the fee is off once.
        /// </summary>
        [Fact]
        public async Task AReconcileDuringASend_LeavesTheFeeTakenOffOnce()
        {
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = state.Balance, LockedBalance = state.LockedBalance });
            var recover = Recover(_owner, 0);
            recover.TransactionRating = TransactionRating.A;
            recover.TransactionStatus = TransactionStatus.Pending;
            var prior = TransactionData.BeforeOwnBalanceWriteForTests;
            TransactionData.BeforeOwnBalanceWriteForTests = () => TransactionData.ReconcileReserveWallet(_owner.Address);
            try { await TransactionData.SubmitOwnRecover(recover); }
            finally { TransactionData.BeforeOwnBalanceWriteForTests = prior; }
            Assert.True(InPool(recover));
            Assert.Equal(state.Balance - recover.Fee, ReserveAccount.GetReserveAccountSingle(_owner.Address)!.AvailableBalance);
        }

        /// <summary>
        /// This node's own Recover() runs past its ten minutes and a proposal finds it dead and removes it: the fee goes back to the
        /// reserve's wallet balance there too, once, while a newer payment of the same reserve, still waiting, keeps what it took
        /// and what it locks. Worked out again, the figures stay the same. This node's own way into the pool removes a reserve's
        /// waiting sends when a Recover() is admitted (MempoolEvictionUtility.GiveWayToRecover), so this state is made by hand to
        /// hold the balance rule: the payment is put in the pool after the Recover(), as a row the pool holds, at the reserve's
        /// nonce, so it stays valid once the Recover() is gone.
        /// </summary>
        [Fact]
        public async Task AProposalRemovingThisNodesExpiredRecover_GivesItsFeeBack_AndANewerWaitingOneKeepsWhatItTook()
        {
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = _owner.Address, PublicKey = _owner.Vault.Pub, RecoveryAddress = _owner.RecoveryAddress, AvailableBalance = 1000M });
            var recover = Recover(_owner, 0, signedAt: TimeUtil.GetTime() - 597);
            recover.TransactionRating = TransactionRating.A;
            recover.TransactionStatus = TransactionStatus.Pending;
            await TransactionData.SubmitOwnRecover(recover);
            // A newer payment of the reserve's, sent by its wallet (as WalletService.SendReserveTransaction takes it off).
            var payment = Sign(new Transaction
            {
                FromAddress = _owner.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = (2M).ToNormalizeDecimal(), Nonce = 0,
                TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, _owner.Vault);
            payment.TransactionRating = TransactionRating.A;
            payment.TransactionStatus = TransactionStatus.Pending;
            Pooled(payment);
            await TransactionData.AddTxToWallet(payment, true);
            ReserveAccount.UpdateLocalBalance(_owner.Address, payment.Fee + payment.Amount, payment.Amount);
            while (TimeUtil.GetTime() - 600 <= SameBlockDebitGuard.RecoverSignatureTime(recover)) await Task.Delay(200);

            await TransactionData.ProcessTxPool();

            Assert.False(InPool(recover));
            Assert.True(InPool(payment)); // still waiting
            var state = StateData.GetSpecificAccountStateTrei(_owner.Address)!;
            var expected = (state.Balance - payment.Amount - payment.Fee, state.LockedBalance + payment.Amount);
            var reserve = ReserveAccount.GetReserveAccountSingle(_owner.Address)!;
            Assert.Equal(expected, (reserve.AvailableBalance, reserve.LockedBalance));
            await TransactionData.ReconcileReserveWallet(_owner.Address);
            reserve = ReserveAccount.GetReserveAccountSingle(_owner.Address)!;
            Assert.Equal(expected, (reserve.AvailableBalance, reserve.LockedBalance)); // once
        }

        /// <summary>
        /// After a restart an earlier registration of a name is not read yet while a later one for the same name is: the later one
        /// waits (it is not even checked) while the earlier is unread; once the earlier is read, it is the one proposed and the
        /// later still waits (first come, EarliestRegistrationPerName).
        /// </summary>
        [Fact]
        public async Task AnUnreadEarlierRegistration_HoldsLaterOnesBack_UntilItIsRead()
        {
            Transaction Registration(long at)
            {
                var from = Funded(100M);
                var tx = new Transaction { Timestamp = at, FromAddress = from.Address, ToAddress = "Adnr_Base", Amount = Globals.ADNRRequiredRBX, Nonce = 0, TransactionType = TransactionType.ADNR,
                    Data = JsonConvert.SerializeObject(new { Function = "AdnrCreate()", Name = "firstcome" }) };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
                return tx;
            }
            var now = TimeUtil.GetTime();
            var older = Enumerable.Range(0, 3).Select(i => Paying(Funded(), now - 300 + i)).ToList(); // unread too, and older: read first
            var earlier = Registration(now - 200);
            var later = Registration(now - 100);
            foreach (var tx in older.Append(earlier).Append(later)) { Pooled(tx); CandidateFacts.Note(tx); }
            foreach (var tx in older.Append(earlier)) CandidateFacts.Forget(tx.Hash); // kept over a restart, not read yet
            MempoolEvictionUtility.InvalidateAdmissionStats();
            using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: 1, removalMs: 1, factsMs: MempoolSizeUtility.FactsReadMsPerProposal); // one read a proposal
            var checkedRows = new List<string>();
            var seam = TransactionData.FullCheckingForTests;
            TransactionData.FullCheckingForTests = t => { seam?.Invoke(t); checkedRows.Add(t.Hash); };
            try
            {
                for (var p = 0; p < older.Count; p++)
                {
                    var chosen = await TransactionData.ProcessTxPool();
                    Assert.DoesNotContain(later.Hash, checkedRows); // the earlier is unread: the later waits
                    Assert.DoesNotContain(chosen, t => t.Hash == later.Hash);
                }
                Assert.False(CandidateFacts.Holds(earlier.Hash));
                var last = await TransactionData.ProcessTxPool(); // the earlier is read now
                Assert.True(CandidateFacts.Holds(earlier.Hash));
                Assert.Contains(last, t => t.Hash == earlier.Hash);
                Assert.DoesNotContain(last, t => t.Hash == later.Hash);
            }
            finally { TransactionData.FullCheckingForTests = seam; }
        }

        /// <summary>This node's own way into the pool (TransactionData.AddToPool) keeps the row's facts, as the peers' way in does.</summary>
        [Fact]
        public async Task ThisNodesOwnWayIntoThePool_KeepsTheRowsFacts()
        {
            var tx = Paying(Funded(), TimeUtil.GetTime() - 10);
            tx.TransactionRating = TransactionRating.A;
            Assert.True(await TransactionData.AddToPool(tx));
            Assert.True(CandidateFacts.Holds(tx.Hash));
        }

        private static Transaction BridgeLock((PrivateKey Key, string Pub, string Address) from, string pad, long at) => Sign(new Transaction
        {
            FromAddress = from.Address, ToAddress = from.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
            Data = "{\"Function\":\"VBTCBridgeLock()\",\"ContractUID\":\"a:1\",\"LockId\":\"" + Guid.NewGuid().ToString("N") + "\",\"AmountSats\":30000,\"Pad\":[" + pad + "]}",
        }, (from.Key, from.Pub), at);

        /// <summary>
        /// What a row's facts keep is plain values, never a parsed document, and no more than a few kilobytes a row whatever its
        /// Data holds: 400 rows of 28 KB of dense Data of each kind (bridge locks with an array of 0, of [] and of {}, payments,
        /// token transfers, RESERVE rows) keep at most MostFactsBytesPerRow each, where a bridge lock's parsed Data was over 1 MB.
        /// </summary>
        [Fact]
        public void ARowsFacts_KeepAFewKilobytes_WhateverItsDataHolds()
        {
            const long MostFactsBytesPerRow = 8 * 1024;
            var now = TimeUtil.GetTime();
            string Dense(string item) => string.Join(",", Enumerable.Repeat(item, 28_000 / (item.Length + 1)));
            var shapes = new List<Func<Transaction>>
            {
                () => BridgeLock(Funded(), Dense("0"), now - 60),
                () => BridgeLock(Funded(), Dense("[]"), now - 60),
                () => BridgeLock(Funded(), Dense("{}"), now - 60),
                () => Paying(Funded(), now - 60, 28_000),
                () => TokenCall(Funded(), "0123456789abcdef0123456789abcd99:1790600001", "xSomeone", now - 60),
                () => Sign(new Transaction { FromAddress = NewReserve().Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                    Data = "{\"Function\":\"Recover()\",\"Pad\":[" + Dense("0") + "]}" }, NewKey(), now - 60),
            };
            foreach (var shape in shapes)
            {
                var rows = Enumerable.Range(0, 400).Select(_ => shape()).ToList();
                CandidateFacts.ForgetAllForTests();
                var before = GC.GetTotalMemory(true);
                foreach (var tx in rows) CandidateFacts.Note(tx);
                var kept = (GC.GetTotalMemory(true) - before) / rows.Count;
                Assert.True(kept <= MostFactsBytesPerRow, $"{rows[0].TransactionType}: {kept} bytes kept a row");
                Assert.Equal(rows.Count, CandidateFacts.CountForTests);
                GC.KeepAlive(rows);
            }
            LargestRecoverKeepsEveryEntry(now);
        }

        /// <summary>
        /// The largest honest Recover(), with the token-entry rules on: 100 tokens to take and 100 to leave, each id of 128
        /// characters (RecoveryTokens.MaxNames, MaxIdLength). Its facts keep all 200 entries, and so more than the few kilobytes of
        /// any other row: 200 ids of 128 characters are 51 KB of text alone in .NET's two bytes a character, and with each entry's
        /// record and its holder's address the facts stay under MostRecoverFactsBytes.
        /// </summary>
        private void LargestRecoverKeepsEveryEntry(long now)
        {
            const long MostRecoverFactsBytes = 96 * 1024;
            var prior = (Globals.RecoveryTokensNamedHeight, Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight);
            (Globals.RecoveryTokensNamedHeight, Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight) = (1, 1, 1);
            try
            {
                string Id(string list, int i) => $"{list}{i:d3}".PadRight(RecoveryTokens.MaxIdLength - 2, 'a') + ":1";
                var named = new RecoveryTokens(Enumerable.Range(0, RecoveryTokens.MaxNames).Select(i => Id("take", i)), Enumerable.Range(0, RecoveryTokens.MaxNames).Select(i => Id("leave", i)));
                Assert.All(named.Take.Concat(named.Leave), id => Assert.Equal(RecoveryTokens.MaxIdLength, id.Length));
                var rows = Enumerable.Range(0, 40).Select(_ =>
                {
                    var r = NewReserve();
                    var sigTime = now - 60;
                    var sig = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(sigTime, r.RecoveryAddress, r.Address, named), r.Recovery.Key, r.Recovery.Pub);
                    return Sign(new Transaction
                    {
                        FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                        Data = JsonConvert.SerializeObject(new { Function = "Recover()", r.RecoveryAddress, RecoverySigScript = sig, SignatureTime = sigTime, Tokens = new { named.Take, named.Leave } }),
                    }, r.Vault, now - 60);
                }).ToList();
                CandidateFacts.ForgetAllForTests();
                var before = GC.GetTotalMemory(true);
                foreach (var tx in rows) CandidateFacts.Note(tx);
                var kept = (GC.GetTotalMemory(true) - before) / rows.Count;
                Assert.All(rows, tx => Assert.Equal(2 * RecoveryTokens.MaxNames, CandidateFacts.Of(tx).Leaving.Count)); // every entry kept
                Assert.True(kept <= MostRecoverFactsBytes, $"the largest Recover(): {kept} bytes kept a row");
                GC.KeepAlive(rows);
            }
            finally { (Globals.RecoveryTokensNamedHeight, Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight) = prior; CandidateFacts.ForgetAllForTests(); }
        }

        /// <summary>
        /// The bridge guard takes what the facts read of a row (BridgeIntraBlockGuard.Read) and reads no Data, and the precheck
        /// takes the guard's refusals from the facts too: an unlock whose Allocations do not read is found dead with no read of
        /// its text.
        /// </summary>
        [Fact]
        public void TheBridgeGuardAndItsRefusals_AreTakenFromTheFacts()
        {
            var prior = Globals.BridgeAllocationsDrawnHeight;
            Globals.BridgeAllocationsDrawnHeight = 1;
            try { BridgeGuardFromFacts(); }
            finally { Globals.BridgeAllocationsDrawnHeight = prior; CandidateFacts.ForgetAllForTests(); }
        }

        private void BridgeGuardFromFacts()
        {
            var height = Globals.LastBlock.Height + 1;
            var lockRow = BridgeLock(Funded(), "0,0,0", TimeUtil.GetTime() - 10);
            var from = Funded();
            var unlock = Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = from.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.VBTC_V2_BRIDGE_UNLOCK,
                Data = "{\"Function\":\"VBTCBridgeUnlock()\",\"Allocations\":[7]}",
            }, (from.Key, from.Pub), TimeUtil.GetTime() - 10);
            var (lockFacts, unlockFacts) = (CandidateFacts.Of(lockRow), CandidateFacts.Of(unlock));
            Assert.NotNull(lockFacts.BridgeData);
            Assert.NotNull(unlockFacts.BridgeUnreadable);
            var reads = 0;
            Transaction.TextReadForTests = () => Interlocked.Increment(ref reads);
            string? dead;
            try
            {
                Assert.True(VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(lockRow, new VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.State(), height, lockFacts.BridgeData).Ok);
                dead = new ProposalPrecheck(height).DeadReason(unlock, unlockFacts);
            }
            finally { Transaction.TextReadForTests = null; }
            Assert.Equal(unlockFacts.BridgeUnreadable, dead);
            Assert.Equal(0, reads);
        }

        /// <summary>
        /// A stalled report's facts are read by many at once: the lanes' order of many proposals (and the operator's API beside
        /// them) hashing the report for its place (MempoolSizeUtility.BlockCut) never takes its signatures from the others.
        /// </summary>
        [Fact]
        public void AStalledReportsFacts_KeepTheirSignatures_WhileManyHashIt()
        {
            var report = new VerifiedXCore.Bitcoin.Attestation.BtcReport
            {
                Signatures = new List<VerifiedXCore.Bitcoin.Attestation.BtcReportSignature> { new() { ValidatorAddress = "xSigner", Signature = "a signature" } },
            };
            var tx = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_STALLED_REPORT, report.ToCanonicalJson());
            tx.TransactionRating = TransactionRating.A; // as the pool rates it: the lanes' order takes rated rows only
            CandidateFacts.Note(tx);
            var shared = CandidateFacts.Of(tx).StalledReport;
            Assert.NotNull(shared);
            Assert.Contains(tx, new MempoolSizeUtility.BlockCut(new List<Transaction> { tx }, "a tip").Order(MempoolSizeUtility.Lane.Priority)); // ordered among the stalled reports
            var seen = 0;
            System.Threading.Tasks.Parallel.For(0, 8, thread =>
            {
                for (var i = 0; i < 200; i++)
                {
                    _ = new MempoolSizeUtility.BlockCut(new List<Transaction> { tx }, "a tip");
                    if (shared!.Signatures == null) Interlocked.Increment(ref seen);
                }
            });
            Assert.Equal(0, seen);
            Assert.Single(shared!.Signatures!);
        }

        /// <summary>
        /// A rule's height passed: the facts read before it count as missing, and the first proposal at the height reads only its
        /// share of them (MempoolSizeUtility.FactsReadMsPerProposal at 50 ms a row: ten), not the whole pool; and the background
        /// read, a few blocks before the height, reads them for it, so that the proposal at the height reads none.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AtARulesHeight_AProposalReadsOnlyItsShare_OrNoneWhenReadAhead(bool readAhead)
        {
            var prior = Globals.ContractTextReadCountHeight;
            try
            {
                var now = TimeUtil.GetTime();
                var rows = Enumerable.Range(0, 60).Select(i => Paying(Funded(), now - 300 + i, 20_000)).ToList();
                foreach (var tx in rows) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
                Globals.ContractTextReadCountHeight = Globals.LastBlock.Height + 3; // a rule two blocks after the next
                CandidateFacts.ReadRuleHeights();
                if (readAhead) while (MempoolCleanupService.ReadPoolFacts() is > 0) { }
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 2, Hash = "at the rule" }; // the next block is the rule's
                using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: 1, removalMs: 1, factsMs: 50);
                var before = CandidateFacts.ReadsForTests;
                var chosen = await TransactionData.ProcessTxPool();
                var read = CandidateFacts.ReadsForTests - before;
                Assert.NotEmpty(chosen);
                if (readAhead) Assert.Equal(0, read);
                else Assert.InRange(read, 1, MempoolSizeUtility.FactsReadMsPerProposal / 50 + 1);
            }
            finally { Globals.ContractTextReadCountHeight = prior; CandidateFacts.ReadRuleHeights(); }
        }

        /// <summary>
        /// 30 payments of 2,000 characters of Data, their facts read ahead of a rule two blocks after the next, and one more that
        /// came after the read ahead (its facts read for the height before the rule's only). The chain comes to the rule's height.
        /// </summary>
        private (List<Transaction> Rows, Transaction Late) ReadAheadThenAtTheRule(params (Func<long> Get, Action<long> Set)[] rules) =>
            ReadAheadThenAtTheRule(null, rules);

        private (List<Transaction> Rows, Transaction Late) ReadAheadThenAtTheRule(Action<List<Transaction>>? beforeTheHeight, params (Func<long> Get, Action<long> Set)[] rules)
        {
            var now = TimeUtil.GetTime();
            var rows = Enumerable.Range(0, 30).Select(i => Paying(Funded(), now - 300 + i, 2_000)).ToList();
            foreach (var tx in rows) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
            for (var i = 0; i < rules.Length; i++) rules[i].Set(Globals.LastBlock.Height + 3 + i); // the first two blocks after the next
            CandidateFacts.ReadRuleHeights();
            while (MempoolCleanupService.ReadPoolFacts() is > 0) { }
            var late = Paying(Funded(), now - 10, 2_000);
            Pooled(late);
            MempoolEvictionUtility.NoteInserted(late);
            rows.Add(late);
            beforeTheHeight?.Invoke(rows);
            Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 2, Hash = "at the rule" }; // the next block is the first rule's
            return (rows, late);
        }

        /// <summary>
        /// At a rule's height the background read keeps what it read ahead for it: a pass there reads the one row it had not read
        /// ahead and takes over the others' facts, so the first proposal at the height reads no row's facts and offers them all.
        /// </summary>
        [Fact]
        public async Task AtARulesHeight_ABackgroundPass_KeepsTheFactsItReadAhead()
        {
            var prior = Globals.ContractTextReadCountHeight;
            try
            {
                var (rows, _) = ReadAheadThenAtTheRule((() => Globals.ContractTextReadCountHeight, h => Globals.ContractTextReadCountHeight = h));
                Assert.Equal(0, MempoolCleanupService.ReadPoolFacts());
                using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: 1, removalMs: 1, factsMs: 50);
                var before = CandidateFacts.ReadsForTests;
                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();
                Assert.Equal(0, CandidateFacts.ReadsForTests - before);
                Assert.All(rows, tx => Assert.Contains(tx.Hash, chosen));
            }
            finally { Globals.ContractTextReadCountHeight = prior; CandidateFacts.ReadRuleHeights(); }
        }

        /// <summary>
        /// A background pass that ends while the first proposal at a rule's height runs, between its read of the missing facts and
        /// its lanes' order: the proposal reads the one row not read ahead (the pass reads it too), and no other.
        /// </summary>
        [Fact]
        public async Task AtARulesHeight_APassEndingWhileTheProposalRuns_LeavesItTheFactsReadAhead()
        {
            var prior = (Globals.ContractTextReadCountHeight, CandidateFacts.ReadingForTests);
            try
            {
                var (rows, late) = ReadAheadThenAtTheRule((() => Globals.ContractTextReadCountHeight, h => Globals.ContractTextReadCountHeight = h));
                using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: 1, removalMs: 1, factsMs: 50);
                var clocked = CandidateFacts.ReadingForTests;
                var passes = 0;
                CandidateFacts.ReadingForTests = tx =>
                {
                    clocked?.Invoke(tx);
                    if (tx.Hash == late.Hash && Interlocked.Increment(ref passes) == 1)
                        Assert.Equal(0, MempoolCleanupService.ReadPoolFacts()); // the pass, run as the proposal reads the missing row
                };
                var before = CandidateFacts.ReadsForTests;
                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();
                Assert.True(passes > 0, "the pass ran");
                Assert.InRange(CandidateFacts.ReadsForTests - before, 1, 2); // the missing row, by the proposal and by the pass
                Assert.All(rows, tx => Assert.Contains(tx.Hash, chosen));
            }
            finally { (Globals.ContractTextReadCountHeight, CandidateFacts.ReadingForTests) = prior; CandidateFacts.ReadRuleHeights(); }
        }

        /// <summary>
        /// A copy of a waiting row's hash with other Data, handed to the full check (as the node's raw transaction routes do) after
        /// a rule's height has come and before the row's facts were read again for it: the copy is refused, and the waiting row's
        /// facts are not read from it.
        /// </summary>
        private async Task ACopyIsCheckedAfterARulesHeight(Transaction pooled, string copysData, Func<Task> thenPropose)
        {
            var prior = Globals.ContractTextReadCountHeight;
            try
            {
                Globals.ContractTextReadCountHeight = Globals.LastBlock.Height + 2; // the block after the next
                CandidateFacts.ReadRuleHeights();
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1, Hash = "a block on" }; // the next block is the rule's
                var copy = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(pooled))!;
                copy.Data = copysData; // its hash still the waiting row's
                Assert.False((await TransactionValidatorService.VerifyTX(copy)).Item1);
                Assert.Null(CandidateFacts.Known(copy));
                await thenPropose();
            }
            finally { Globals.ContractTextReadCountHeight = prior; CandidateFacts.ReadRuleHeights(); }
        }

        /// <summary>A waiting payment stays and is proposed when a copy of its hash with text no date can hold was checked meanwhile.</summary>
        [Fact]
        public async Task APaymentStaysAndIsProposed_AfterACopyOfItsHashWithOtherDataIsChecked()
        {
            var payment = Paying(Funded(), TimeUtil.GetTime() - 50);
            Pooled(payment);
            MempoolEvictionUtility.NoteInserted(payment);
            await ACopyIsCheckedAfterARulesHeight(payment, "{\"Note\":\"" + SameBlockReadsTests.OddText + "\"}", async () =>
            {
                var chosen = await TransactionData.ProcessTxPool();
                Assert.Contains(chosen, t => t.Hash == payment.Hash);
                Assert.True(InPool(payment));
                Assert.Null(CandidateFacts.Of(payment).DateTextRefusal);
            });
        }

        /// <summary>Of two bridge locks of one lock id, one is proposed when a copy of the second's hash naming another id was checked meanwhile.</summary>
        [Fact]
        public async Task OfTwoLocksOfOneId_OneIsProposed_AfterACopyOfTheSecondsHashWithAnotherIdIsChecked()
        {
            var prior = Globals.BridgeLockIdClaimHeight;
            Globals.BridgeLockIdClaimHeight = 1;
            try
            {
                var locks = LocksOfOneId(2, TimeUtil.GetTime() - 60);
                foreach (var tx in locks) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
                await ACopyIsCheckedAfterARulesHeight(locks[1], locks[1].Data!.Replace("one-lock-id", "another-lock-id"), async () =>
                {
                    var chosen = await TransactionData.ProcessTxPool();
                    Assert.Single(chosen, t => t.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK);
                    Assert.Equal("one-lock-id", CandidateFacts.Of(locks[1]).BridgeData?.LockId);
                });
            }
            finally { Globals.BridgeLockIdClaimHeight = prior; }
        }

        /// <summary>
        /// A row whose Data carries text written as a date that no date can hold, kept in the pool from before (a mempool now
        /// refuses it): a proposal finds it dead from its facts and removes it, with no full check and no read of its text
        /// outside the checks; the payment beside it is proposed.
        /// </summary>
        [Fact]
        public async Task ARowWithDateTextNoDateCanHold_IsRemovedByAProposal_FromItsFacts()
        {
            var now = TimeUtil.GetTime();
            var sender = Funded();
            var odd = Sign(new Transaction
            {
                FromAddress = sender.Address, ToAddress = AccountData.GetHumanAddress(NewKey().Pub), Amount = 1M, Nonce = 0, TransactionType = TransactionType.TX,
                Data = "{\"Note\":\"" + SameBlockReadsTests.OddText + "\"}",
            }, (sender.Key, sender.Pub), now - 100);
            var payment = Paying(Funded(), now - 50);
            foreach (var tx in new[] { odd, payment }) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
            Assert.NotNull(CandidateFacts.Of(odd).DateTextRefusal);
            Assert.Null(CandidateFacts.Of(payment).DateTextRefusal);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var checkedInFull = new List<string>();
            var reads = 0;
            var prior = (TransactionData.FullCheckingForTests, Transaction.TextReadForTests);
            TransactionData.FullCheckingForTests = t => { lock (checkedInFull) checkedInFull.Add(t.Hash); };
            Transaction.TextReadForTests = () => { if (TransactionData.ProposingOutsideTheChecks) Interlocked.Increment(ref reads); };
            List<Transaction> chosen;
            try { chosen = await TransactionData.ProcessTxPool(); }
            finally { (TransactionData.FullCheckingForTests, Transaction.TextReadForTests) = prior; }
            Assert.Contains(chosen, t => t.Hash == payment.Hash);
            Assert.DoesNotContain(odd.Hash, checkedInFull);
            Assert.False(InPool(odd));
            Assert.Equal(0, reads);
        }

        /// <summary>
        /// The facts hold what the guards of a proposal read, below Globals.SameBlockReadsHeight and from it: the debits as the
        /// debit guard of a proposal reads them (SameBlockDebitGuard.DataFacts), and the bridge guard's answer from the facts'
        /// reading as from its own, its refusal of Data that does not read included.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TheFacts_HoldWhatTheGuardsOfAProposalRead(bool fromTheHeight)
        {
            var prior = (Globals.SameBlockReadsHeight, Globals.BridgeIntraBlockGuardHeight, Globals.DataDatesAsTextHeight);
            try
            {
                var next = Globals.LastBlock.Height + 1;
                (Globals.SameBlockReadsHeight, Globals.BridgeIntraBlockGuardHeight, Globals.DataDatesAsTextHeight) = (fromTheHeight ? next : long.MaxValue, 1, 1);
                CandidateFacts.ReadRuleHeights();
                var date = "2026-12-24T10:00:00Z";
                var datas = new[]
                {
                    "{\"Function\":\"VBTCBridgeLock()\",\"ContractUID\":\"a:1\",\"Amount\":0.5,\"LockId\":\"" + date + "\",\"AmountSats\":30000}",
                    "{\"Function\":\"VBTCBridgeLock()\",\"ContractUID\":\"" + date + "\",\"Amount\":0.5,\"LockId\":\"l1\",\"AmountSats\":30000}",
                    "{\"Function\":\"VBTCBridgeLock()\",\"ContractUID\":\"a:1\",\"Amount\":0.5,\"LockId\":\"" + SameBlockReadsTests.OddText + "\"}",
                    "{\"Function\":\"VBTCBridgeLock()\",\"ContractUID\":\"a:1\"",
                    "{\"Function\":\"TokenTransfer()\",\"ContractUID\":\"" + date + "\",\"FromAddress\":\"x\",\"ToAddress\":\"y\",\"Amount\":2}",
                    "{\"Function\":\"TransferVBTCV2()\",\"ContractUID\":\"a:1\",\"Amount\":\"" + SameBlockReadsTests.OddText + "\"}",
                    "{\"Function\":\"VBTCWithdrawalRequest()\",\"ContractUID\":\"" + date + "\",\"Amount\":0.3,\"RequestorAddress\":\"x\"}",
                    "[{\"Function\":\"TokenTransfer()\",\"ContractUID\":\"b:1\",\"FromAddress\":\"x\",\"Amount\":1}]",
                };
                var types = new[] { TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.FTKN_TX, TransactionType.TKNZ_TX, TransactionType.VBTC_V2_TRANSFER, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_BRIDGE_UNLOCK, TransactionType.SC_TX };
                var refused = 0;
                foreach (var type in types)
                    foreach (var data in datas)
                    {
                        var tx = new Transaction { Hash = Guid.NewGuid().ToString("N"), FromAddress = "xSomeSender", ToAddress = "y", Amount = 1M, Fee = 0.00001M, TransactionType = type, Data = data, Timestamp = TimeUtil.GetTime() };
                        var facts = CandidateFacts.ReadAhead(tx)!;
                        Assert.Equal(JsonConvert.SerializeObject(SameBlockDebitGuard.DataFacts.Of(tx, null).Debits), JsonConvert.SerializeObject(facts.Debits));
                        if (!VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.AppliesTo(type)) continue;
                        var own = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, new VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.State(), next);
                        var fromFacts = VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.TryRegister(tx, new VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.State(), next, facts.BridgeData);
                        Assert.Equal(own, fromFacts);
                        if (own.Reason.StartsWith(TransactionValidatorService.UnreadableDataPrefix)) refused++;
                    }
                Assert.Equal(fromTheHeight, refused > 0); // from the height the guard refuses the Data that does not read
            }
            finally { (Globals.SameBlockReadsHeight, Globals.BridgeIntraBlockGuardHeight, Globals.DataDatesAsTextHeight) = prior; CandidateFacts.ReadRuleHeights(); }
        }

        /// <summary>
        /// The pool's size and eviction passes read a waiting row's function as written, from its facts: a CallBack() and a
        /// Recover() are deadline bound and a payment is not, with no parse of their text.
        /// </summary>
        [Fact]
        public void ThePoolsPasses_ReadAWaitingRowsFunctionFromItsFacts()
        {
            var callBack = Sign(new Transaction { FromAddress = _owner.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "ab" }) }, _owner.Vault);
            var recover = Recover(_owner, 1);
            var payment = Paying(Funded(), TimeUtil.GetTime());
            foreach (var tx in new[] { callBack, recover, payment }) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
            var parses = TextReads.ParsesForTests;
            var bound = new[] { callBack, recover, payment }.Select(MempoolEvictionUtility.IsDeadlineBound).ToArray();
            Assert.Equal(new[] { true, true, false }, bound);
            Assert.Equal(parses, TextReads.ParsesForTests); // no row's text parsed
        }

        /// <summary>
        /// A proposal and a background pass take over the same rows' facts read ahead at once: every row ends with facts read for
        /// the height, a row marked as one that waited keeps its mark, and no row is read more than once.
        /// </summary>
        [Fact]
        public void AProposalAndAPass_TakingOverTheSameRowsAtOnce_KeepTheMarks_AndFactsOfTheHeight()
        {
            var prior = Globals.ContractTextReadCountHeight;
            try
            {
                var marked = new HashSet<string>(StringComparer.Ordinal);
                var (rows, late) = ReadAheadThenAtTheRule(pooled =>
                {
                    foreach (var tx in pooled.Where((_, i) => i % 3 == 0)) { CandidateFacts.Of(tx).WaitedAt = "an earlier tip"; marked.Add(tx.Hash); }
                }, (() => Globals.ContractTextReadCountHeight, h => Globals.ContractTextReadCountHeight = h));
                var next = Globals.LastBlock.Height + 1;
                var before = CandidateFacts.ReadsForTests;
                System.Threading.Tasks.Parallel.Invoke(
                    () => { foreach (var tx in rows) CandidateFacts.Of(tx); },
                    () => CandidateFacts.ReadAheadOfTheNextRule(rows, 1_000, () => Environment.TickCount64));
                var after = CandidateFacts.ReadsForTests;
                Assert.InRange(after - before, 1, rows.Count); // the row not read ahead, and at worst a row read again
                Assert.All(rows, tx =>
                {
                    var facts = CandidateFacts.Of(tx);
                    Assert.True(CandidateFacts.SameRules(facts.ReadAt, next), $"read at {facts.ReadAt}");
                    Assert.Equal(marked.Contains(tx.Hash), facts.WaitedAt != null);
                });
                Assert.Equal(after, CandidateFacts.ReadsForTests); // nothing left to read
                Assert.Contains(late.Hash, marked); // read again at the height (it was not read ahead), with its mark
            }
            finally { Globals.ContractTextReadCountHeight = prior; CandidateFacts.ReadRuleHeights(); }
        }

        /// <summary>
        /// Two rules a block apart: at the first one's height the background read reads ahead for the second, and the facts it
        /// read for the first are taken over before that, so the first proposal at the first height reads no row's facts.
        /// </summary>
        [Fact]
        public async Task TwoRulesABlockApart_TheReadForTheSecond_LeavesTheFirstsFacts()
        {
            var prior = (Globals.ContractTextReadCountHeight, Globals.ContractReadLimitsHeight);
            try
            {
                var (rows, _) = ReadAheadThenAtTheRule(
                    (() => Globals.ContractTextReadCountHeight, h => Globals.ContractTextReadCountHeight = h),
                    (() => Globals.ContractReadLimitsHeight, h => Globals.ContractReadLimitsHeight = h));
                Assert.Equal(CandidateFacts.NextRuleHeightAhead(), Globals.ContractReadLimitsHeight); // the second rule is the one ahead now
                while (MempoolCleanupService.ReadPoolFacts() is > 0) { } // the read for the second, before the first one's proposal
                using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: 1, removalMs: 1, factsMs: 50);
                var before = CandidateFacts.ReadsForTests;
                var chosen = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToHashSet();
                Assert.Equal(0, CandidateFacts.ReadsForTests - before);
                Assert.All(rows, tx => Assert.Contains(tx.Hash, chosen));
            }
            finally { (Globals.ContractTextReadCountHeight, Globals.ContractReadLimitsHeight) = prior; CandidateFacts.ReadRuleHeights(); }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task AProposalPastItsCheckingDeadline_DoesNotStartAnotherOrder(bool spentLoading, bool spentInFirstSearch)
        {
            var payment = Paying(Funded(), TimeUtil.GetTime() - 10);
            Pooled(payment);
            MempoolEvictionUtility.NoteInserted(payment);
            var prior = (TransactionData.ProposalMilliseconds, TransactionData.LoadedForTests,
                TransactionData.FirstReadersSearchForTests, TransactionData.RestTurnsForTests);
            var deadline = MempoolSizeUtility.MostProposalMs - MempoolSizeUtility.ClosingPassesMs - MempoolSizeUtility.RemovalMsPerBlock;
            long clock = 0;
            int first = 0, turns = 0;
            try
            {
                TransactionData.ProposalMilliseconds = () => clock;
                TransactionData.LoadedForTests = () => { if (spentLoading) clock = deadline; };
                TransactionData.FirstReadersSearchForTests = () =>
                {
                    first++;
                    if (spentInFirstSearch) clock = deadline;
                };
                TransactionData.RestTurnsForTests = () => turns++;
                var picked = await TransactionData.ProcessTxPool();
                Assert.Equal(spentLoading ? 0 : 1, first);
                Assert.Equal(spentLoading || spentInFirstSearch ? 0 : 1, turns);
                if (spentLoading) Assert.Empty(picked);
                else Assert.Contains(picked, tx => tx.Hash == payment.Hash);
            }
            finally
            {
                (TransactionData.ProposalMilliseconds, TransactionData.LoadedForTests,
                    TransactionData.FirstReadersSearchForTests, TransactionData.RestTurnsForTests) = prior;
            }
        }

        /// <summary>The time the proposal spends before its lanes (loading the pool, its facts, the lanes' orders) is counted in the lanes' time: with 3 s of it the lanes check fewer.</summary>
        [Fact]
        public async Task TheTimeBeforeTheLanes_IsCountedInTheLanesTime()
        {
            var now = TimeUtil.GetTime();
            foreach (var tx in Enumerable.Range(0, 60).Select(i => Paying(Funded(), now - 300 + i))) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
            async Task<int> ChecksWith(long loadMs)
            {
                using var slow = SlowRemovalsAndChecks(precheckMs: 1, fullCheckMs: 100, removalMs: 1);
                var clockNow = TransactionData.ProposalMilliseconds;
                var added = 0L;
                TransactionData.ProposalMilliseconds = () => clockNow() + Interlocked.Read(ref added);
                var priorLoaded = TransactionData.LoadedForTests;
                TransactionData.LoadedForTests = () => Interlocked.Add(ref added, loadMs);
                var checks = 0;
                var seam = TransactionData.FullCheckingForTests;
                TransactionData.FullCheckingForTests = t => { seam?.Invoke(t); checks++; };
                try { await TransactionData.ProcessTxPool(); }
                finally { (TransactionData.LoadedForTests, TransactionData.FullCheckingForTests) = (priorLoaded, seam); }
                return checks;
            }
            var quick = await ChecksWith(0);
            var slowLoad = await ChecksWith(3_000);
            Assert.True(slowLoad < quick, $"{slowLoad} checks after a 3 s load, {quick} after none");
        }

        /// <summary>
        /// The background read of the pool's facts: the mempool's upkeep starts it, it ends once nothing is left to read, and only
        /// one pass runs at a time (another asked meanwhile returns at once).
        /// </summary>
        [Fact]
        public async Task TheBackgroundRead_StartsWithTheUpkeep_EndsWhenDone_AndRunsOneAtATime()
        {
            var now = TimeUtil.GetTime();
            var rows = Enumerable.Range(0, 20).Select(i => Paying(Funded(), now - 300 + i)).ToList();
            foreach (var tx in rows) Pooled(tx);
            CandidateFacts.ForgetAllForTests();
            var priorRead = CandidateFacts.ReadingForTests;
            using var gate = new ManualResetEventSlim(false);
            using var inside = new ManualResetEventSlim(false);
            CandidateFacts.ReadingForTests = _ => { inside.Set(); gate.Wait(5_000); };
            try
            {
                var first = Task.Run(MempoolCleanupService.ReadPoolFacts);
                Assert.True(inside.Wait(5_000));
                Assert.Equal(-1, MempoolCleanupService.ReadPoolFacts()); // one at a time
                gate.Set();
                await first;
            }
            finally { CandidateFacts.ReadingForTests = priorRead; }
            CandidateFacts.ForgetAllForTests();
            MempoolCleanupService.Start();
            try
            {
                for (var waited = 0; waited < 100 && !rows.All(r => CandidateFacts.Holds(r.Hash)); waited++) await Task.Delay(100);
                Assert.All(rows, r => Assert.True(CandidateFacts.Holds(r.Hash))); // started with the upkeep, read them all
                Assert.Equal(0, MempoolCleanupService.ReadPoolFacts()); // nothing left: it ends
            }
            finally { MempoolCleanupService.Stop(); }
        }

        /// <summary>A row the mempool evicts for room, stale evidence it drops, and a stale validator exit it drops each take their facts with them.</summary>
        [Fact]
        public void EvictionEvidenceAndLifecycleRemovals_DropTheRowsFacts()
        {
            var now = TimeUtil.GetTime();
            var evicted = Paying(Funded(), now - 10);
            Pooled(evicted); MempoolEvictionUtility.NoteInserted(evicted);
            MempoolEvictionUtility.EvictLowestPriority(targetSize: 1); // room for nothing: it goes
            Assert.False(InPool(evicted));
            Assert.False(CandidateFacts.Holds(evicted.Hash));

            var signer = Funded();
            var row = StateData.GetSpecificAccountStateTrei(signer.Address)!;
            row.Nonce = 5;
            StateData.GetAccountStateTrei().UpdateSafe(row);
            var evidence = Sign(new Transaction { FromAddress = signer.Address, ToAddress = signer.Address, Amount = 0.0M, Nonce = 1, TransactionType = TransactionType.VALIDATOR_EVIDENCE, Data = "{}" }, (signer.Key, signer.Pub), now - 10);
            Pooled(evidence); CandidateFacts.Note(evidence);
            MempoolEvictionUtility.DropStaleEvidence(TransactionData.GetPool(), new[] { evidence });
            Assert.False(InPool(evidence));
            Assert.False(CandidateFacts.Holds(evidence.Hash));

            var staleExit = Sign(new Transaction { FromAddress = signer.Address, ToAddress = signer.Address, Amount = 0.0M, Fee = 0M, Nonce = 1, TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, Data = "{}" }, (signer.Key, signer.Pub), now - 10);
            staleExit.TransactionRating = TransactionRating.A;
            Assert.NotNull(TransactionData.GetPool().InsertSafe(staleExit)); CandidateFacts.Note(staleExit);
            var newExit = new Transaction { FromAddress = signer.Address, ToAddress = signer.Address, Amount = 0.0M, Fee = 0M, Nonce = 5, TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, Data = "{}", Hash = "new exit", Timestamp = now };
            MempoolEvictionUtility.SenderLimitRefusal(newExit);
            Assert.False(InPool(staleExit));
            Assert.False(CandidateFacts.Holds(staleExit.Hash));
        }

        /// <summary>Transfers admitted together have their facts read before the admission lock too.</summary>
        [Fact]
        public void TransfersAdmittedTogether_HaveTheirFactsReadOutsideTheLock()
        {
            var sender = Funded();
            var now = TimeUtil.GetTime();
            var transfers = Enumerable.Range(0, 3).Select(i =>
            {
                var tx = BadlySigned(sender, i, now - 10 + i, 0);
                tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
                tx.TransactionRating = TransactionRating.A;
                return tx;
            }).ToList();
            var underLock = new List<bool>();
            var prior = CandidateFacts.ReadingForTests;
            CandidateFacts.ReadingForTests = _ => { lock (underLock) underLock.Add(System.Threading.Monitor.IsEntered(MempoolEvictionUtility.AdmitLock)); };
            try { Assert.True(MempoolEvictionUtility.TryAdmitTransfersTogether(transfers, TransactionData.GetPool(), out var reason), reason); }
            finally { CandidateFacts.ReadingForTests = prior; }
            Assert.Equal(transfers.Count, underLock.Count);
            Assert.DoesNotContain(true, underLock);
        }
    }
}
