using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What the look-up by hash (TXV1Controller.GetTransactionStatus) says of a send that is in no block yet: by the wallet and sent raw, at once and after a restart.</summary>
    public partial class WalletSendPeerAnswerTests
    {
        private static async Task<JObject> StatusOf(string hash, long? fromBlock = null) => JObject.Parse(await new TXV1Controller().GetTransactionStatus(hash, fromBlock));

        private async Task<string> Sent(bool raw)
        {
            var tx = raw ? SignedTransfer() : null;
            var answer = raw ? JObject.Parse(await new TXV1Controller().SendRawTransaction(RawBody(tx!))) : await Send();
            Assert.Equal("Success", (string?)answer["Result"]);
            return (string)answer["Hash"]!;
        }

        /// <summary>To another address from here on: two sends of one amount to one address in one second are the same transaction.</summary>
        private void ToAnother() => _recipient = AccountData.CreateNewAccount(skipSave: true)!.Address;

        private async Task<JObject> Says(string status, string hash, params string[] message)
        {
            var answer = await StatusOf(hash);
            Assert.Equal((status, hash, false, false), ((string?)answer["Status"], (string?)answer["Hash"], (bool)answer["IsInBlock"]!, (bool)answer["IsFinal"]!));
            Assert.Equal(JTokenType.Null, answer["Outcome"]!.Type);
            Assert.Equal(Pooled(hash), (bool)answer["WaitsInMempool"]!);
            foreach (var part in message) Assert.Contains(part, (string?)answer["Message"]);
            return answer;
        }

        /// <summary>The peers' answers to the next send of it (MempoolBroadcastService, which sends what waits again).</summary>
        private static async Task SentAgain(string hash, P2PClient.RelayAnswers answers)
        {
            await With(answers, async () =>
            {
                MempoolBroadcastService.ResetForTests();
                Assert.True(await MempoolBroadcastService.SendOnceAsync(TransactionData.GetPool().FindOne(x => x.Hash == hash), 3));
                return Assert.IsType<bool>(await Within(5, () => !SendRecord.Of(hash)!.Asking));
            });
        }

        [Theory]
        [InlineData("TakenByPeers", 1, 2, 1, 0, 0, false)]
        [InlineData("TakenByPeers", 1, 2, 1, 0, 0, true)]
        [InlineData("Refused", 0, 3, 0, 0, 0, false)]
        [InlineData("Refused", 0, 3, 0, 0, 0, true)]
        [InlineData("HeldHere", 0, 0, 0, 0, 0, false)]
        [InlineData("HeldHere", 0, 0, 0, 0, 0, true)]
        [InlineData("Unknown", 0, 2, 1, 0, 0, false)]
        [InlineData("Unknown", 0, 1, 0, 1, 0, true)]
        [InlineData("Unknown", 0, 1, 0, 0, 1, true)]
        public async Task WhatThePeersAnswered_IsSaidLater_AndAfterARestart(string status, int took, int refused, int silent, int pushed, int notAsked, bool raw)
        {
            var hash = await With(new P2PClient.RelayAnswers(took, refused, silent, pushed, notAsked), () => Sent(raw));
            for (var restarted = 0; restarted < 2; restarted++)
            {
                var answer = await Says(status, hash, took > 0 ? "Do not make another" : "do not make another");
                Assert.True((bool)answer["Success"]!);
                Assert.Equal((took, refused, silent, pushed, notAsked), ((int)answer["PeersAccepted"]!, (int)answer["PeersRefused"]!, (int)answer["PeersSilent"]!, (int)answer["PushedToInbound"]!, (int)answer["PeersNotAsked"]!));
                Assert.InRange((long)answer["SentAt"]!, TimeUtil.GetTime() - 60, TimeUtil.GetTime());
                Restart();
            }
            Assert.Equal(status, (string?)(await StatusOf($" {hash.ToUpperInvariant()} "))["Status"]);
        }

        /// <summary>"Only this node has it" holds until a peer takes it: the sends after the first, also after a restart, are heard as well.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnceAPeerTakesItOnALaterSend_TheLookUpSaysSo(bool raw)
        {
            var hash = await Sent(raw);
            await Says("HeldHere", hash, "only this node has it");
            Restart();
            await ConnectPeer();
            MempoolBroadcastService.ResetForTests();

            Assert.True(await MempoolBroadcastService.SendOnceAsync(TransactionData.GetPool().FindOne(x => x.Hash == hash), 3));

            Assert.True(await Within(10, () => SendRecord.Of(hash)!.Took > 0));
            await Says("TakenByPeers", hash);
            Assert.Equal(hash, PeerHub.Got.Single().Hash);
            // Taken: sent again as any other, and what comes of that changes nothing.
            MempoolBroadcastService.ResetForTests();
            PeerHub.Answer = "TFVP";
            Assert.True(await MempoolBroadcastService.SendOnceAsync(TransactionData.GetPool().FindOne(x => x.Hash == hash), 3));
            Assert.True(await Within(10, () => PeerHub.Got.Count == 2));
            await Says("TakenByPeers", hash);
        }

        /// <summary>A peer that was silent once may have it, whatever others answer later; and one send with nobody there takes nothing back.</summary>
        [Fact]
        public async Task SeveralSends_ComeToWhatIsKnownOfAllOfThem()
        {
            var silent = await With(new P2PClient.RelayAnswers(0, 0, 1), () => Sent(raw: true));
            await SentAgain(silent, new P2PClient.RelayAnswers(0, 2, 0));
            await Says("Unknown", silent, "it is not known whether a peer has it");

            TransactionData.GetPool().DeleteAllSafe(); // (one waiting transaction a sender)
            ToAnother();
            var refused = await With(new P2PClient.RelayAnswers(0, 0, 0), () => Sent(raw: true));
            await SentAgain(refused, new P2PClient.RelayAnswers(0, 2, 0));
            await Says("Refused", refused);
            await SentAgain(refused, new P2PClient.RelayAnswers(0, 0, 0));
            Assert.Equal(2, (int)(await Says("Refused", refused))["PeersRefused"]!);
        }

        /// <summary>
        /// One that waits for two minutes or more goes out twice in one pass, the second time before the peers answered the first. That is no send
        /// whose answers were lost: once each is in, it is what they come to, in either order. Until then, and where the node stops before, it is not known.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 0)]
        public async Task TwoSendsUnderWayAtOnce_ComeToWhatBothWereAnswered(int first, int second)
        {
            var hash = await With(new P2PClient.RelayAnswers(0, 0, 0), () => Sent(raw: true));
            var asked = new List<TaskCompletionSource<P2PClient.RelayAnswers>>();
            var prior = TransactionData.HearPeers;
            TransactionData.HearPeers = _ => { asked.Add(new()); return asked[^1].Task; };
            try
            {
                MempoolBroadcastService.ResetForTests();
                var (once, again) = MempoolBroadcastService.ToSend(TransactionData.GetPool().FindAll().ToList(), TimeUtil.GetTime() + 130);
                Assert.True(await MempoolBroadcastService.SendOnceAsync(Assert.Single(once), 3));
                Assert.True(await MempoolBroadcastService.SendOnceAsync(Assert.Single(again), 7));
                Assert.Equal(2, asked.Count);
                await Says("Unknown", hash, "the peers' answers are not in");

                asked[first].SetResult(new P2PClient.RelayAnswers(0, 2, 0));
                Assert.True(await Within(5, () => SendRecord.Of(hash)!.Refused == 2));
                await Says("Unknown", hash, "the peers' answers are not in");
                Restart();
                await Says("Unknown", hash, "were lost when this node stopped");

                asked[second].SetResult(new P2PClient.RelayAnswers(0, 2, 0));
                Assert.True(await Within(5, () => !SendRecord.Of(hash)!.Asking));
                await Says("Refused", hash);
            }
            finally { TransactionData.HearPeers = prior; }
            await SentAgain(hash, new P2PClient.RelayAnswers(0, 3, 0)); // none is left under way
            await Says("Refused", hash);
        }

        /// <summary>The answers of one send were lost, as the node stopped or as asking failed: a peer may have it, whatever others answer later.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASendWhoseAnswersWereLost_MayHaveReachedAPeer(bool stopped)
        {
            var hash = await With(new P2PClient.RelayAnswers(0, 0, 0), () => Sent(raw: true));
            if (stopped)
            {
                var row = SendRecord.Of(hash)!;
                row.Asking = true; // as the process before this one left it
                DbContext.DB_Wallet.GetCollection<SendRecord>(SendRecord.CollectionName).Update(row);
            }
            else
            {
                var prior = TransactionData.HearPeers;
                TransactionData.HearPeers = _ => Task.FromException<P2PClient.RelayAnswers>(new InvalidOperationException("no peers to be read"));
                try { Assert.True(await MempoolBroadcastService.SendOnceAsync(TransactionData.GetPool().FindOne(x => x.Hash == hash), 3)); }
                finally { TransactionData.HearPeers = prior; }
                Assert.True(await Within(5, () => SendRecord.Of(hash) is { Asking: false, MayHaveReached: true }));
            }
            await SentAgain(hash, new P2PClient.RelayAnswers(0, 2, 0));
            await Says("Unknown", hash, "it is not known whether a peer has it");
        }

        /// <summary>The node stops while the peers are asked: what they answered is not known, and that is what it says.</summary>
        [Fact]
        public async Task ANodeThatStopsBeforeThePeersAnswered_SaysThatItDoesNotKnow()
        {
            var asked = new TaskCompletionSource<P2PClient.RelayAnswers>();
            var prior = TransactionData.HearPeers;
            TransactionData.HearPeers = _ => asked.Task;
            try
            {
                var tx = SignedTransfer();
                var send = new TXV1Controller().SendRawTransaction(RawBody(tx));
                Assert.True(await Within(10, () => SendRecord.Of(tx.Hash) != null));
                await Says("Unknown", tx.Hash, "the peers' answers are not in");
                Restart();
                var answer = await Says("Unknown", tx.Hash, "were lost when this node stopped");
                Assert.Equal(JTokenType.Null, answer["PeersAccepted"]!.Type);
                asked.SetResult(new P2PClient.RelayAnswers(0, 0, 0));
                await send;
            }
            finally { TransactionData.HearPeers = prior; }
        }

        [Fact]
        public async Task OneThatLeftTheMempool_IsNeitherHeldHere_NorSaidToWait()
        {
            var held = await With(new P2PClient.RelayAnswers(0, 0, 0), () => Sent(raw: false));
            TransactionData.GetPool().DeleteAllSafe();
            await Says("Unknown", held, "no longer waits", "Check it again before you make another");
            ToAnother();
            var taken = await With(new P2PClient.RelayAnswers(1, 0, 0), () => Sent(raw: false));
            TransactionData.GetPool().DeleteAllSafe();
            await Says("TakenByPeers", taken, "no longer waits", "Do not make another while a block can still take it");
        }

        /// <summary>As many of the sender's wait as the mempool takes of one address: it refuses the next.</summary>
        private void NoRoomForAnother()
        {
            TransactionData.GetPool().InsertBulkSafe(Enumerable.Range(0, 200).Select(i => new Transaction
            {
                Hash = $"waiting{i}", FromAddress = _sender.Address, ToAddress = _recipient, Nonce = 1_000 + i, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), TransactionRating = TransactionRating.A, Signature = "x", Data = "",
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();
        }

        /// <summary>One this node's own mempool refused is "not sent", with the reason, after a restart too. Once it is sent after all it is not any more, and a refusal later takes nothing back.</summary>
        [Fact]
        public async Task OneMadeAndNotSent_IsSaidToBe_UntilItIsSent()
        {
            NoRoomForAnother();
            var tx = SignedTransfer();
            Assert.NotNull(await TransactionData.SendOwn(tx, _sender.Address, tx.Fee + tx.Amount));
            await Says("NotSent", tx.Hash, "not sent to anybody: this node's mempool did not take it");
            Restart();
            Assert.Equal(JTokenType.Null, (await Says("NotSent", tx.Hash))["SentAt"]!.Type);
            TransactionData.GetPool().InsertSafe(tx); // a peer brings it: given to that one elsewhere
            await Says("Unknown", tx.Hash, "no record of sending it itself");

            TransactionData.GetPool().DeleteAllSafe();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            await With(new P2PClient.RelayAnswers(1, 0, 0), () => TransactionData.SendOwn(tx, _sender.Address, 0M));
            await Says("TakenByPeers", tx.Hash);
            TransactionData.NoteNotSent(tx, "a second send of it was refused");
            await Says("TakenByPeers", tx.Hash);
        }

        [Fact]
        public async Task OneThisNodeKnowsNothingOf_IsUnknown_NeverNotSent()
        {
            var answer = await Says("Unknown", new string('a', 64), "knows nothing of it", "does not say that it was not sent", "check it again before you make another");
            Assert.False((bool)answer["Success"]!);
            foreach (var text in new[] { "", "abc", new string('g', 64), new string('a', 65) })
            {
                var malformed = await StatusOf(text);
                Assert.Equal((false, true), ((bool)malformed["Success"]!, ((string)malformed["Message"]!).Contains("not a transaction's hash")));
            }
            // From a peer, or sent by the node itself: it waits here, and that is all that is known.
            var tx = SignedTransfer();
            TransactionData.GetPool().InsertSafe(tx);
            Assert.True((bool)(await Says("Unknown", tx.Hash, "It waits in this node's mempool", "no record of sending it itself"))["Success"]!);
        }

        /// <summary>A record goes after a month; the ones since stay. Also on a node that from then on only refuses what it is to send.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheRecords_AreKeptForAMonth(bool refusedSince)
        {
            var old = await With(new P2PClient.RelayAnswers(1, 0, 0), () => Sent(raw: true));
            var row = SendRecord.Of(old)!;
            row.SentAt -= SendRecord.KeptSeconds + 1;
            DbContext.DB_Wallet.GetCollection<SendRecord>(SendRecord.CollectionName).Update(row);
            TransactionData.GetPool().DeleteAllSafe();
            SendRecord.PruneAgainForTests();
            ToAnother();
            var tx = SignedTransfer();
            if (refusedSince) NoRoomForAnother();
            Assert.Equal(refusedSince, await With(new P2PClient.RelayAnswers(1, 0, 0), () => TransactionData.SendOwn(tx, _sender.Address, tx.Fee + tx.Amount)) != null);
            Assert.Null(SendRecord.Of(old));
            Assert.Equal(refusedSince, SendRecord.Of(tx.Hash)!.WhyNotSent != null);
        }

        /// <summary>A record that cannot be written is not in the way of the send, nor of its answer.</summary>
        [Fact]
        public async Task ASendWhoseRecordCannotBeKept_GoesOutAllTheSame()
        {
            DbContext.DB_Wallet.GetCollection(SendRecord.CollectionName).EnsureIndex("NoTwo", LiteDB.BsonExpression.Create("$.Took"), unique: true);
            DbContext.DB_Wallet.GetCollection(SendRecord.CollectionName).Insert(new LiteDB.BsonDocument { ["_id"] = "another", ["Took"] = 0 });
            await ConnectPeer();
            var hash = await Sent(raw: false);
            Assert.Equal(hash, PeerHub.Got.Single().Hash);
            Assert.Null(SendRecord.Of(hash));
            await Says("Unknown", hash, "no record of sending it itself");
        }
    }
}
