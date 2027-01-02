using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR.Client;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.BrowserWalletServices;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What each outcome of a send is answered with, in the message as in the fields, and what is left of it after a restart.</summary>
    public partial class WalletSendPeerAnswerTests
    {
        private static async Task<T> With<T>(P2PClient.RelayAnswers answers, Func<Task<T>> send)
        {
            var prior = TransactionData.HearPeers;
            TransactionData.HearPeers = _ => Task.FromResult(answers);
            try { return await send(); }
            finally { TransactionData.HearPeers = prior; }
        }

        /// <summary>The node stops and starts: its stores are closed and opened again, and nothing it noted in memory is left.</summary>
        private static void Restart()
        {
            DbContext.CloseDB();
            DbContext.Initialize();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            MempoolBroadcastService.ResetForTests();
        }

        /// <summary>Every peer refuses, the answers are mixed, no peer is there, none answers in time, and one is not asked in time.</summary>
        public static TheoryData<string, int, int, int, int> NoPeerTookIt => new()
        {
            // status, refused, silent, pushed to peers connected in, not asked
            { "Refused", 3, 0, 0, 0 },
            { "Unknown", 2, 1, 0, 0 },
            { "HeldHere", 0, 0, 0, 0 },
            { "Unknown", 0, 2, 0, 0 },
            { "Unknown", 1, 0, 0, 1 },
            { "Unknown", 1, 0, 1, 0 },
        };

        /// <summary>
        /// A send no peer took keeps its original hash, is never answered as broadcast nor as failed, and says in one word what is known. After
        /// a restart it still waits, in the mempool and in the wallet, and goes out to the peers again: the same transaction.
        /// </summary>
        [Theory]
        [MemberData(nameof(NoPeerTookIt))]
        public async Task ASendNoPeerTook_SaysSoInItsMessage_AndStillGoesOutAfterARestart(string status, int refused, int silent, int pushed, int notAsked)
        {
            var answer = await With(new P2PClient.RelayAnswers(0, refused, silent, pushed, notAsked), SendThroughTheApi);

            Assert.Equal("Success", (string?)answer["Result"]);
            var hash = (string)answer["Hash"]!;
            Assert.False((bool)answer["Relayed"]!);
            Assert.Equal(status, (string?)answer["RelayStatus"]);
            Assert.Equal((string?)answer["Warning"], (string?)answer["Message"]); // not "has been broadcasted"
            Assert.Contains(hash, (string)answer["Message"]!);
            Assert.Contains("do not send it again", (string)answer["Message"]!);

            Restart();

            Assert.Equal(new[] { hash }, TransactionData.GetPool().Find(x => x.FromAddress == _sender.Address).Select(x => x.Hash).ToArray());
            Assert.Equal(TransactionStatus.Pending, TransactionData.GetAll().FindOne(x => x.Hash == hash).TransactionStatus);
            await ConnectPeer();
            var again = Assert.Single(MempoolBroadcastService.ToSend(TransactionData.GetMempool()!, TimeUtil.GetTime() + 30).First);
            Assert.True(await MempoolBroadcastService.SendOnceAsync(again, 3));
            Assert.True(await Within(10, () => PeerHub.Got.Any()));
            Assert.Equal(hash, PeerHub.Got.Single().Hash);
        }

        /// <summary>A peer takes it: answered as broadcast, and the same after a restart.</summary>
        [Fact]
        public async Task ASendAPeerTook_SaysItWasBroadcast_AndStillWaitsAfterARestart()
        {
            var answer = await With(new P2PClient.RelayAnswers(1, 2, 1), SendThroughTheApi);

            Assert.Equal("Success", (string?)answer["Result"]);
            Assert.Null(answer["Relayed"]);
            Assert.Contains("broadcast", (string)answer["Message"]!);
            Restart();
            Assert.True(Pooled((string)answer["Hash"]!));
        }

        /// <summary>What an accepted answer says after its first sentence (what comes next) stays; a message of the hash alone stays too.</summary>
        [Fact]
        public void OnlyTheSentenceThatSaysItWasSent_GivesWayToTheWarning()
        {
            var hash = new string('a', 64);
            var note = new TransactionData.NotRelayedNote(hash, true, new P2PClient.RelayAnswers(0, 2, 0));
            var warning = NotRelayedAnswer.Warning(note);
            string Said(string message) => (string)JObject.Parse(NotRelayedAnswer.MarkText(
                new JObject { ["Success"] = true, ["Message"] = message, ["Hash"] = hash }.ToString(), new[] { note }))["Message"]!;

            Assert.Equal($"{warning} Complete the withdrawal once it is mined.", Said("Withdrawal request has been broadcasted. Complete the withdrawal once it is mined."));
            Assert.Equal(warning, Said("Transaction has been broadcasted."));
            Assert.Equal(hash, Said(hash));
        }

        /// <summary>
        /// A send this node's own mempool refuses, answered through <see cref="TransactionData.SubmitOwnTransaction"/> (a vault's move, evidence, a
        /// cancellation vote): its id and that it was not sent are in the answer. One this node sends by itself marks no answer.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASendTheOwnMempoolRefuses_IsNamedInTheAnswer_WhenARouteWaitsForIt(bool byARoute)
        {
            var tx = SignedTransfer();
            TransactionData.GetPool().InsertBulkSafe(Enumerable.Range(0, 200).Select(i => new Transaction // more than a sender may have waiting
            {
                Hash = $"waiting{i}", FromAddress = _sender.Address, ToAddress = _recipient, Nonce = 1_000 + i, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), TransactionRating = TransactionRating.A, Signature = "x", Data = "",
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();

            string? refused = null;
            var answer = JObject.Parse((string)((ObjectResult)await ThroughTheApiFilter("VBTC", "RequestS3CVaultMove", async () =>
            {
                refused = await TransactionData.SubmitOwnTransaction(tx, _sender.Address, tx.Fee + tx.Amount, waitForAPeer: byARoute);
                return new ObjectResult(new JObject { ["Success"] = refused == null, ["Message"] = refused }.ToString());
            })).Value!);

            Assert.StartsWith(TransactionData.MempoolRefusedPrefix, refused);
            Assert.Equal((false, refused), ((bool)answer["Success"]!, (string?)answer["Message"]));
            Assert.Equal(byARoute ? (tx.Hash, "NotSent") : (null, null), ((string?)answer["Hash"], (string?)answer["RelayStatus"]));
            Assert.False(Pooled(tx.Hash));
        }

        /// <summary>An answer about several sends (a withdrawal's share of each vault): each part is marked for its own transaction, also when another failed.</summary>
        [Fact]
        public void EachPartOfAnAnswerAboutSeveralSends_IsMarkedForItsOwnTransaction()
        {
            string Hash(char c) => new(c, 64);
            var notes = new[]
            {
                new TransactionData.NotRelayedNote(Hash('a'), true, new P2PClient.RelayAnswers(0, 2, 0)),
                new TransactionData.NotRelayedNote(Hash('b'), true, new P2PClient.RelayAnswers(0, 0, 1)),
            };
            VBTCService.MultiWithdrawalCompletionResult Share(string? tx) => new() { SmartContractUID = "vault", Success = tx != null, VFXTxHash = tx, ErrorMessage = tx == null ? "refused" : null };
            var answer = JObject.Parse(NotRelayedAnswer.MarkText(JsonConvert.SerializeObject(new
            {
                Success = false, Message = "3/4 withdrawal share(s) paid", Results = new[] { Share(Hash('a')), Share(Hash('b')), Share(Hash('c')), Share(null) },
            }), notes));

            Assert.Equal(new[] { "Refused", "Unknown", null, null }, answer["Results"]!.Select(r => (string?)r["RelayStatus"]));
            Assert.Equal(new[] { Hash('a'), Hash('b'), null, null }, answer["Results"]!.Select(r => (string?)r["Hash"]));
            Assert.Equal(new[] { NotRelayedAnswer.Warning(notes[0]), NotRelayedAnswer.Warning(notes[1]), null, null }, answer["Results"]!.Select(r => (string?)r["Warning"]));
        }

        /// <summary>The same raw transaction submitted again is relayed again, waited for, and answered by what the peers say then.</summary>
        [Fact]
        public async Task ARawTransactionSubmittedAgain_IsAnsweredByWhatThePeersSayNow()
        {
            await ConnectPeer();
            PeerHub.Answer = "TFVP";
            var tx = SignedTransfer();
            async Task<JObject> Submit() => JObject.Parse((string)((ObjectResult)await ThroughTheApiFilter("TXV1", "SendRawTransaction",
                async () => new ObjectResult(await new TXV1Controller().SendRawTransaction(RawBody(tx))))).Value!);

            foreach (var _ in new[] { "first", "again" })
            {
                var answer = await Submit();
                Assert.Equal("Success", (string?)answer["Result"]);
                Assert.Equal(tx.Hash, (string?)answer["Hash"]);
                Assert.Equal("Refused", (string?)answer["RelayStatus"]);
                Assert.Equal((string?)answer["Warning"], (string?)answer["Message"]);
            }
            PeerHub.Answer = "ATMP";
            var taken = await Submit();
            Assert.Equal("Success", (string?)taken["Result"]);
            Assert.Null(taken["Relayed"]);
            Assert.Equal(1, TransactionData.GetPool().Count(x => x.Hash == tx.Hash));
            Assert.Null(TransactionData.NotRelayedNoteFor(tx.Hash)); // what was noted of it before no longer holds
        }

        /// <summary>A topic vote is answered with its hash alone: a plain text, which then has to say itself that no peer took it.</summary>
        [Fact]
        public async Task AnAnswerThatIsOnlyAHash_SaysThatNoPeerTookIt()
        {
            var tx = SignedTransfer();
            var result = await With(new P2PClient.RelayAnswers(0, 2, 0), () => ThroughTheApiFilter("VOV1", "CastTopicVote", async () =>
            {
                Assert.Null(await TransactionData.SendOwn(tx, _sender.Address, tx.Fee + tx.Amount)); // as Vote.CreateVoteTx sends it
                return new ObjectResult(tx.Hash);
            }));

            var text = (string)((ObjectResult)result).Value!;
            Assert.Equal(NotRelayedAnswer.Warning(TransactionData.NotRelayedNoteFor(tx.Hash)!), text);
            Assert.Contains(tx.Hash, text);
        }

        /// <summary>A console menu prints that no peer took its transaction, and what it always printed for one a peer took.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task AConsoleMenu_PrintsWhenNoPeerTookItsTransaction(int took)
        {
            Adnr.GetAdnr().InsertSafe(new Adnr { Address = _sender.Address, Name = "consolename.vfx", TxHash = "created", Timestamp = TimeUtil.GetTime() });
            var account = AccountData.GetSingleAccount(_sender.Address)!;
            (account.ADNR, account.Balance) = ("consolename.vfx", 1000M);
            AccountData.GetAccounts().UpdateSafe(account);
            var (priorIn, priorOut) = (Console.In, Console.Out);
            var printed = new System.IO.StringWriter();
            try
            {
                Console.SetIn(new System.IO.StringReader("1\ny\n"));
                Console.SetOut(System.IO.TextWriter.Synchronized(printed));
                await With(new P2PClient.RelayAnswers(took, 2, 0), () => VerifiedXCore.Commands.BaseCommandServices.DeleteDnr());
            }
            finally { Console.SetIn(priorIn); Console.SetOut(priorOut); }

            var sent = Assert.Single(TransactionData.GetPool().Find(x => x.FromAddress == _sender.Address));
            if (took == 1) Assert.Contains("DNR Delete Request has been sent to mempool.", printed.ToString());
            else
            {
                Assert.Contains(NotRelayedAnswer.Warning(TransactionData.NotRelayedNoteFor(sent.Hash)!), printed.ToString());
                Assert.DoesNotContain("has been sent to mempool", printed.ToString());
            }
        }

        /// <summary>
        /// A validator whose validators' relay slots are all taken asks its other peers meanwhile, and answers as soon as one of them takes the
        /// send. Before, the one queue held up the other, and the answer was "no peer took it" for one a peer had.
        /// </summary>
        [Fact]
        public async Task AFullQueueToTheValidators_DoesNotHoldBackTheOtherPeersAnswer()
        {
            await ConnectPeer();
            await using var validator = new HubConnectionBuilder().WithUrl($"http://127.0.0.1:{Globals.Port}/blockchain").Build();
            await validator.StartAsync();
            Globals.ValidatorNodes["198.51.100.10"] = new NodeInfo { Connection = validator, NodeIP = "198.51.100.10" };
            Globals.ValidatorAddress = "xValidatorOfThisNode";
            var slots = 0;
            try
            {
                using (var full = new CancellationTokenSource(500))
                    try { for (; ; slots++) await ValidatorNode.TakeBroadcastSlot(full.Token); }
                    catch (OperationCanceledException) { }
                Assert.True(slots > 0);
                P2PClient.RelayAnswerLimit = TimeSpan.FromSeconds(4);

                var tx = SignedTransfer();
                var watch = Stopwatch.StartNew();
                var answers = await P2PClient.SendTXMempoolAndHear(tx);

                Assert.Equal((1, "TakenByPeers"), (answers.Took, answers.Status));
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"it waited {watch.Elapsed} for the validators' queue");
                Assert.Empty(PeerHub.GotAsValidator);
                // A slot comes free: the validators are asked in it, and it is given back afterwards.
                ValidatorNode.ReleaseBroadcastSlot();
                Assert.True(await Within(10, () => PeerHub.GotAsValidator.Any(t => t.Hash == tx.Hash)));
                using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await ValidatorNode.TakeBroadcastSlot(soon.Token);
            }
            finally
            {
                for (; slots > 0; slots--) ValidatorNode.ReleaseBroadcastSlot();
                Globals.ValidatorAddress = "";
                Globals.ValidatorNodes.TryRemove("198.51.100.10", out _);
            }
        }

        /// <summary>
        /// Every form of the bundled wallet that turns its button off for a send no peer took turns it on again when it is opened, and its
        /// NFT, token and "Force retry" buttons say what came of the send as the others do.
        /// </summary>
        [Fact]
        public void TheBundledBrowserWallet_SaysItForEverySend_AndItsFormsCanBeUsedAgain()
        {
            var page = BrowserUIService.GetHtml();

            foreach (var form in new[] { "br", "s", "nft", "tok", "wd", "vbtc-tx", "sh", "ush", "ptx", "shvbtc", "ushvbtc", "ptxvbtc" })
                Assert.Contains($"hideMsg('{form}-msg');sendReady('{form}-btn',", page);
            Assert.Contains("function notRelayed(d){return d.relayed===false||d.Relayed===false;}", page);
            Assert.Contains("alert(notRelayed(d)?relayNote(d):'Force retry started! '", page);
            Assert.Contains("if(ok&&notRelayed(d)){showMsg('nft-msg',", page);
            Assert.Contains("if(ok&&notRelayed(d)){showMsg('tok-msg',relayNote(d),'err');btn.disabled=true;", page);
        }
    }
}
