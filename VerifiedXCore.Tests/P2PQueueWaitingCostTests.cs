using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using System.Net;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A request's cost counts against the per-peer and global budgets from the moment it is admitted,
    /// including while it waits for its processing slot.
    /// </summary>
    public class P2PQueueWaitingCostTests : IDisposable
    {
        private const int OneMb = 1_000_000;

        private readonly int _priorGlobalConnections;
        private readonly long _priorGlobalBuffer;
        private readonly long _priorBeaconBuffer;
        private readonly Account? _priorAdjudicateAccount;

        public P2PQueueWaitingCostTests()
        {
            _priorGlobalConnections = Globals.GlobalConnectionCount;
            _priorGlobalBuffer = Globals.PeerRequestBytes;
            _priorBeaconBuffer = Globals.GlobalBufferCost;
            _priorAdjudicateAccount = Globals.AdjudicateAccount;
            Globals.GlobalConnectionCount = 0;
            Globals.PeerRequestBytes = 0;
            Globals.GlobalBufferCost = 0;
            Globals.MessageLocks.Clear();
            Globals.AdjNodes.Clear();
            Globals.Nodes.Clear();
            Globals.AdjudicateAccount = null;
        }

        public void Dispose()
        {
            Globals.MessageLocks.Clear();
            Globals.GlobalConnectionCount = _priorGlobalConnections;
            Globals.PeerRequestBytes = _priorGlobalBuffer;
            Globals.GlobalBufferCost = _priorBeaconBuffer;
            Globals.AdjudicateAccount = _priorAdjudicateAccount;
        }

        [Fact]
        public async Task WaitingBlockRequests_CountAgainstThePeerBudget()
        {
            const string ip = "10.42.0.1";
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // The first request takes the peer's single block slot and holds it; the rest wait behind it.
            var requests = new List<Task<bool>>();
            for (var i = 0; i < 15; i++)
                requests.Add(Send(ip, OneMb, SignalRMessageType.Block, gate.Task));

            var peer = Globals.MessageLocks[ip];
            var refused = requests.Count(t => t.IsFaulted && t.Exception!.InnerException is HubException);

            Assert.Equal(5, refused);
            Assert.Equal(10, requests.Count(t => !t.IsCompleted));
            Assert.True(peer.BufferCost <= Globals.MaxPeerRequestBytesPerIP, $"peer budget charged {peer.BufferCost}");
            Assert.Equal(10L * OneMb, Globals.PeerRequestBytes);

            Interlocked.Exchange(ref peer.DelayLevel, 0);
            gate.SetResult(true);
            foreach (var admitted in requests.Where(t => !t.IsFaulted))
                Assert.True(await admitted);

            Assert.Equal(0, peer.BufferCost);
            Assert.Equal(0L, Globals.PeerRequestBytes);
        }

        [Fact]
        public async Task WaitingRequests_CountAgainstTheGlobalBudget()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            const int cost = 1_600_000;

            // 50 peers, three requests each (one running, two waiting): 240 MB asked of a 200 MB budget.
            var requests = new List<Task<bool>>();
            for (var p = 0; p < 50; p++)
                for (var i = 0; i < 3; i++)
                    requests.Add(Send($"10.43.0.{p + 1}", cost, SignalRMessageType.Block, gate.Task));

            var refused = requests.Count(t => t.IsFaulted && t.Exception!.InnerException is HubException);
            Assert.True(refused > 0, "requests past the global budget must be refused");
            Assert.True(Globals.PeerRequestBytes <= Globals.MaxPeerRequestBytesAllIPs, $"global budget charged {Globals.PeerRequestBytes}");
            Assert.Equal((long)(requests.Count - refused) * cost, Globals.PeerRequestBytes);

            foreach (var peer in Globals.MessageLocks.Values)
                Interlocked.Exchange(ref peer.DelayLevel, 0);
            gate.SetResult(true);
            foreach (var admitted in requests.Where(t => !t.IsFaulted))
                Assert.True(await admitted);

            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.All(Globals.MessageLocks.Values, peer => Assert.Equal(0, peer.BufferCost));
        }

        [Fact]
        public async Task RefusedRequest_LeavesBothBudgetsUnchanged()
        {
            const string ip = "10.44.0.1";
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var held = Send(ip, 6 * OneMb, SignalRMessageType.Block, gate.Task);
            var peer = Globals.MessageLocks[ip];

            await Assert.ThrowsAsync<HubException>(() => Send(ip, 6 * OneMb, SignalRMessageType.Block, gate.Task));
            Assert.Equal(6 * OneMb, peer.BufferCost);
            Assert.Equal(6L * OneMb, Globals.PeerRequestBytes);

            Interlocked.Exchange(ref peer.DelayLevel, 0);
            gate.SetResult(true);
            Assert.True(await held);
        }

        [Fact]
        public async Task NewPeer_LargeFirstRequestAndFollowUps_AreServed()
        {
            const string ip = "10.45.0.1";

            // A first request above half the peer budget is served, and the budget is free again afterwards.
            Assert.True(await Send(ip, 6 * OneMb, SignalRMessageType.Block, Task.FromResult(true)));
            var peer = Globals.MessageLocks[ip];
            Assert.Equal(0, peer.BufferCost);

            Interlocked.Exchange(ref peer.DelayLevel, 0);
            Assert.True(await Send(ip, 6 * OneMb, SignalRMessageType.Block, Task.FromResult(true)));
            Interlocked.Exchange(ref peer.DelayLevel, 0);
            Assert.True(await Send(ip, 1024, SignalRMessageType.Transaction, Task.FromResult(true)));

            Assert.Equal(0, peer.BufferCost);
            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.Equal(0, Globals.GlobalConnectionCount);
        }

        [Fact]
        public async Task NewPeer_FirstRequestAboveThePeerBudget_IsRefusedAndChargesNothing()
        {
            const string ip = "10.46.0.1";

            await Assert.ThrowsAsync<HubException>(() =>
                Send(ip, Globals.MaxPeerRequestBytesPerIP + 1, SignalRMessageType.Block, Task.FromResult(true)));

            Assert.Equal(0, Globals.MessageLocks[ip].BufferCost);
            Assert.Equal(0L, Globals.PeerRequestBytes);
        }

        [Fact]
        public async Task ConcurrentPeers_NeverHoldMoreThanTheGlobalBudget()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            const int peers = 150;
            const int cost = 2 * OneMb;
            var running = 0;
            var refused = 0;

            // 150 peers at once, 2 MB each: 300 MB asked of a 200 MB budget, with the admissions racing.
            var requests = Enumerable.Range(1, peers).Select(p => Task.Run(async () =>
            {
                try
                {
                    return await P2PServer.SignalRQueue(Context($"10.47.{p / 200}.{p % 200 + 1}"), cost, SignalRMessageType.Block, async () =>
                    {
                        Interlocked.Increment(ref running);
                        return await gate.Task;
                    });
                }
                catch (HubException)
                {
                    Interlocked.Increment(ref refused);
                    return false;
                }
            })).ToList();

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (Volatile.Read(ref running) + Volatile.Read(ref refused) < peers && DateTime.UtcNow < deadline)
                await Task.Delay(10);

            Assert.Equal(peers, running + refused);
            Assert.True((long)running * cost <= Globals.MaxPeerRequestBytesAllIPs, $"{running} requests admitted");
            Assert.Equal((long)running * cost, Globals.PeerRequestBytes);

            gate.SetResult(true);
            await Task.WhenAll(requests);

            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.All(Globals.MessageLocks.Values, peer => Assert.Equal(0, peer.BufferCost));
        }

        [Fact]
        public void TransactionCost_CountsEveryTextField()
        {
            var padded = new string('a', 500_000);
            var tx = new Transaction { Hash = padded, ToAddress = padded, FromAddress = padded, Signature = padded, Data = null };

            Assert.True(P2PServer.TransactionQueueCost(tx) >= 4 * padded.Length);
            Assert.Equal(1024 + 20, P2PServer.TransactionQueueCost(new Transaction { Data = "0123456789" }));
            Assert.Equal(1024, P2PServer.TransactionQueueCost(null));
        }

        [Fact]
        public void TransactionCost_IsTheMemoryItsDecodedTextHolds()
        {
            // A character of decoded text is two bytes in memory, whatever it was on the wire.
            var data = new string('d', 1_000_000);
            var tx = new Transaction { Hash = new string('h', 64), ToAddress = new string('t', 34), FromAddress = new string('f', 34), Signature = new string('s', 190), Data = data };

            Assert.Equal(1024 + 2 * (1_000_000 + 64 + 34 + 34 + 190), P2PServer.TransactionQueueCost(tx));
            Assert.True(P2PServer.TransactionQueueCost(tx) >= sizeof(char) * data.Length);
        }

        [Fact]
        public async Task TransactionsOfOnePeer_AreAdmittedUpToThePeerBudgetOfMemory()
        {
            const string ip = "10.48.0.1";
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Near the largest a hub message carries: each holds 2.3 MB of text once decoded.
            var tx = new Transaction { Data = new string('d', 1_150_000) };

            var requests = Enumerable.Range(0, 6)
                .Select(_ => Send(ip, P2PServer.TransactionQueueCost(tx), SignalRMessageType.Transaction, gate.Task)).ToList();

            var admitted = requests.Count(t => !t.IsFaulted);
            Assert.Equal(4, admitted);
            Assert.True((long)admitted * sizeof(char) * tx.Data.Length <= Globals.MaxPeerRequestBytesPerIP, "what the admitted requests hold is within the budget");

            Interlocked.Exchange(ref Globals.MessageLocks[ip].DelayLevel, 0);
            gate.SetResult(true);
            foreach (var request in requests.Where(t => !t.IsFaulted))
                Assert.True(await request);
        }

        [Fact]
        public async Task LargestBlockOnEveryHub_AndTransactionsUnderWay_OfOnePeer_AreAllAdmitted_AndMoreIsRefused()
        {
            const string ip = "10.49.0.1";
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // The largest block a producer builds, a megabyte of pool, in the transactions that cost the most to hold
            // (the fewest and longest), with its certificate. A validator pushes it to this node's three peer hubs.
            static Transaction Tx(int dataChars) => new()
            {
                Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34),
                Signature = new string('s', 190), Data = new string('d', dataChars), Amount = 1.5M, Fee = 0.00001M,
            };
            var vault = Tx(Globals.MaxVbtcVaultTxSizeBytes - 1024);
            var block = new Block
            {
                Height = 10, Hash = new string('h', 64), PrevHash = new string('p', 64), Validator = new string('x', 34),
                ValidatorSignature = new string('s', 190), ChainRefId = "ref", StateRoot = new string('r', 64), MerkleRoot = new string('m', 64),
                Transactions = Enumerable.Range(0, 1024 * 1024 / JsonConvert.SerializeObject(vault).Length).Select(_ => vault).ToList(),
                ConsensusCertificate = new ConsensusCertificate
                {
                    Attestations = Enumerable.Range(0, 5).Select(i => new CasterAttestation { CasterAddress = new string('c', 34), Signature = new string('s', 190), Text = new string('t', 512) }).ToList(),
                },
            };
            // Transactions of the largest ordinary size, still on their way through this node from the same peer.
            var tx = Tx(LedgerIntegrityRules.DefaultMaxTxSizeBytes - 1024);
            const int hubs = 3, transactions = 58;

            // Counted as text, a byte a character, the flow is within the 5 MB of text one peer may have under way.
            var text = hubs * BlockStaging.LocalSize(block)
                + transactions * (1024L + tx.Data.Length + tx.Hash.Length + tx.ToAddress.Length + tx.FromAddress.Length + tx.Signature.Length);
            Assert.InRange(text, 4_900_000, Globals.MaxBufferCostPerIP);

            var requests = new List<Task<bool>>();
            for (var i = 0; i < transactions + hubs; i++)
            {
                requests.Add(i < transactions
                    ? Send(ip, P2PServer.TransactionQueueCost(tx), SignalRMessageType.Transaction, gate.Task)
                    : Send(ip, BlockStaging.QueueCost(block), SignalRMessageType.Block, gate.Task));
                // The pace of the requests is not what is measured here.
                Interlocked.Exchange(ref Globals.MessageLocks[ip].DelayLevel, 0);
            }

            var peer = Globals.MessageLocks[ip];
            Assert.DoesNotContain(requests, t => t.IsFaulted);
            // What is held for it is counted in full: two bytes and more for each character of that text.
            Assert.InRange((long)peer.BufferCost, sizeof(char) * (text - (hubs + transactions) * 1024L), (long)Globals.MaxPeerRequestBytesPerIP);

            // The same peer sending on: what would pass the budget of memory is dropped, and charges nothing.
            var held = peer.BufferCost;
            var more = new[]
            {
                Send(ip, BlockStaging.QueueCost(block), SignalRMessageType.Block, gate.Task),
                Send(ip, P2PServer.TransactionQueueCost(vault), SignalRMessageType.Transaction, gate.Task),
            };
            var dropped = more.Count(t => t.IsFaulted && t.Exception!.InnerException is HubException);
            var heldAfter = peer.BufferCost;

            Interlocked.Exchange(ref peer.DelayLevel, 0);
            gate.SetResult(true);
            foreach (var request in requests)
                Assert.True(await request);
            Assert.Equal(more.Length, dropped);
            Assert.Equal(held, heldAfter);
            Assert.Equal(0, peer.BufferCost);
        }

        /// <summary>A block whose membership run is <paramref name="records"/>, as a peer may send it.</summary>
        private static Block BlockWithRun(List<CasterMembershipRecord>? records) => new()
        {
            Height = 10, Hash = new string('h', 64), PrevHash = new string('p', 64), Validator = new string('x', 34),
            ChainRefId = "ref", Transactions = new List<Transaction>(), MembershipRun = records,
        };

        private static List<CasterMembershipRecord> EmptyEntries(int count) => Enumerable.Repeat<CasterMembershipRecord>(null!, count).ToList();

        /// <summary>A membership record as a committee signs it: three casters, two signatures.</summary>
        private static CasterMembershipRecord SignedRecord(long seq) => new()
        {
            RecordSeq = seq, EffectiveFromHeight = 100 + seq, PrevRecordHash = new string('p', 64), RecordHash = new string('r', 64),
            ChangeType = "Promotion", ChangedAddress = new string('c', 34), EpochHash = new string('e', 64),
            Casters = Enumerable.Range(0, 3).Select(_ => new CasterInfo { Address = new string('a', 34), PeerIP = "10.0.0.1", PublicKey = new string('k', 130) }).ToList(),
            Signatures = Enumerable.Range(0, 2).Select(_ => new RecordSignature { SignerAddress = new string('s', 34), Signature = new string('g', 190) }).ToList(),
        };

        [Fact]
        public void MembershipRun_EveryEntryIsCharged_AnEmptyOneToo()
        {
            var none = BlockStaging.QueueCost(BlockWithRun(null));

            Assert.Equal(none, BlockStaging.QueueCost(BlockWithRun(new List<CasterMembershipRecord>())));
            Assert.Equal(none + BlockStaging.HeldObjectBytes, BlockStaging.QueueCost(BlockWithRun(EmptyEntries(1))));
            Assert.Equal(none + 100_000L * BlockStaging.HeldObjectBytes, BlockStaging.QueueCost(BlockWithRun(EmptyEntries(100_000))));
        }

        [Fact]
        public void MembershipRun_OfSignedRecords_IsChargedAsBefore()
        {
            static long Text(int chars) => 32 + 2L * chars;
            // One record: the object, its five texts, three casters and two signatures, each an object with its texts.
            var oneRecord = BlockStaging.HeldObjectBytes + Text(64) + Text(64) + Text("Promotion".Length) + Text(34) + Text(64)
                + 3 * (BlockStaging.HeldObjectBytes + Text(34) + Text("10.0.0.1".Length) + Text(130))
                + 2 * (BlockStaging.HeldObjectBytes + Text(34) + Text(190));
            var none = BlockStaging.QueueCost(BlockWithRun(null));
            var run = Enumerable.Range(1, MembershipChain.MaxActivationRunRecords).Select(i => SignedRecord(i)).ToList();

            Assert.Equal(none + oneRecord, BlockStaging.QueueCost(BlockWithRun(run.Take(1).ToList())));
            Assert.Equal(none + run.Count * oneRecord, BlockStaging.QueueCost(BlockWithRun(run)));
        }

        [Fact]
        public async Task BlocksWithRunsOfEmptyEntries_AreAdmittedUpToThePeerBudget_AndTheNextIsRefused()
        {
            const string ip = "10.53.0.1";
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Each block's run of empty entries is charged a little over a third of the peer's budget.
            var block = BlockWithRun(EmptyEntries(Globals.MaxPeerRequestBytesPerIP / 3 / BlockStaging.HeldObjectBytes + 1));
            var cost = BlockStaging.QueueCost(block);
            Assert.InRange(cost, Globals.MaxPeerRequestBytesPerIP / 3 + 1, Globals.MaxPeerRequestBytesPerIP / 2);

            var admitted = new List<Task<bool>>();
            for (var i = 0; i < 2; i++)
            {
                admitted.Add(Send(ip, cost, SignalRMessageType.Block, gate.Task));
                Interlocked.Exchange(ref Globals.MessageLocks[ip].DelayLevel, 0); // the pace is not what is measured here
            }
            var peer = Globals.MessageLocks[ip];
            Assert.DoesNotContain(admitted, t => t.IsFaulted);
            Assert.Equal(2 * cost, peer.BufferCost);

            await Assert.ThrowsAsync<HubException>(() => Send(ip, cost, SignalRMessageType.Block, gate.Task));
            Assert.Equal(2 * cost, peer.BufferCost);
            Assert.Equal(2L * cost, Globals.PeerRequestBytes);

            Interlocked.Exchange(ref peer.DelayLevel, 0);
            gate.SetResult(true);
            foreach (var request in admitted)
                Assert.True(await request);
            Assert.Equal(0, peer.BufferCost);
            Assert.Equal(0L, Globals.PeerRequestBytes);
        }

        /// <summary>Twenty IPs, each with one request of its whole budget under way on the peer hubs.</summary>
        private static List<Task<bool>> TwentyPeersAtTheirFullBudget(Task<bool> work) => Enumerable.Range(1, 20)
            .Select(p => Send($"10.50.0.{p}", Globals.MaxPeerRequestBytesPerIP, SignalRMessageType.Block, work)).ToList();

        [Fact]
        public async Task TwentyPeersAtTheirFullBudget_AreAdmitted_AndTheNextRequestIsRefused()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var requests = TwentyPeersAtTheirFullBudget(gate.Task);

            Assert.DoesNotContain(requests, t => t.IsFaulted);
            Assert.Equal(Globals.MaxPeerRequestBytesAllIPs, Globals.PeerRequestBytes);
            Assert.Equal(20L * Globals.MaxPeerRequestBytesPerIP, Globals.PeerRequestBytes);

            // The total is full: one more request, from an IP with nothing under way, is refused and charges nothing.
            var next = Send("10.50.0.21", 1024, SignalRMessageType.Query, gate.Task);
            Assert.True(next.IsFaulted && next.Exception!.InnerException is HubException, "a request past the peer hubs' total must be refused");
            Assert.Equal(Globals.MaxPeerRequestBytesAllIPs, Globals.PeerRequestBytes);
            Assert.True(!Globals.MessageLocks.TryGetValue("10.50.0.21", out var refused) || refused.BufferCost == 0);

            gate.SetResult(true);
            foreach (var request in requests)
                Assert.True(await request);
            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.Equal(0, Globals.GlobalConnectionCount);
        }

        [Fact]
        public async Task PeerRequestsFillingTheirTotal_LeaveTheBeaconHubItsOwn()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = TwentyPeersAtTheirFullBudget(gate.Task);
            Assert.Equal(Globals.MaxPeerRequestBytesAllIPs, Globals.PeerRequestBytes);

            // Nothing of it is counted against the beacon hub, which answers.
            Assert.Equal(0L, Globals.GlobalBufferCost);
            Assert.Equal("answered", await P2PBeaconServer.SignalRQueue(Context("10.51.0.1"), 1024, () => Task.FromResult("answered")));
            Assert.Equal(0L, Globals.GlobalBufferCost);
            Assert.Equal(Globals.MaxPeerRequestBytesAllIPs, Globals.PeerRequestBytes);

            gate.SetResult(true);
            foreach (var request in requests)
                Assert.True(await request);
            Assert.Equal(0L, Globals.PeerRequestBytes);
        }

        [Fact]
        public async Task BeaconRequestsFillingTheirTotal_LeaveThePeerHubsTheirOwn()
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Twenty IPs with 5 MB each under way on the beacon hub: its 100 MB, and it refuses the next.
            var beacon = Enumerable.Range(1, 20)
                .Select(p => P2PBeaconServer.SignalRQueue(Context($"10.52.0.{p}"), Globals.MaxBufferCostPerIP, () => gate.Task)).ToList();
            Assert.Equal(Globals.MaxGlobalBufferCost, Globals.GlobalBufferCost);
            await Assert.ThrowsAsync<HubException>(() => P2PBeaconServer.SignalRQueue(Context("10.52.0.21"), 1024, () => Task.FromResult(true)));

            // Nothing of it is counted against the peer hubs, which take a block and a transaction.
            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.True(await Send("10.53.0.1", 2 * OneMb, SignalRMessageType.Block, Task.FromResult(true)));
            Assert.True(await Send("10.53.0.2", 1024, SignalRMessageType.Transaction, Task.FromResult(true)));
            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.Equal(Globals.MaxGlobalBufferCost, Globals.GlobalBufferCost);

            gate.SetResult(true);
            foreach (var request in beacon)
                Assert.True(await request);
            Assert.Equal(0L, Globals.GlobalBufferCost);
        }

        [Fact]
        public async Task RequestThatThrows_GivesBackWhatItHeld_OnBothCounts()
        {
            const string ip = "10.54.0.1";

            // The queue logs a handler's failure and answers nothing; what the request held is free again.
            var answer = await P2PServer.SignalRQueue<string?>(Context(ip), 3 * OneMb, SignalRMessageType.Block,
                async () => { await Task.Yield(); throw new InvalidOperationException("handler failed"); });

            Assert.Null(answer);
            Assert.Equal(0, Globals.MessageLocks[ip].BufferCost);
            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.Equal(0L, Globals.GlobalBufferCost);
            Assert.Equal(0, Globals.GlobalConnectionCount);

            // One that throws before it first waits, too.
            Assert.Null(await P2PServer.SignalRQueue<string?>(Context(ip), 3 * OneMb, SignalRMessageType.Transaction,
                () => throw new InvalidOperationException("handler failed")));
            Assert.Equal(0, Globals.MessageLocks[ip].BufferCost);
            Assert.Equal(0L, Globals.PeerRequestBytes);
            Assert.Equal(0, Globals.GlobalConnectionCount);
        }

        private static Task<bool> Send(string ip, int cost, SignalRMessageType type, Task<bool> work)
        {
            return P2PServer.SignalRQueue(Context(ip), cost, type, () => work);
        }

        private static HubCallerContext Context(string ipAddress)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connectionFeature = new Mock<IHttpConnectionFeature>();
            connectionFeature.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse(ipAddress));
            features.Set(connectionFeature.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            return context.Object;
        }
    }
}
