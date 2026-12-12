using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a signing start may hold, and what the finished sessions kept here may hold together. A session keeps several
    /// of its start's fields as sent. Each field's bound was left to the route, which checked the ones its author thought
    /// of: the signer list was counted but its entries were not looked at, and the signatures and the hash had no length.
    /// Every text and list of a request model now declares its bound and the body is held to them before the route sees
    /// it; the signers a start names are each named once and, on a vault the chain watches, hold a share of its key; a
    /// leader has one finished session for an input on a vault the chain does not watch as well; and the finished
    /// sessions are held to a number of bytes. Through <c>/frost/sign/start</c>.
    /// </summary>
    public partial class SigningRoomTests
    {
        private async Task<(string Uid, string Address, NBitcoin.Script Script, VfxTx Request, BtcTx Pinned)> WatchedVaultWithAWithdrawal()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(vault.Script, coins: 1, sats: 150_000);
            var (request, pinned) = await Withdraw(vault.Uid, 0.001M);
            HoldShare(vault.Uid);
            Serve();
            return (vault.Uid, vault.Address, vault.Script, request, pinned);
        }

        /// <summary>Signs a start again after one of its fields was changed.</summary>
        private static FrostSigningStartRequest Resigned(FrostSigningStartRequest start, V leader)
        {
            start.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{start.SessionId}.{leader.Address}.{start.Timestamp}", leader.Key, leader.Pub);
            start.ContentSignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningStartMessage(start), leader.Key, leader.Pub);
            return start;
        }

        [Fact]
        public async Task AStartWithAFieldLongerThanItsModelDeclares_IsRefusedBeforeTheRouteReadsIt()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var leader = Signers[0];
            FrostSigningStartRequest Fresh() => StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, leader);
            var filler = new string('1', 4 * FrostRequestBodyLimits.SignatureBytes);

            var changes = new (string What, Action<FrostSigningStartRequest> Change)[]
            {
                ("a signer entry", s => s.SignerAddresses[0] = filler),
                ("the leader's signature", s => s.LeaderSignature = s.LeaderSignature.Replace(".", "." + filler)),   // a key half written with leading 1s still verifies
                ("the content signature", s => s.ContentSignature = s.ContentSignature!.Replace(".", "." + filler)),
                ("the hash", s => s.MessageHash = s.MessageHash + new string(' ', FrostRequestBodyLimits.NameBytes)),
                ("the reference", s => s.WithdrawalRequestHash = s.WithdrawalRequestHash + filler),
                ("an outpoint", s => s.TxInputOutpoints = new List<string> { filler }),
                ("a sighash", s => s.AllInputSighashes![0] = filler),
                ("the leader", s => s.LeaderAddress = filler),
                ("the vault", s => s.SmartContractUID = filler),
                ("a coin's script", s => s.Prevouts![0].ScriptPubKeyHex = filler),
                ("more signers than a key has holders", s => s.SignerAddresses = Enumerable.Range(0, BoundedJson.KeyHolderItems + 1).Select(i => $"x{i}").ToList()),
                ("more outpoints than a transaction has inputs", s => s.TxInputOutpoints = Enumerable.Range(0, BoundedJson.TransactionInputItems + 1).Select(i => $"{i}").ToList()),
            };
            foreach (var (what, change) in changes)
            {
                _announced.Clear(); // a start built afresh: a change to a shared list is not carried to the next
                var start = Fresh();
                change(start);
                var (code, body) = await Post(start);
                Assert.True(code == HttpStatusCode.BadRequest, $"{what}: {(int)code} {body}");
                Assert.Contains("The request body is refused", body);
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(start.SessionId), what);
            }

            // The route is found in any letter case, and so is its model.
            _announced.Clear();
            var shouted = Fresh();
            shouted.SignerAddresses[0] = filler;
            var answer = await _client!.PostAsync("/FROST/Sign/START", new System.Net.Http.StringContent(JsonConvert.SerializeObject(shouted), System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            Assert.Contains("The request body is refused", await answer.Content.ReadAsStringAsync());
            Assert.Equal(typeof(FrostSigningStartRequest), FrostRequestBodyLimits.ModelFor("/Frost/Sign/Start/"));

            _announced.Clear();
            await Taken(Fresh()); // and a start as a leader sends it is taken
        }

        /// <summary>The finished sessions are held to their bytes when a session finishes too, and the one whose share is being given stays.</summary>
        [Fact]
        public async Task WhenASessionFinishes_TheFinishedSessionsAreHeldToTheirBytes_AndItStays()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var leader = Signers[0];
            var open = await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, leader));

            // Other leaders' sessions that were open when their starts were counted, and are finished now: more than the bound.
            var name = new string('s', FrostRequestBodyLimits.NameBytes);
            long added = 0;
            for (var n = 0; added <= FrostSessionStorage.MAX_FINISHED_SIGNING_BYTES; n++)
            {
                var session = new SigningSession
                {
                    SessionId = $"late-{n}", LeaderAddress = $"xLate{n % 4}", SmartContractUID = "late-vault", MessageHash = "h", NonceSecret = new byte[] { (byte)'n', 0 },
                    StartTimestamp = Now - 50, LeaderStartTimestamp = Now - 50, SignerAddresses = Enumerable.Repeat(name, BoundedJson.KeyHolderItems).ToList(),
                };
                Assert.True(session.TryConsumeNonceSecret(out _));
                FrostSessionStorage.SigningSessions[session.SessionId] = session;
                added += FrostSessionStorage.SigningHeldBytes(session);
            }

            await ShareGiven(open, leader);

            var finished = FrostSessionStorage.SigningSessions.Values.Where(s => s.NonceConsumed).ToList();
            Assert.True(finished.Sum(FrostSessionStorage.SigningHeldBytes) <= FrostSessionStorage.MAX_FINISHED_SIGNING_BYTES);
            Assert.Contains(finished, s => s.SessionId == open.SessionId);
            FrostSessionStorage.SigningSessions.Clear();
        }

        [Fact]
        public async Task AStartNamingASignerTwice_OrOneThatHoldsNoShareOfTheKey_IsRefused()
        {
            var vault = await WatchedVaultWithAWithdrawal();
            var leader = Signers[0];

            var twice = StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, leader);
            twice.SignerAddresses.Add(twice.SignerAddresses[0]);
            var (code, body) = await Post(Resigned(twice, leader));
            Assert.True(code == HttpStatusCode.BadRequest, $"{(int)code} {body}");
            Assert.Contains("more than once", body);

            var stranger = StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, leader);
            stranger.SignerAddresses.Add("xSomebodyWithNoShare");
            (code, body) = await Post(Resigned(stranger, leader));
            Assert.True(code == HttpStatusCode.BadRequest, $"{(int)code} {body}");
            Assert.Contains("holds no share", body);
            Assert.Empty(FrostSessionStorage.SigningSessions);

            // The key's holders as state has them are taken, as the holders of the ceremony this validator's share came from are.
            var holders = StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, leader);
            holders.SignerAddresses = Signers.Select(s => s.Address).ToList();
            Assert.Null(FrostSigningAuthorization.SignerListRefusal(holders.SignerAddresses, vault.Uid, null));
            await Taken(StartOf(vault.Uid, vault.Script, vault.Request.Hash, vault.Pinned, leader));
        }

        [Fact]
        public async Task OnAVaultTheChainDoesNotWatch_ALeadersFinishedSessionForAnInput_MakesWayForItsNextStart()
        {
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true; // the room rules behind the refusal of unwatched vaults (reset by the base class)
            var older = await CreateVault(H1 - 50, keyHolders: Signers);
            await Start();
            using var electrum = new FakeElectrum(("a", true, 1M));
            var ask = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = older.Uid, BTCAddress = BtcDest, Amount = 0.0005M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            ask.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(ask);
            ask.Build();
            await Apply(Tip + 1, ask);

            var built = Network.Main.CreateTransaction();
            built.Inputs.Add(new TxIn(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0)));
            built.Outputs.Add(Money.Satoshis(50_000 - BitcoinTransactionService.WithdrawalFeeSats(1, 10)), BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey);
            built.Outputs.Add(Money.Satoshis(77_777L - 50_000), older.Script);
            HoldShare(older.Uid);
            Serve();

            var at = Now;
            var first = await Taken(StartOf(older.Uid, older.Script, ask.Hash, built, Minter, timestamp: at, full: false));
            await ShareGiven(first, Minter);                                                 // its share given: finished
            var second = await Taken(StartOf(older.Uid, older.Script, ask.Hash, built, Minter, timestamp: at + 1, full: false));
            Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(first.SessionId), "a leader kept two finished sessions for one input");
            Assert.True(FrostSessionStorage.SigningSessions.ContainsKey(second.SessionId));
        }

        [Fact]
        public void TheFinishedSessionsKept_AreHeldToANumberOfBytes_AndTheLeaderHoldingTheMostGivesUpItsOldest()
        {
            FrostSessionStorage.SigningSessions.Clear();
            var name = new string('s', FrostRequestBodyLimits.NameBytes);
            SigningSession Finished(string leader, int n, int signers)
            {
                var session = new SigningSession
                {
                    SessionId = $"{leader}-{n}", LeaderAddress = leader, SmartContractUID = "budget-vault", MessageHash = "h", NonceSecret = new byte[] { (byte)'n', 0 },
                    StartTimestamp = Now - 100 + n, LeaderStartTimestamp = Now - 100 + n,
                    SignerAddresses = Enumerable.Repeat(name, signers).ToList(), // one text, counted once for every entry that names it
                };
                Assert.True(session.TryConsumeNonceSecret(out _));
                FrostSessionStorage.SigningSessions[session.SessionId] = session;
                return session;
            }
            // One session with as many signers as a key has holders, each as long as an address may be written.
            var one = FrostSessionStorage.SigningHeldBytes(Finished("probe", 0, BoundedJson.KeyHolderItems));
            Assert.InRange(one, 2L * BoundedJson.KeyHolderItems * FrostRequestBodyLimits.NameBytes, 4L * BoundedJson.KeyHolderItems * FrostRequestBodyLimits.NameBytes);
            FrostSessionStorage.SigningSessions.Clear();

            var fits = (int)(FrostSessionStorage.MAX_FINISHED_SIGNING_BYTES / one);
            for (var n = 0; n < fits + 40; n++) Finished("xLarge", n, BoundedJson.KeyHolderItems);
            for (var n = 0; n < 10; n++) Finished("xSmall", n, 3);

            FrostSessionStorage.DropFinishedForRoom();

            var kept = FrostSessionStorage.SigningSessions.Values.ToList();
            Assert.True(kept.Sum(FrostSessionStorage.SigningHeldBytes) <= FrostSessionStorage.MAX_FINISHED_SIGNING_BYTES);
            Assert.Equal(10, kept.Count(s => s.LeaderAddress == "xSmall"));                                    // the leader holding little lost nothing
            var large = kept.Where(s => s.LeaderAddress == "xLarge").Select(s => int.Parse(s.SessionId.Split('-')[1])).ToList();
            Assert.InRange(large.Count, fits - 2, fits);
            Assert.Equal(fits + 39, large.Max());                                                              // and it is the oldest that went
            Assert.True(large.Min() >= 40);
            FrostSessionStorage.SigningSessions.Clear();

            // The session that has just finished counts toward its own leader. Two leaders: without it the keeper holds a
            // little less than the other, with it more. One session over the bound: it is the keeper that gives one up.
            var m = (int)(FrostSessionStorage.MAX_FINISHED_SIGNING_BYTES / one / 2) - 1;
            for (var n = 0; n < m; n++) { Finished("xOther", n, BoundedJson.KeyHolderItems); Finished("xKeeper", n, BoundedJson.KeyHolderItems); }
            Finished("xOther", 9_998, 3);
            var justFinished = Finished("xKeeper", 9_999, BoundedJson.KeyHolderItems);          // the newest: its share is being given
            var third = 0;
            while (FrostSessionStorage.SigningSessions.Values.Sum(FrostSessionStorage.SigningHeldBytes) <= FrostSessionStorage.MAX_FINISHED_SIGNING_BYTES)
                Finished("xThird", third++, BoundedJson.KeyHolderItems);
            FrostSessionStorage.DropFinishedForRoom(keep: justFinished.SessionId);
            kept = FrostSessionStorage.SigningSessions.Values.ToList();
            Assert.True(kept.Sum(FrostSessionStorage.SigningHeldBytes) <= FrostSessionStorage.MAX_FINISHED_SIGNING_BYTES);
            Assert.Contains(kept, s => s.SessionId == justFinished.SessionId);
            Assert.Equal(m + 1, kept.Count(s => s.LeaderAddress == "xOther"));                    // the other leader lost nothing
            Assert.Equal(m, kept.Count(s => s.LeaderAddress == "xKeeper"));                       // the keeper gave up its oldest
            Assert.Equal(third, kept.Count(s => s.LeaderAddress == "xThird"));
            FrostSessionStorage.SigningSessions.Clear();
        }
    }
}
