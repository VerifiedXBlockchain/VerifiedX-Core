using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Bitcoin facts in consensus, part 10: signing a pinned withdrawal (docs/PLAN-vBTC-Bitcoin-Attestation.md, 5.1
    /// and 5.2). A signer of a watched vault gives a signature share for the transaction consensus has pinned for a
    /// withdrawal and for no other; and the vault's signers start the ceremony themselves, in an order nobody appoints.
    /// The authorization is the one every validator runs before contributing a share (FrostSigningAuthorization).
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class BtcAttest10_PinnedSigningTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly V _holder = NewKey();
        private readonly Network? _priorNetwork = Globals.BTCNetwork;

        public BtcAttest10_PinnedSigningTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 100M, Nonce = 0 });
            BtcWithdrawalSigner.ForgetAttempts();
        }

        public override void Dispose()
        {
            BtcWithdrawalSigner.ForgetWithheld();
            BtcWithdrawalSigner.CeremonyForTests = null;
            BtcWithdrawalSigner.Reachable = VerifiedXCore.Bitcoin.Services.FrostMPCService.ProbeValidatorReachability;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _realKnown;
            BtcWithdrawalSigner.ForgetAttempts();
            BtcWithdrawalSigner.ForgetSignedCopies();
            VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.BroadcastHexForTests = null;
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private readonly Func<VaultWithdrawalRow, VaultPin, Task<(bool, string)>> _realSign = BtcWithdrawalSigner.SignAndBroadcast;
        private readonly Func<VerifiedXCore.Bitcoin.Attestation.VaultPin, Task<NBitcoin.Transaction?>> _realKnown = BtcWithdrawalSigner.SignedCopyOnBitcoin;
        private static long Tip => Globals.LastBlock.Height;

        private async Task Report(long bitcoinHeight)
        {
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            await Apply(Tip + 1, Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, 0))));
        }

        private async Task<VfxTx> Request(string vault, decimal amount, V? from = null)
        {
            var signer = from ?? Minter;
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = signer.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
            return tx;
        }

        /// <summary>What a ceremony leader announces to the signers for a transaction: the bytes, the coins it spends, and every input's sighash.</summary>
        private static FrostSigningStartRequest Announce(string vault, NBitcoin.Script vaultScript, string requestHash, BtcTx tx, string leader)
        {
            var prevouts = tx.Inputs.Select(i =>
            {
                var coin = BtcAttestStore.Coin(BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N));
                return new PinnedWithdrawalCoin { TxId = i.PrevOut.Hash.ToString(), Vout = i.PrevOut.N, ValueSats = (ulong)(coin?.ValueSats ?? 77_777), ScriptPubKeyHex = vaultScript.ToHex() };
            }).ToList();
            var spent = prevouts.Select(p => new TxOut(Money.Satoshis((long)p.ValueSats), NBitcoin.Script.FromHex(p.ScriptPubKeyHex))).ToArray();
            var precomputed = tx.PrecomputeTransactionData(spent);
            var sighashes = Enumerable.Range(0, tx.Inputs.Count)
                .Select(i => Convert.ToHexString(tx.GetSignatureHashTaproot(precomputed, new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default }).ToBytes()).ToLowerInvariant())
                .ToList();
            return new FrostSigningStartRequest
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = vault, WithdrawalRequestHash = requestHash, LeaderAddress = leader,
                MessageHash = sighashes[0], InputIndex = 0, InputCount = tx.Inputs.Count, AllInputSighashes = sighashes,
                UnsignedTxHex = tx.ToHex(), Prevouts = prevouts, Timestamp = TimeUtil.GetTime(),
            };
        }

        /// <summary>
        /// A signing start was authorized by "{session}.{leader}.{timestamp}" alone, which names no content: a key holder
        /// holding one of the leader's could open a session under it with content of its own (round 17 (2)). And a start
        /// whose session was already open recorded a failure under that id, dropping the leader's own open session
        /// (round 17 (1)). A watched vault's start is signed in full; an id is opened once and a copy changes nothing.
        /// </summary>
        [Fact]
        public async Task AWatchedVaultsSigningStart_IsSignedInFull_AndAnIdIsOpenedOnce()
        {
            // A signer opens a session only on a node that is at the network's height, as a validator's is.
            var priorSynced = Globals.IsChainSynced;
            Globals.IsChainSynced = true;
            try
            {
                await OpenedOnce();
            }
            finally { Globals.IsChainSynced = priorSynced; }
        }

        private async Task OpenedOnce()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pinned = BtcTx.Parse(Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins).TxHex, Network.Main);
            var leader = Signers[2];
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<(System.Net.HttpStatusCode Code, string Body)> Post(FrostSigningStartRequest start)
            {
                var r = await client.PostAsync("/frost/sign/start", new System.Net.Http.StringContent(JsonConvert.SerializeObject(start), System.Text.Encoding.UTF8, "application/json"));
                return (r.StatusCode, await r.Content.ReadAsStringAsync());
            }
            FrostSigningStartRequest Start2(bool full)
            {
                var start = Announce(vault.Uid, vault.Script, request.Hash, pinned, leader.Address);
                start.SignerAddresses = Signers.Select(s => s.Address).ToList();
                start.RequiredThreshold = 51;
                start.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{start.SessionId}.{leader.Address}.{start.Timestamp}", leader.Key, leader.Pub);
                if (full) start.ContentSignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningStartMessage(start), leader.Key, leader.Pub);
                return start;
            }

            var bare = await Post(Start2(full: false));
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, bare.Code);
            Assert.Contains("signed in full", bare.Body);
            var changed = Start2(full: true);
            changed.RequiredThreshold = 52;                                                   // content not what was signed
            Assert.Contains("signed in full", (await Post(changed)).Body);
            Assert.DoesNotContain("signed in full", (await Post(Start2(full: true))).Body);   // passes this check

            // An id already open, or opened here before: refused up front, nothing touched.
            var open = Start2(full: true);
            FrostSessionStorage.SigningSessions.TryAdd(open.SessionId, new SigningSession { SessionId = open.SessionId, LeaderAddress = leader.Address, StartTimestamp = TimeUtil.GetTime(), LeaderStartTimestamp = open.Timestamp });
            try
            {
                var copy = await Post(open);
                Assert.True(copy.Code == System.Net.HttpStatusCode.Conflict, copy.Body);
                Assert.True(FrostSessionStorage.SigningSessions.ContainsKey(open.SessionId));
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(open.SessionId, out _); }
            var used = Start2(full: true);
            FrostSessionStorage.NoteSigningStart(used.SessionId);
            Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Post(used)).Code);

            // A watched vault's session, opened by a copy of the leader's start sent from elsewhere (round 18): the
            // leader's own start is answered as the same session, and its rounds and abort are proven by its
            // signatures, not by the address that opened the session.
            var held = Start2(full: true);
            FrostSessionStorage.SigningSessions.TryAdd(held.SessionId, new SigningSession
            {
                SessionId = held.SessionId, LeaderAddress = leader.Address, StartTimestamp = TimeUtil.GetTime(), LeaderStartTimestamp = held.Timestamp,
                MessageHash = held.MessageHash, SmartContractUID = vault.Uid, StartContentSignature = held.ContentSignature, LeaderRemoteIp = "203.0.113.9",
                StartMessage = FrostDkgLeaderAuth.SigningStartMessage(held),
            });
            try
            {
                var again = await Post(held);
                Assert.True(again.Code == System.Net.HttpStatusCode.OK, again.Body);
                // ... also when the session was opened by a copy whose signature is spelled differently: matched on what
                // was signed (round 19).
                var respelled = Newtonsoft.Json.JsonConvert.DeserializeObject<FrostSigningStartRequest>(Newtonsoft.Json.JsonConvert.SerializeObject(held))!;
                respelled.ContentSignature = held.ContentSignature!.Insert(4, " ");
                Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(leader.Address, FrostDkgLeaderAuth.SigningStartMessage(held), respelled.ContentSignature));
                FrostSessionStorage.SigningSessions[held.SessionId].StartContentSignature = respelled.ContentSignature;
                var leadersOwn = await Post(held);
                Assert.True(leadersOwn.Code == System.Net.HttpStatusCode.OK, leadersOwn.Body);

                // An older start of the leader's for the same input does not take the place of the open, newer one (round 19).
                var older = Announce(vault.Uid, vault.Script, request.Hash, pinned, leader.Address);
                older.Timestamp = held.Timestamp - 60;
                older.SignerAddresses = Signers.Select(s => s.Address).ToList();
                older.RequiredThreshold = 51;
                older.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{older.SessionId}.{leader.Address}.{older.Timestamp}", leader.Key, leader.Pub);
                older.ContentSignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningStartMessage(older), leader.Key, leader.Pub);
                FrostSessionStorage.SigningSessions[held.SessionId].WithdrawalRequestHash = request.Hash;
                var stale = await Post(older);
                Assert.Equal(System.Net.HttpStatusCode.Conflict, stale.Code);
                Assert.Contains("newer start", stale.Body);
                // ... and once a newer start was verified here, older ones stay given up whether or not its session is still
                // open (round 20); a newer start frees the places its leader's older sessions for the input held.
                Assert.True(FrostSessionStorage.TakeStartOrder(leader.Address, vault.Uid, request.Hash, 7, held.Timestamp));
                Assert.False(FrostSessionStorage.TakeStartOrder(leader.Address, vault.Uid, request.Hash, 7, held.Timestamp - 1));
                Assert.True(FrostSessionStorage.TakeStartOrder(leader.Address, vault.Uid, request.Hash, 7, held.Timestamp));
                FrostSessionStorage.SigningSessions.TryAdd("old-" + held.SessionId, new SigningSession { SessionId = "old-" + held.SessionId, LeaderAddress = leader.Address,
                    SmartContractUID = vault.Uid, WithdrawalRequestHash = request.Hash, InputIndex = 7, LeaderStartTimestamp = held.Timestamp - 1, StartTimestamp = TimeUtil.GetTime() });
                FrostSessionStorage.DropSupersededSigningSessions(leader.Address, vault.Uid, request.Hash, 7, held.Timestamp);
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey("old-" + held.SessionId));
                Assert.True(FrostSessionStorage.SigningSessions.ContainsKey(held.SessionId));     // another input's session is left
                async Task<(System.Net.HttpStatusCode Code, string Body)> Round2(string body, string? bodySignature)
                {
                    var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"/frost/sign/round2/{held.SessionId}")
                    { Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json") };
                    req.Headers.TryAddWithoutValidation("X-Frost-Leader", leader.Address);
                    req.Headers.TryAddWithoutValidation("X-Frost-Timestamp", held.Timestamp.ToString());
                    req.Headers.TryAddWithoutValidation("X-Frost-Signature", held.LeaderSignature);
                    if (bodySignature != null) req.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.SigningContentHeader, bodySignature);
                    var r = await client.SendAsync(req);
                    return (r.StatusCode, await r.Content.ReadAsStringAsync());
                }
                var nonces = "{}";
                Assert.Contains("signed by its leader", (await Round2(nonces, null)).Body);
                var otherBody = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningRound2Message(held.SessionId, "{\"x\":1}"), leader.Key, leader.Pub);
                Assert.Contains("signed by its leader", (await Round2(nonces, otherBody)).Body);
                var signedBody = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningRound2Message(held.SessionId, nonces), leader.Key, leader.Pub);
                var passed = await Round2(nonces, signedBody);
                Assert.DoesNotContain("Leader auth failed", passed.Body);                    // from an address that did not open it

                async Task<System.Net.HttpStatusCode> Abort(string? contentSignature) =>
                    (await client.PostAsync("/frost/sign/abort", new System.Net.Http.StringContent(JsonConvert.SerializeObject(new FrostSigningAbortRequest
                    {
                        SessionId = held.SessionId, LeaderAddress = leader.Address, Timestamp = held.Timestamp, LeaderSignature = held.LeaderSignature, ContentSignature = contentSignature,
                    }), System.Text.Encoding.UTF8, "application/json"))).StatusCode;
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, await Abort(null));
                Assert.True(FrostSessionStorage.SigningSessions.ContainsKey(held.SessionId));
                await Abort(VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningAbortMessage(held.SessionId), leader.Key, leader.Pub));
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(held.SessionId));
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(held.SessionId, out _); }
        }

        /// <summary>The start's sighashes recomputed from the coin values it reports.</summary>
        private static void Resign(FrostSigningStartRequest start, BtcTx tx)
        {
            var spent = start.Prevouts.Select(p => new TxOut(Money.Satoshis((long)p.ValueSats), NBitcoin.Script.FromHex(p.ScriptPubKeyHex))).ToArray();
            var precomputed = tx.PrecomputeTransactionData(spent);
            start.AllInputSighashes = Enumerable.Range(0, tx.Inputs.Count)
                .Select(i => Convert.ToHexString(tx.GetSignatureHashTaproot(precomputed, new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default }).ToBytes()).ToLowerInvariant())
                .ToList();
            start.MessageHash = start.AllInputSighashes[start.InputIndex];
        }

        /// <summary>
        /// The first start for a pinned transaction fixes the sighashes every later start is held to. A start is
        /// authorized only with the coin values the chain holds, and the sighashes kept are the ones recomputed from
        /// the transaction, so whoever starts first, the honest starts after it are taken.
        /// </summary>
        [Fact]
        public async Task TheSighashesKeptForAPinnedTransaction_AreTheTransactionsOwn_WhoeverStartsFirst()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000), Pay(vault.Script, 120_000)));
            var request = await Request(vault.Uid, 0.002M);
            var pinned = BtcTx.Parse(Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins).TxHex, Network.Main);
            Assert.Equal(2, pinned.Inputs.Count);

            // A coin reported a satoshi short, its sighashes computed to match: not the coins of the pinned transaction.
            var short1 = Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address);
            short1.Prevouts[1].ValueSats -= 1;
            Resign(short1, pinned);
            var (ok, why) = FrostSigningAuthorization.Authorize(short1);
            Assert.False(ok, "a start with a wrong coin value would fix sighashes no honest start matches");
            Assert.Contains("value the chain holds", why);

            // Another input's sighash written with a space: authorized, and kept as the transaction's own.
            var padded = Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address);
            padded.AllInputSighashes[1] += " ";
            (ok, why) = FrostSigningAuthorization.Authorize(padded);
            Assert.True(ok, why);
            Assert.EndsWith(" ", padded.AllInputSighashes[1]);                     // the start is left as its leader signed it

            // Signed in full with its list written so (one in capitals, one padded), a start still passes the signature
            // check at the route: the list it was signed over is the one checked.
            var leader = Signers[2];
            var spelled = Announce(vault.Uid, vault.Script, request.Hash, pinned, leader.Address);
            spelled.AllInputSighashes[0] = spelled.AllInputSighashes[0].ToUpperInvariant();
            spelled.MessageHash = spelled.AllInputSighashes[0];
            spelled.AllInputSighashes[1] += " ";
            spelled.SignerAddresses = Signers.Select(s => s.Address).ToList();
            spelled.RequiredThreshold = 51;
            spelled.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{spelled.SessionId}.{leader.Address}.{spelled.Timestamp}", leader.Key, leader.Pub);
            spelled.ContentSignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.SigningStartMessage(spelled), leader.Key, leader.Pub);
            using (var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()))
            {
                var r = await server.CreateClient().PostAsync("/frost/sign/start", new System.Net.Http.StringContent(JsonConvert.SerializeObject(spelled), System.Text.Encoding.UTF8, "application/json"));
                var answer = await r.Content.ReadAsStringAsync();
                Assert.DoesNotContain("signed in full", answer);
                Assert.DoesNotContain("unauthorized", answer, StringComparison.OrdinalIgnoreCase);
            }
            FrostSessionStorage.SigningSessions.TryRemove(spelled.SessionId, out _);
            VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ClearContractPin(vault.Uid, "test");
            var scope = FrostSigningAuthorization.SigningScope(vault.Uid, padded.BtcTxId);
            Assert.False(VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.TryBeginSigning(vault.Uid, request.Hash, padded.SessionId, padded.InputIndex,
                padded.MessageHash, padded.AllInputSighashes, padded.TxInputOutpoints, transactionScope: scope, leaderAddress: padded.LeaderAddress, btcTxId: padded.BtcTxId).Blocked);

            // The honest start for the other input, after it, is taken.
            var honest = Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[0].Address);
            honest.InputIndex = 1;
            honest.MessageHash = honest.AllInputSighashes[1];
            (ok, why) = FrostSigningAuthorization.Authorize(honest);
            Assert.True(ok, why);
            var (blocked, reason) = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.CheckWithdrawalSigning(vault.Uid, request.Hash,
                honest.InputIndex, honest.MessageHash, honest.AllInputSighashes, honest.TxInputOutpoints, transactionScope: FrostSigningAuthorization.SigningScope(vault.Uid, honest.BtcTxId));
            Assert.False(blocked, reason);
        }

        [Fact]
        public async Task ASigner_SignsThePinnedTransaction_AndNoOther()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var first = Pay(vault.Script, 150_000);
            var second = Pay(vault.Script, 120_000);
            await Report(_btc.Mine(first, second));
            var request = await Request(vault.Uid, 0.001M);
            var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!;
            var pin = Assert.Single(row.Pins);
            var pinned = BtcTx.Parse(pin.TxHex, Network.Main);

            // Led by any signer of the vault, or by the requester: the transaction is the same whoever leads.
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address));
            Assert.True(ok, why);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Minter.Address));
            Assert.True(ok, why);
            // Not by somebody who is neither.
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Unfunded.Address));
            Assert.False(ok);
            Assert.Contains("led by the withdrawal owner", why);

            void Refused(BtcTx other)
            {
                var (accepted, reason) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, other, Signers[2].Address));
                Assert.False(accepted, "a signer would have signed a transaction that is not the pinned one");
                Assert.Contains("Only the Bitcoin transaction fixed in state", reason);
            }

            // Every one of these passed the earlier rules (it pays the right destination within the amount, change
            // goes back to the vault, it spends the vault's own coins). None is the pinned transaction.
            var lessToTheUser = BtcTx.Parse(pin.TxHex, Network.Main);
            lessToTheUser.Outputs[0].Value -= Money.Satoshis(10_000); // a larger fee
            Refused(lessToTheUser);

            var otherCoin = BtcTx.Parse(pin.TxHex, Network.Main);
            otherCoin.Inputs[0].PrevOut = new OutPoint(first, 0); // the vault's other, unpinned coin
            Assert.NotEqual(pinned.Inputs[0].PrevOut, otherCoin.Inputs[0].PrevOut);
            otherCoin.Outputs[1].Value = Money.Satoshis(50_000);
            Refused(otherCoin);

            var final = BtcTx.Parse(pin.TxHex, Network.Main);
            final.Inputs[0].Sequence = Sequence.Final; // not replaceable any more: a different transaction
            Refused(final);

            var locked = BtcTx.Parse(pin.TxHex, Network.Main);
            locked.LockTime = new LockTime(900_000);
            Refused(locked);
        }

        [Fact]
        public async Task NothingIsSigned_ForAWithdrawalWithNoPin_OrOneAlreadyPaid()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var deposit = Pay(vault.Script, 150_000);
            await Report(_btc.Mine(deposit));
            var paid = await Request(vault.Uid, 0.001M);
            var waiting = await Request(vault.Uid, 0.0003M); // the only coin is held: nothing is fixed for this one
            Assert.Equal(VaultWithdrawalState.Waiting, BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(waiting.Hash, vault.Uid))!.State);

            // A transaction that would pay the waiting request, spending the coin held for the other one.
            var grab = Network.Main.CreateTransaction();
            grab.Version = 2;
            grab.Inputs.Add(new TxIn(new OutPoint(deposit, 0)) { Sequence = Sequence.Final });
            grab.Outputs.Add(Money.Satoshis(28_460), BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey);
            grab.Outputs.Add(Money.Satoshis(120_000), vault.Script);
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, waiting.Hash, grab, Minter.Address));
            Assert.False(ok);
            Assert.Contains("No Bitcoin transaction is fixed in state", why);

            // The pinned one confirms and is reported: nothing more is signed for it.
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(paid.Hash, vault.Uid))!.Pins[0];
            var tx = BtcTx.Parse(pin.TxHex, Network.Main);
            Assert.True(FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, paid.Hash, tx, Signers[0].Address)).Ok);
            await Report(_btc.Mine(tx));
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, paid.Hash, tx, Signers[0].Address));
            Assert.False(ok);
            Assert.Contains("already completed", why);
        }

        /// <summary>
        /// C-060: a coin whose transaction is not confirmed on Bitcoin can be replaced away (RBF), and the payment with it,
        /// after the withdrawal settled. The builder no longer picks one, but a build saved before that, or a transaction
        /// the owner built itself, still reached the signers of a vault the chain does not watch. Each signer now asks
        /// whether every input's transaction is confirmed, once the leader's signature checks, and refuses otherwise
        /// (no answer included). A watched vault's inputs are attested coins and are not asked about.
        /// </summary>
        [Fact]
        public async Task AnOldVaultsSigningStart_OverAnUnconfirmedCoin_IsRefused()
        {
            var legacy = await CreateVault(H1 - 50, keyHolders: Signers);
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true; // a rule behind the refusal of unwatched vaults (reset by the base class)
            await Start();
            using var electrum = new FakeElectrum(("a", true, 1M));
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = legacy.Uid, BTCAddress = BtcDest, Amount = 0.0005M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            await Apply(Tip + 1, tx);
            var parent = new uint256(RandomUtils.GetBytes(32));
            var built = Network.Main.CreateTransaction();
            built.Inputs.Add(new TxIn(new OutPoint(parent, 0)));
            built.Outputs.Add(Money.Satoshis(50_000 - VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.WithdrawalFeeSats(1, 10)), BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey);
            built.Outputs.Add(Money.Satoshis(77_777 - 50_000), legacy.Script);   // as the builder makes it: the fee out of the payout

            var priorSynced = Globals.IsChainSynced;
            var priorLookup = FrostSigningAuthorization.ParentConfirmations;
            var asked = new List<string>();
            int? answer = 0;
            Globals.IsChainSynced = true;
            FrostSigningAuthorization.ParentConfirmations = txid => { lock (asked) asked.Add(txid); return Task.FromResult(answer); };
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var client = server.CreateClient();
                async Task<(System.Net.HttpStatusCode Code, string Body)> Post(FrostSigningStartRequest start)
                {
                    var r = await client.PostAsync("/frost/sign/start", new System.Net.Http.StringContent(JsonConvert.SerializeObject(start), System.Text.Encoding.UTF8, "application/json"));
                    return (r.StatusCode, await r.Content.ReadAsStringAsync());
                }
                FrostSigningStartRequest Begin()
                {
                    var start = Announce(legacy.Uid, legacy.Script, tx.Hash, built, Minter.Address);
                    start.SignerAddresses = Signers.Select(s => s.Address).ToList();
                    start.RequiredThreshold = 51;
                    start.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{start.SessionId}.{Minter.Address}.{start.Timestamp}", Minter.Key, Minter.Pub);
                    return start;
                }

                var unconfirmed = await Post(Begin());
                Assert.True(unconfirmed.Code == System.Net.HttpStatusCode.Conflict, unconfirmed.Body);
                Assert.Contains("is not confirmed on Bitcoin yet", unconfirmed.Body);
                Assert.Equal(parent.ToString(), Assert.Single(asked));

                answer = null;                                                        // no Electrum answer: refused too
                Assert.Contains("could not establish that input transaction", (await Post(Begin())).Body);

                answer = 1;
                Assert.DoesNotContain("confirmed on Bitcoin", (await Post(Begin())).Body);   // passes this check

                asked.Clear();                                                        // nobody else makes it ask
                var forged = Begin();
                forged.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{forged.SessionId}.{Minter.Address}.{forged.Timestamp}", Signers[0].Key, Signers[0].Pub);
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await Post(forged)).Code);
                Assert.Empty(asked);

                var watched = await CreateVault(Tip + 1, keyHolders: Signers);
                Assert.Null(await FrostSigningAuthorization.UnconfirmedInputToSign(watched.Uid, new[] { $"{parent}:0" }));
                Assert.Empty(asked);
            }
            finally
            {
                FrostSigningAuthorization.ParentConfirmations = priorLookup;
                Globals.IsChainSynced = priorSynced;
            }
        }

        [Fact]
        public async Task AnOldVault_IsNotSigned_AndBehindThatKeepsItsOwnerLedRule()
        {
            var legacy = await CreateVault(H1 - 50, keyHolders: Signers);
            await Start();
            using var electrum = new FakeElectrum(("a", true, 1M));
            var signer = Minter;
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = signer.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = legacy.Uid, BTCAddress = BtcDest, Amount = 0.0005M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            await Apply(Tip + 1, tx);

            // Any transaction within the bounds, built by the owner from coins only Bitcoin knows about.
            var built = Network.Main.CreateTransaction();
            built.Inputs.Add(new TxIn(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0)));
            built.Outputs.Add(Money.Satoshis(50_000 - VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.WithdrawalFeeSats(1, 10)), BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey);
            built.Outputs.Add(Money.Satoshis(77_777 - 50_000), legacy.Script);   // as the builder makes it: the fee out of the payout
            // From the freeze, a vault the chain does not watch is signed for by nobody, whoever leads.
            Globals.BitcoinAttestationHeight = Tip + 1; // restored by the base class
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(legacy.Uid, legacy.Script, tx.Hash, built, Minter.Address));
            Assert.False(ok);
            Assert.Contains("is not watched by the chain", why);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(legacy.Uid, legacy.Script, tx.Hash, built, Signers[0].Address));
            Assert.False(ok);
            Assert.Contains("is not watched by the chain", why);
            // Behind that refusal its owner is still its only leader.
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true;
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(legacy.Uid, legacy.Script, tx.Hash, built, Minter.Address));
            Assert.True(ok, why);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(legacy.Uid, legacy.Script, tx.Hash, built, Signers[0].Address));
            Assert.False(ok);
            Assert.Contains("led by the withdrawal owner", why);
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = false;

            // Its owner is its only leader, and holds no share of its key: its place in the signing room is its vault's,
            // as a requester's on a watched vault is, and no other vault's (rounds 24 and 25).
            Assert.True(FrostSigningAuthorization.LedByRequester(Minter.Address, legacy.Uid));
            Assert.False(FrostSigningAuthorization.LedByRequester(Signers[0].Address, legacy.Uid));
            var watched = await CreateVault(Tip + 1, keyHolders: Signers);
            Assert.True(FrostSigningAuthorization.LedByRequester(Minter.Address, watched.Uid));
            Assert.False(FrostSigningAuthorization.LedByRequester(Signers[0].Address, watched.Uid));
        }

        /// <summary>
        /// C-188: an unwatched vault's start is authorised by a signature that names no content, so whoever saw it could
        /// send the same start with a transaction of its own over the same coins, paying the destination a few sats and
        /// burning the rest as fee: anything within the authorized amount was signed. It is now signed only as the
        /// builder makes it - the fee the request's rate sets, and the whole amount taken from the vault.
        /// </summary>
        [Fact]
        public async Task AnOldVaultsTransaction_PaysTheBuildersFee_OutOfTheWholeAmount()
        {
            var legacy = await CreateVault(H1 - 50, keyHolders: Signers);
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true; // a rule behind the refusal of unwatched vaults (reset by the base class)
            await Start();
            using var electrum = new FakeElectrum(("a", true, 1M));
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = legacy.Uid, BTCAddress = BtcDest, Amount = 0.0005M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            await Apply(Tip + 1, tx);

            var coin = new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0);   // 77,777 sats (Announce)
            var fee = VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.WithdrawalFeeSats(1, 10);
            (bool Ok, string Why) Spend(long destination, long change)
            {
                var built = Network.Main.CreateTransaction();
                built.Inputs.Add(new TxIn(coin));
                built.Outputs.Add(Money.Satoshis(destination), BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey);
                built.Outputs.Add(Money.Satoshis(change), legacy.Script);
                return FrostSigningAuthorization.Authorize(Announce(legacy.Uid, legacy.Script, tx.Hash, built, Minter.Address));
            }

            var honest = Spend(50_000 - fee, 27_777);
            Assert.True(honest.Ok, honest.Why);
            var burn = Spend(1_000, 27_777);                                     // the rest of the payout to the fee
            Assert.False(burn.Ok);
            Assert.Contains("fee rate allows", burn.Why);
            var shortPay = Spend(1_000, 77_777 - 1_000 - fee);                   // the builder's fee, the payout kept in the vault
            Assert.False(shortPay.Ok);
            Assert.Contains("the payout is short", shortPay.Why);
        }

        /// <summary>
        /// The pinned withdrawals are taken oldest first. One that throws when it is led (its vault names a proof height
        /// in the future, a signer library fault) used to end the pass there, on every pass, so no later withdrawal of
        /// any vault was ever led by this validator (second path audit, 14 October 2026).
        /// </summary>
        [Fact]
        public async Task AWithdrawalThatCannotBeLed_DoesNotStopTheOnesAfterIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            await Report(_btc.Mine(Pay(vault.Script, 160_000)));
            var first = await Request(vault.Uid, 0.001M);
            var second = await Request(vault.Uid, 0.0012M);
            var firstPin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(first.Hash, vault.Uid))!.Pins[0];
            var secondPin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(second.Hash, vault.Uid))!.Pins[0];

            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.SignAndBroadcast = (row, p) =>
                row.RequestHash == first.Hash ? throw new ArgumentException("Current block cannot be before last activity block") : Task.FromResult((true, p.Txid));

            var late = Math.Max(firstPin.PinnedAtVfxHeight, secondPin.PinnedAtVfxHeight) + 10 * BtcWithdrawalSigner.TurnBlocks; // everybody's turn has come
            var led = await BtcWithdrawalSigner.TickAsync(Signers[0].Address, late);
            Assert.Equal(new[] { secondPin.Txid }, led);
        }

        [Fact]
        public async Task TheVaultsSigners_StartTheCeremonyThemselves_OneAtATime_UntilBitcoinHasTheTransaction()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var pinnedAt = pin.PinnedAtVfxHeight;

            var addresses = Signers.Select(s => s.Address).ToList();
            Assert.Equal(addresses.OrderBy(a => a, StringComparer.Ordinal), BtcWithdrawalSigner.SignersOf(vault.Uid)); // in ordinal order, as the key records them
            var order = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).ToList();
            Assert.Equal(new[] { 0, 1, 2, 3 }, order.Select(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)));

            var onBitcoin = false;
            var led = new List<string>();
            var succeed = false;
            // "On Bitcoin" is a host showing the transaction signed (the real check verifies every input; this one stands in).
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<BtcTx?>(onBitcoin ? BtcTx.Parse(pin.TxHex, Network.Main) : null);
            VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.BroadcastHexForTests = hex => Task.FromResult<(string?, string?)>((BtcTx.Parse(hex, Network.Main).GetHash().ToString(), null));
            BtcWithdrawalSigner.SignAndBroadcast = (row, p) =>
            {
                Assert.Equal(pin.Txid, p.Txid);
                led.Add(row.RequestHash);
                return Task.FromResult((succeed, succeed ? p.Txid : "validators unreachable"));
            };

            // At the pin's block only the first in line acts. Somebody who holds no share of this vault never does.
            Assert.Empty(await BtcWithdrawalSigner.TickAsync(order[1], pinnedAt));
            Assert.Empty(await BtcWithdrawalSigner.TickAsync(Unfunded.Address, pinnedAt + 1_000));
            Assert.Equal(new[] { pin.Txid }, await BtcWithdrawalSigner.TickAsync(order[0], pinnedAt));

            // Its ceremony failed. One turn later the second in line starts as well; the third still waits.
            BtcWithdrawalSigner.ForgetAttempts();
            Assert.Empty(await BtcWithdrawalSigner.TickAsync(order[1], pinnedAt + BtcWithdrawalSigner.TurnBlocks - 1));
            Assert.Empty(await BtcWithdrawalSigner.TickAsync(order[2], pinnedAt + BtcWithdrawalSigner.TurnBlocks));
            succeed = true;
            Assert.Single(await BtcWithdrawalSigner.TickAsync(order[1], pinnedAt + BtcWithdrawalSigner.TurnBlocks));
            Assert.Equal(2, led.Count);

            // It is out. Nobody starts again: not the one that sent it, and not the others once Bitcoin shows it.
            Assert.Empty(await BtcWithdrawalSigner.TickAsync(order[1], pinnedAt + 50));
            onBitcoin = true;
            foreach (var signer in order)
                Assert.Empty(await BtcWithdrawalSigner.TickAsync(signer, pinnedAt + 500));
            Assert.Equal(2, led.Count);

            // Once Bitcoin's block is reported the withdrawal is settled and there is nothing to act on at all.
            await Report(_btc.Mine(BtcTx.Parse(pin.TxHex, Network.Main)));
            onBitcoin = false;
            BtcWithdrawalSigner.ForgetAttempts();
            foreach (var signer in order)
                Assert.Empty(await BtcWithdrawalSigner.TickAsync(signer, Tip + 500));
        }

        /// <summary>Electrum servers that answer a transaction's confirmations as given (per host and port); restores everything when disposed.</summary>
        private sealed class FakeConfirmations : IDisposable
        {
            private readonly List<VerifiedXCore.Bitcoin.ElectrumX.ClientSettings>? _priorServers = Globals.ClientSettings;
            private readonly Func<VerifiedXCore.Bitcoin.ElectrumX.ClientSettings, string, Task<(bool Ok, int Confirms)>> _priorQuery = VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.QueryConfirms;
            private readonly Func<VerifiedXCore.Bitcoin.ElectrumX.ClientSettings, string, Task<string?>> _priorFetch = BtcWithdrawalSigner.FetchRawTx;

            public FakeConfirmations(params (string Host, int Port, bool Ok, int Confirms)[] answers)
            {
                Globals.ClientSettings = answers.Select(a => new VerifiedXCore.Bitcoin.ElectrumX.ClientSettings { Host = a.Host, Port = a.Port, UseSsl = true }).ToList();
                VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.QueryConfirms = (server, _) =>
                {
                    var a = answers.First(x => x.Host == server.Host && x.Port == server.Port);
                    return Task.FromResult((a.Ok, a.Confirms));
                };
                BtcWithdrawalSigner.FetchRawTx = (_, _) => Task.FromResult<string?>(null);   // no host has a copy
            }

            public void Dispose()
            {
                VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.QueryConfirms = _priorQuery;
                BtcWithdrawalSigner.FetchRawTx = _priorFetch;
                Globals.ClientSettings = _priorServers;
            }
        }

        /// <summary>
        /// C-193: a watched vault's signers skipped the ceremony for a pinned transaction whenever one Electrum server said
        /// Bitcoin knew it (in a block, or merely in its mempool), and every signer asks the same servers: one false
        /// answer stopped the payment network-wide. Two hosts' word is no better: only a validly signed copy stops a
        /// signer, and with none it leads, whatever the hosts say about confirmations.
        /// </summary>
        [Fact]
        public async Task OneServerSayingItKnowsThePinnedTransaction_DoesNotStopTheSigners()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = Signers.Select(s => s.Address).ToList();
            var first = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).First();
            var led = 0;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _realKnown;                     // the production check
            BtcWithdrawalSigner.SignAndBroadcast = (row, p) => { led++; return Task.FromResult((false, "validators unreachable")); };
            string Host(string name) => $"{name}-{Guid.NewGuid():N}";

            async Task<bool> Leads(params (string Host, int Port, bool Ok, int Confirms)[] answers)
            {
                using var _ = new FakeConfirmations(answers);
                BtcWithdrawalSigner.ForgetAttempts();
                var before = led;
                await BtcWithdrawalSigner.TickAsync(first, pin.PinnedAtVfxHeight);
                return led > before;
            }

            Assert.True(await Leads((Host("liar"), 50002, true, 1), (Host("b"), 50002, false, 0), (Host("c"), 50002, false, 0)));   // in a block, says one
            Assert.True(await Leads((Host("liar"), 50002, true, 0), (Host("b"), 50002, false, 0), (Host("c"), 50002, false, 0)));   // in its mempool, says one
            var one = Host("one");
            Assert.True(await Leads((one, 50001, true, 0), (one, 50002, true, 0)));                                                    // one host, two ports
            Assert.True(await Leads((Host("a"), 50002, true, 0), (Host("b"), 50002, true, 1)));                                        // two hosts say they know it
        }

        /// <summary>
        /// C-197: a holder that commits in Round 1 and withholds its share makes every ceremony fail, and every retry asked
        /// the same holders. The leader now leaves out those its last ceremonies named, while the rest still meet the key's
        /// threshold; never itself. When they do not, as many as are missing are asked again, the one named longest ago first.
        /// </summary>
        [Fact]
        public async Task AHolderThatWithheldItsShare_IsLeftOutOfTheNextCeremony_WhileTheRestMeetTheThreshold()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = Signers.Select(s => s.Address).ToList();
            var order = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).ToList();
            var me = order[0];
            var withholders = new Queue<string[]>(new[] { new[] { order[1] }, new[] { order[2] }, Array.Empty<string>() });
            var asked = new List<string[]>();
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            foreach (var s in Signers)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                asked.Add(signers.Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToArray());
                var held = withholders.Dequeue();
                var outcome = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2SharesWithheld, "s", "withheld");
                outcome.Withholders = held.ToList();
                return Task.FromResult((false, "", "", "withheld", (FrostCeremonyOutcome?)outcome));
            };
            try
            {
                async Task Tick() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight); }
                await Tick();
                Assert.Equal(addresses.OrderBy(a => a, StringComparer.Ordinal), asked[0]);         // every holder, the first time
                await Tick();
                Assert.DoesNotContain(order[1], asked[1]);                                        // the one that withheld is left out
                Assert.Contains(me, asked[1]);
                await Tick();
                Assert.Equal(addresses.Where(a => a != order[2]).OrderBy(a => a, StringComparer.Ordinal), asked[2]); // two left out would go below the threshold: one is back
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                foreach (var s in Signers) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }

        /// <summary>
        /// A key signs with a number of its holders fixed when it was made. With fewer of them reachable the leader leads
        /// no ceremony; with as many, it leads one, and the share of the holders it gives the ceremony is not lowered.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(0, true)]
        public async Task TheLeaderLeadsACeremony_OnlyWithAsManyHoldersReachableAsTheKeySignsWith(int belowTheKeysCount, bool leads)
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = Signers.Select(s => s.Address).ToList();
            var order = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).ToList();
            var me = order[0];
            var needed = BtcVaultKeys.MinSigners(BtcVaultKeys.KeyRow(vault.Uid)!);
            Assert.InRange(needed, 2, Signers.Count - 1);
            var reachable = order.Take(needed - belowTheKeysCount).ToList();
            var led = new List<(int Signers, int Threshold)>();
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list.Where(v => reachable.Contains(v.ValidatorAddress)).ToList());
            foreach (var s in Signers)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                led.Add((signers.Count, threshold));
                return Task.FromResult((false, "", "", "not signed here", (FrostCeremonyOutcome?)null));
            };
            try
            {
                BtcWithdrawalSigner.ForgetAttempts();
                await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight);
                if (leads) Assert.Equal((needed, 67), Assert.Single(led));
                else Assert.Empty(led);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                foreach (var s in Signers) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }

        /// <summary>
        /// A ceremony goes on once as many holders as the key signs with have answered, and names the rest as slow. When
        /// one of the holders that answered then withholds its share (or gives one that does not verify), only that
        /// holder is left out of the next attempt: with the slow ones left out too, fewer than the key signs with would
        /// remain, every holder would be asked again, and the same holder would fail every attempt. Six holders, a key
        /// of four, one withholder that answers first and two honest holders that answer late.
        /// </summary>
        [Theory]
        [InlineData(FrostCeremonyFailureCode.Round2SharesWithheld)]
        [InlineData(FrostCeremonyFailureCode.Round2InvalidShares)]
        public async Task AHolderNamedForItsShare_IsLeftOutAlone_AndTheNextAttemptSignsWithTheSlowOnes(FrostCeremonyFailureCode failure)
        {
            await Start();
            var holders = Signers.Concat(new[] { NewKey(), NewKey() }).ToList();
            var vault = await CreateVault(H1 + 1, keyHolders: holders);
            Assert.Equal(4, BtcVaultKeys.MinSigners(BtcVaultKeys.KeyRow(vault.Uid)!));
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = holders.Select(s => s.Address).ToList();
            var order = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).ToList();
            var me = order[0];
            var named = order[1];
            var slow = new[] { order[4], order[5] };
            var asked = new List<string[]>();
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            foreach (var s in holders)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            // The named holder answers first and fails the ceremony whenever it is asked; without it the ceremony signs.
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                asked.Add(signers.Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToArray());
                if (signers.All(v => v.ValidatorAddress != named))
                    return Task.FromResult((true, pin.Txid, "", "", (FrostCeremonyOutcome?)null));
                var outcome = FrostCeremonyOutcome.Fail(failure, "s", "a holder was named for its share");
                if (failure == FrostCeremonyFailureCode.Round2SharesWithheld) outcome.Withholders = new List<string> { named };
                else outcome.InvalidShareHolders = new List<string> { named };
                outcome.SlowHolders = slow.Where(a => signers.Any(v => v.ValidatorAddress == a)).ToList();
                return Task.FromResult((false, "", "", "a holder was named for its share", (FrostCeremonyOutcome?)outcome));
            };
            try
            {
                async Task Tick() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight); }
                await Tick();
                Assert.Equal(addresses.OrderBy(a => a, StringComparer.Ordinal), asked[0]);         // every holder, the first time
                await Tick();
                Assert.Equal(2, asked.Count);
                Assert.Equal(addresses.Where(a => a != named).OrderBy(a => a, StringComparer.Ordinal), asked[1]); // the named one alone is left out
                Assert.Contains(slow[0], asked[1]);
                Assert.Contains(slow[1], asked[1]);                                               // and that attempt signs
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                foreach (var s in holders) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }

        /// <summary>
        /// The share of the holders the leader gives a ceremony is the same for a key made more than a day ago, with
        /// only as many of its holders reachable as it signs with: five of nine.
        /// </summary>
        [Fact]
        public async Task TheShareTheLeaderGivesACeremony_IsNotLoweredForAKeyMadeMoreThanADayAgo()
        {
            await Start();
            var holders = Signers.Concat(Enumerable.Range(0, 5).Select(_ => NewKey())).ToList();
            var vault = await CreateVault(H1 + 1, keyHolders: holders);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            await Apply(H1 + 1 + 7_300);                                                          // a day of blocks is 7,200
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = holders.Select(s => s.Address).ToList();
            var order = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).ToList();
            var me = order[0];
            Assert.Equal(5, BtcVaultKeys.MinSigners(BtcVaultKeys.KeyRow(vault.Uid)!));
            var reachable = order.Take(5).ToList();
            var led = new List<(int Signers, int Threshold)>();
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list.Where(v => reachable.Contains(v.ValidatorAddress)).ToList());
            foreach (var s in holders)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                led.Add((signers.Count, threshold));
                return Task.FromResult((false, "", "", "not signed here", (FrostCeremonyOutcome?)null));
            };
            try
            {
                BtcWithdrawalSigner.ForgetAttempts();
                await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight);
                Assert.Equal((5, 67), Assert.Single(led));
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                foreach (var s in holders) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }

        /// <summary>
        /// A holder whose Round 2 share does not verify also makes every ceremony fail. Named by the aggregation, it is left
        /// out of the next ceremonies for the transaction, as a withholder is, while the rest still meet the threshold.
        /// </summary>
        [Fact]
        public async Task AHolderWhoseShareDoesNotVerify_IsLeftOutOfTheNextCeremony_WhileTheRestMeetTheThreshold()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = Signers.Select(s => s.Address).ToList();
            var order = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).ToList();
            var me = order[0];
            var cheaters = new Queue<string[]>(new[] { new[] { order[1] }, Array.Empty<string>() });
            var asked = new List<string[]>();
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            foreach (var s in Signers)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                asked.Add(signers.Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToArray());
                var outcome = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2InvalidShares, "s", "invalid share");
                outcome.InvalidShareHolders = cheaters.Dequeue().ToList();
                return Task.FromResult((false, "", "", "invalid share", (FrostCeremonyOutcome?)outcome));
            };
            try
            {
                async Task Tick() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight); }
                await Tick();
                Assert.Equal(addresses.OrderBy(a => a, StringComparer.Ordinal), asked[0]);         // every holder, the first time
                await Tick();
                Assert.DoesNotContain(order[1], asked[1]);                                        // the one whose share failed is left out
                Assert.Contains(me, asked[1]);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                foreach (var s in Signers) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }

        /// <summary>
        /// "Nothing is pinned, so nothing is signed" holds only while the block that made the pin stays in the chain.
        /// The signers therefore leave a pin's block to settle before anyone leads or joins a ceremony for it: a
        /// signature given at once would outlive the block if it were replaced.
        /// </summary>
        [Fact]
        public async Task NoSignerSignsAPin_UntilItsBlockHasSettled()
        {
            BtcWithdrawalSigner.SettleBlocksOverride = null; // the real wait
            Assert.Equal(10, BtcWithdrawalSigner.SettleBlocks);
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins);
            var pinned = BtcTx.Parse(pin.TxHex, Network.Main);
            var pinnedAt = pin.PinnedAtVfxHeight;
            Assert.Equal(Tip, pinnedAt);

            var led = new List<string>();
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.SignAndBroadcast = (_, p) => { led.Add(p.Txid); return Task.FromResult((true, p.Txid)); };
            var addresses = Signers.Select(s => s.Address).ToList();
            var first = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).First();

            // In the pin's own block, and for the nine after it: nobody leads, and nobody gives a share to one who does.
            Assert.Empty(await BtcWithdrawalSigner.TickAsync(first, pinnedAt));
            Assert.Empty(await BtcWithdrawalSigner.TickAsync(first, pinnedAt + BtcWithdrawalSigner.SettleBlocks - 1));
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address));
            Assert.False(ok);
            Assert.Contains("once the block that fixed it has settled", why);
            Assert.True(BtcWithdrawals.IsPinnedTransaction(request.Hash, vault.Uid, pin.Txid).Ok); // it is fixed; it is only not signed yet
            await Apply(pinnedAt + BtcWithdrawalSigner.SettleBlocks - 1);
            Assert.False(FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address)).Item1);

            // From the tenth block on it is signed as before.
            await Apply(pinnedAt + BtcWithdrawalSigner.SettleBlocks);
            (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address));
            Assert.True(ok, why);
            Assert.Equal(new[] { pin.Txid }, await BtcWithdrawalSigner.TickAsync(first, pinnedAt + BtcWithdrawalSigner.SettleBlocks));
            Assert.Single(led);
        }
    }
}
