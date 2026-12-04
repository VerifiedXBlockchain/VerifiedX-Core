using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault the chain does not watch (created before the recording height, so no key of it is held in state) is frozen
    /// from the attestation height, and no transaction is fixed in state for it. From then its signers give no share for any
    /// of its withdrawals or exits: <c>/frost/sign/start</c> refuses before any other work is done for the start (no
    /// Electrum lookup, no session, no record in the signing tracker, no pin), Round 2 refuses again, and
    /// <see cref="VBTCService.CompleteWithdrawal"/> starts no ceremony. Every rule that judged such a vault's transactions
    /// on its own (fee and amount bounds, coin pins and their reclaim, the one-transaction record, the room of its
    /// requesters) is behind this refusal. A watched vault's pinned withdrawal is still signed.
    /// </summary>
    public partial class SigningRoomTests
    {
        private const string NotWatched = "is not watched by the chain";
        private const long LegacyCoinSats = 77_777;   // what StartOf announces for a coin state does not hold
        private const long LegacyAmountSats = 50_000;

        /// <summary>A vault made before the recording height, its owner's open withdrawal, and this validator holding a share of its key.</summary>
        private async Task<(string Uid, NBitcoin.Script Script, string Request)> LegacyVaultWithAWithdrawal()
        {
            var legacy = await CreateVault(H1 - 50, keyHolders: Signers);
            await Start();
            var request = RequestTx(legacy.Uid, LegacyAmountSats / 100_000_000M, Minter);
            await Apply(Tip + 1, request);
            Assert.NotNull(VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, legacy.Uid));
            Freeze();
            HoldShare(legacy.Uid);
            Serve();
            return (legacy.Uid, legacy.Script, request.Hash);
        }

        /// <summary>The attestation height is the next block: vaults the chain does not watch are frozen from it (restored by the base class).</summary>
        private static void Freeze() => Globals.BitcoinAttestationHeight = Tip + 1;

        /// <summary>
        /// A payout as the earlier rules for such a vault accepted it: <paramref name="inputs"/> coins of the vault in, the
        /// destination paid the amount less the builder's fee, the rest back to the vault.
        /// </summary>
        private static BtcTx LegacyPayout(NBitcoin.Script vault, int inputs = 1, long? destinationSats = null, Action<BtcTx>? shape = null)
        {
            var tx = Network.Main.CreateTransaction();
            for (var i = 0; i < inputs; i++)
                tx.Inputs.Add(new TxIn(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0)));
            var fee = BitcoinTransactionService.WithdrawalFeeSats(inputs, 10);
            var destination = destinationSats ?? LegacyAmountSats - fee;
            tx.Outputs.Add(Money.Satoshis(destination), BitcoinAddress.Create(BtcDest, Network.Main).ScriptPubKey);
            tx.Outputs.Add(Money.Satoshis(LegacyCoinSats * inputs - LegacyAmountSats), vault);
            shape?.Invoke(tx);
            return tx;
        }

        /// <summary>Counts the Electrum confirmation lookups sign/start makes for inputs' parents (answering "deep").</summary>
        private void CountParentLookups(out Func<int> lookups)
        {
            var count = 0;
            FrostSigningAuthorization.ParentConfirmations = _ => { Interlocked.Increment(ref count); return Task.FromResult<int?>(50); };
            lookups = () => Volatile.Read(ref count);
        }

        /// <summary>The start is refused as for a vault the chain does not watch, and changes nothing here.</summary>
        private async Task RefusedAsUnwatched(FrostSigningStartRequest start, string vaultUid)
        {
            var inProgress = FrostWithdrawalSigningTracker.HasCeremonyInProgress(vaultUid, start.WithdrawalRequestHash);
            var signed = FrostWithdrawalSigningTracker.HasSignedTransaction(vaultUid, start.WithdrawalRequestHash);
            var (code, body) = await Post(start);
            Assert.True(code == HttpStatusCode.Forbidden, $"{(int)code} {body}");
            Assert.Contains(NotWatched, body);
            Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(start.SessionId));
            Assert.False(FrostSessionStorage.SigningStartSeen(start.SessionId));
            Assert.Equal(inProgress, FrostWithdrawalSigningTracker.HasCeremonyInProgress(vaultUid, start.WithdrawalRequestHash));
            Assert.Equal(signed, FrostWithdrawalSigningTracker.HasSignedTransaction(vaultUid, start.WithdrawalRequestHash));
        }

        [Fact]
        public async Task AnUnwatchedVaultsStart_WithThousandsOfInputs_AsksElectrumNothing()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            CountParentLookups(out var lookups);
            var padded = LegacyPayout(legacy.Script, inputs: 400);
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, padded, Minter, full: false), legacy.Uid);
            Assert.Equal(0, lookups());
        }

        [Fact]
        public async Task AnOwnersSignedStartSentAgainByAHolder_OpensNoSessionInTheOwnersName()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var owners = StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false);
            // A holder keeps the owner's session id, leader and signature, and puts its own transaction under them.
            var holders = LegacyPayout(legacy.Script, inputs: 2);
            var replayed = StartOf(legacy.Uid, legacy.Script, legacy.Request, holders, Minter, full: false);
            replayed.SessionId = owners.SessionId;
            replayed.Timestamp = owners.Timestamp;
            replayed.LeaderSignature = owners.LeaderSignature;
            await RefusedAsUnwatched(replayed, legacy.Uid);
            await RefusedAsUnwatched(owners, legacy.Uid);
        }

        [Fact]
        public async Task AnUnwatchedVaultsStartOnAReclaimablePin_IsRefusedBeforeAnyReclaimVerdictIsRead()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var other = LegacyPayout(legacy.Script);
            var coin = $"{other.Inputs[0].PrevOut.Hash}:{other.Inputs[0].PrevOut.N}".ToLowerInvariant();
            // A pin of another withdrawal, signed long enough ago to be reclaimable, on the coin this start spends.
            Assert.True(FrostWithdrawalSigningTracker.RestorePin(legacy.Uid, "another-withdrawal", new string('a', 64), new List<string> { coin }, Now - 7_200));
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, other, Minter, full: false), legacy.Uid);
            var pin = Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(legacy.Uid));
            Assert.Equal("another-withdrawal", pin.WithdrawalRequestHash);
        }

        [Fact]
        public async Task AnUnwatchedVaultsUnminableTransaction_IsNotSignedNorPinned()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var farFuture = LegacyPayout(legacy.Script, shape: tx =>
            {
                tx.LockTime = new LockTime(1_900_000_000);
                tx.Version = 0x7fffffff;
                tx.Inputs[0].Sequence = new Sequence(0x12345678u);
            });
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, farFuture, Minter, full: false), legacy.Uid);
            var twice = LegacyPayout(legacy.Script, inputs: 2, shape: tx => tx.Inputs[1].PrevOut = tx.Inputs[0].PrevOut);
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, twice, Minter, full: false), legacy.Uid);
            Assert.Empty(FrostWithdrawalSigningTracker.GetContractPins(legacy.Uid));
        }

        [Fact]
        public async Task SigningAnUnwatchedVaultsTransactionAgain_DoesNotRefreshItsPin()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var signed = LegacyPayout(legacy.Script);
            var coin = $"{signed.Inputs[0].PrevOut.Hash}:{signed.Inputs[0].PrevOut.N}".ToLowerInvariant();
            var signedAt = Now - 2_000;
            Assert.True(FrostWithdrawalSigningTracker.RestorePin(legacy.Uid, legacy.Request, signed.GetHash().ToString(), new List<string> { coin }, signedAt));
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, signed, Minter, full: false), legacy.Uid);
            Assert.Equal(signedAt, Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(legacy.Uid)).PinnedAt);
        }

        [Fact]
        public async Task AnUnwatchedVaultsPayoutPaddedWithInputs_IsNotSigned()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            // The payout nearly all burned as fee, the cap raised by inputs whose value goes straight back to the vault.
            var padded = LegacyPayout(legacy.Script, inputs: 60, destinationSats: 330);
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, padded, Minter, full: false), legacy.Uid);
        }

        [Fact]
        public async Task AnUnwatchedVaultsPayoutWithItsFeeFromTheVault_IsNotSigned()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            // The destination paid the whole amount, and up to 546 sats of fee taken from the vault's other coins.
            var full = LegacyPayout(legacy.Script, destinationSats: LegacyAmountSats, shape: tx => tx.Outputs[1].Value -= Money.Satoshis(546));
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, full, Minter, full: false), legacy.Uid);
        }

        [Fact]
        public async Task AnUnwatchedVaultsInputLeftInProgress_DoesNotTurnTheNextStartIntoACooldown()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var tx = LegacyPayout(legacy.Script);
            var start = StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, full: false);
            // A ceremony an earlier build accepted and its coordinator left mid-way, past the stale time.
            FrostWithdrawalSigningTracker.RecordSigningStarted(legacy.Uid, legacy.Request, "stalled-session", 0, start.MessageHash, start.AllInputSighashes);
            await RefusedAsUnwatched(start, legacy.Uid);
            var again = StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, full: false);
            var (code, body) = await Post(again);
            Assert.Equal(HttpStatusCode.Forbidden, code);
            Assert.Contains(NotWatched, body);
            Assert.DoesNotContain("Retry allowed", body);
        }

        [Fact]
        public async Task AnUnwatchedVaultsStart_IsNotJudgedByOneElectrumServersConfirmedAnswer()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            CountParentLookups(out var lookups);   // every server would say "50 confirmations"
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script, inputs: 3), Minter, full: false), legacy.Uid);
            Assert.Equal(0, lookups());
        }

        [Fact]
        public async Task AnUnwatchedVaultsRequester_TakesNoPlaceInTheSigningRoom()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var tx = LegacyPayout(legacy.Script, inputs: FrostSessionStorage.MAX_SIGNING_SESSIONS_PER_LEADER);
            for (var input = 0; input < tx.Inputs.Count; input++)
            {
                var (code, body) = await Post(StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, input, full: false));
                Assert.True(code == HttpStatusCode.Forbidden, $"{(int)code} {body}");
            }
            Assert.Empty(Places());
            // A watched vault's withdrawal still has its room here.
            var watched = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(watched.Script, coins: 1, sats: 150_000);
            var (request, pinned) = await Withdraw(watched.Uid, 0.001M);
            HoldShare(watched.Uid);
            await Taken(StartOf(watched.Uid, watched.Script, request.Hash, pinned, Signers[0]));
        }

        [Fact]
        public async Task AfterARestart_AnUnwatchedVaultsCoinIsNotSignedForAnotherWithdrawal()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            // A restart left no pin for the coin a completed withdrawal's unconfirmed transaction spends.
            FrostWithdrawalSigningTracker.ResetForTests();
            Assert.Empty(FrostWithdrawalSigningTracker.GetContractPins(legacy.Uid));
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false), legacy.Uid);
        }

        [Fact]
        public async Task AnUnwatchedVaultsCoinPinnedToALiveTransaction_IsNotFreedWhenElectrumGivesNoAnswer()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            FrostSigningAuthorization.ParentConfirmations = _ => Task.FromResult<int?>(null);
            var other = LegacyPayout(legacy.Script);
            var coin = $"{other.Inputs[0].PrevOut.Hash}:{other.Inputs[0].PrevOut.N}".ToLowerInvariant();
            Assert.True(FrostWithdrawalSigningTracker.RestorePin(legacy.Uid, "live-withdrawal", new string('b', 64), new List<string> { coin }, Now - 7_200));
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, other, Minter, full: false), legacy.Uid);
            Assert.Equal("live-withdrawal", Assert.Single(FrostWithdrawalSigningTracker.GetContractPins(legacy.Uid)).WithdrawalRequestHash);
        }

        [Fact]
        public async Task AStartForAnUnwatchedVault_FixesNoTransactionForItsLeader()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var first = LegacyPayout(legacy.Script);
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, first, Minter, full: false), legacy.Uid);
            // Nothing was recorded for the withdrawal: no transaction is held against a later start.
            var (blocked, _) = FrostWithdrawalSigningTracker.CheckWithdrawalSigning(legacy.Uid, legacy.Request, 0,
                StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false).MessageHash);
            Assert.False(blocked);
            // An exit of such a vault is refused the same way, whoever leads it.
            var exit = StartOf(legacy.Uid, legacy.Script, $"{FrostSigningAuthorization.BtcExitPrefix}{new string('c', 16)}_{legacy.Uid[..8]}", first, Signers[0], full: false);
            var (ok, why) = FrostSigningAuthorization.Authorize(exit);
            Assert.False(ok);
            Assert.Contains(NotWatched, why);
        }

        [Fact]
        public async Task TwoWithdrawalsOfAnUnwatchedVaultOnOneCoin_AreNeitherSigned()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var second = RequestTx(legacy.Uid, LegacyAmountSats / 100_000_000M, Minter);
            Globals.BitcoinAttestationHeight = long.MaxValue; // a second request, mined before the freeze
            await Apply(Tip + 1, second);
            Freeze();
            var a = LegacyPayout(legacy.Script);
            var b = LegacyPayout(legacy.Script, shape: tx => tx.Inputs[0].PrevOut = a.Inputs[0].PrevOut);
            await Task.WhenAll(
                RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, a, Minter, full: false), legacy.Uid),
                RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, second.Hash, b, Minter, full: false), legacy.Uid));
            // And a ceremony opened before this rule gets no share at Round 2.
            Assert.Contains(NotWatched, FrostSigningAuthorization.WithdrawalNoLongerSignable(legacy.Request, legacy.Uid));
            Assert.Contains(NotWatched, FrostSigningAuthorization.WithdrawalNoLongerSignable(second.Hash, legacy.Uid));
        }

        [Fact]
        public async Task ConcurrentStartsOfAnUnwatchedVault_OpenNoSession()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var tx = LegacyPayout(legacy.Script);
            var starts = Enumerable.Range(0, 40).Select(_ => StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, full: false)).ToList();
            var answers = await Task.WhenAll(starts.Select(Post));
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.Forbidden, a.Code));
            Assert.Empty(FrostSessionStorage.SigningSessions);
        }

        [Fact]
        public async Task AnUnwatchedVaultsShare_IsNotGivenWhereNoSigningRecordCouldBeKept()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            // No record of a signing is kept, nor needed: no share is given for such a vault at sign/start or at Round 2.
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false), legacy.Uid);
            Assert.Contains(NotWatched, FrostSigningAuthorization.WithdrawalNoLongerSignable(legacy.Request, legacy.Uid));
            Assert.Empty(VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.ForPayment(legacy.Uid, legacy.Request));
        }

        [Fact]
        public async Task ACopyOfAnUnwatchedVaultsStartSentAgain_AsksElectrumNothing()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            CountParentLookups(out var lookups);
            var tx = LegacyPayout(legacy.Script);
            var coin = $"{tx.Inputs[0].PrevOut.Hash}:{tx.Inputs[0].PrevOut.N}".ToLowerInvariant();
            Assert.True(FrostWithdrawalSigningTracker.RestorePin(legacy.Uid, "blocking-withdrawal", new string('d', 64), new List<string> { coin }, Now));
            var start = StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, full: false);
            for (var copy = 0; copy < 10; copy++)
            {
                var (code, body) = await Post(start);
                Assert.Equal(HttpStatusCode.Forbidden, code);
                Assert.Contains(NotWatched, body);
            }
            Assert.Equal(0, lookups());
        }

        [Fact]
        public async Task AnUnwatchedVaultsStart_IsRefusedWhileNoPinIsRestoredYet()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            // The server answers before the pins are rebuilt from the signing records: none are held yet.
            Assert.Empty(FrostWithdrawalSigningTracker.GetAllContractPins());
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false), legacy.Uid);
        }

        [Fact]
        public async Task AnUnwatchedVaultsDerivedInputSessionIds_AreNotTakenByAnotherLeader()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var tx = LegacyPayout(legacy.Script, inputs: 2);
            var owners = StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, full: false);
            // Another leader takes the id the owner's second input would use.
            var squatter = Funded();
            var taken = StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, squatter, input: 1, full: false);
            taken.SessionId = owners.SessionId + ":i1";
            taken.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{taken.SessionId}.{squatter.Address}.{taken.Timestamp}", squatter.Key, squatter.Pub);
            await RefusedAsUnwatched(taken, legacy.Uid);
            Assert.False(FrostSessionStorage.SigningStartSeen(owners.SessionId + ":i1"));
        }

        [Fact]
        public async Task AStaleSessionOfAnUnwatchedVault_CannotFailANewerOne()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var tx = LegacyPayout(legacy.Script);
            var older = StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, timestamp: Now - 400, full: false);
            var newer = StartOf(legacy.Uid, legacy.Script, legacy.Request, tx, Minter, full: false);
            await RefusedAsUnwatched(older, legacy.Uid);
            await RefusedAsUnwatched(newer, legacy.Uid);
            Assert.Empty(FrostSessionStorage.SigningSessions);
        }

        [Fact]
        public async Task TheCoordinator_StartsNoCeremonyNorAsksForPins_ForAnUnwatchedVaultsWithdrawal()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var (success, vfxTxHash, btcTxHash, error, ceremony) = await VBTCService.CompleteWithdrawal(legacy.Uid, legacy.Request);
            Assert.False(success);
            Assert.Contains(NotWatched, error);
            Assert.Equal("", vfxTxHash);
            Assert.Equal("", btcTxHash);
            Assert.Null(ceremony);
            // Nor for one handed over by another node (delegated parameters): it is the vault that decides.
            (success, _, _, error, ceremony) = await VBTCService.CompleteWithdrawal(legacy.Uid, "a-row-this-node-does-not-hold",
                delegatedAmount: 0.0005M, delegatedBTCDestination: BtcDest, delegatedFeeRate: 10);
            Assert.False(success);
            Assert.Contains(NotWatched, error);
            Assert.Null(ceremony);
        }

        [Fact]
        public async Task ACeremonyOpenedBeforeTheFreeze_GetsNoShareAtRoundTwoFromIt()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            // A session this validator kept before the freeze, under the earlier rules; the freeze comes before its Round 2.
            Globals.BitcoinAttestationHeight = long.MaxValue;
            var start = await Taken(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false));
            Freeze();

            var (code, body) = await Round2(start, Minter);
            Assert.True(code == HttpStatusCode.Conflict, $"{(int)code} {body}");
            Assert.Contains(NotWatched, body);
            Assert.False(FrostSessionStorage.SigningSessions[start.SessionId].NonceConsumed);
            Assert.Empty(FrostSessionStorage.SigningSessions[start.SessionId].Round2Shares);
        }

        [Fact]
        public void WhetherAVaultIsWatched_UnreadAsAnswer_RefusesIt()
        {
            var store = VerifiedXCore.Data.DbContext.DB_BtcAttest;
            try
            {
                Freeze();
                VerifiedXCore.Data.DbContext.DB_BtcAttest = null!;
                Assert.Contains("could not be read", FrostSigningAuthorization.UnwatchedVaultRefusal("any-vault"));
            }
            finally { VerifiedXCore.Data.DbContext.DB_BtcAttest = store; }
        }

        [Fact]
        public async Task TheRawWithdrawalBuilders_BuildNothingForAnUnwatchedVault()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
            var prepared = Newtonsoft.Json.Linq.JObject.Parse(await api.PrepareCompleteWithdrawalRaw(new VerifiedXCore.Bitcoin.Controllers.PrepareCompleteWithdrawalRawPayload
                { OwnerAddress = Minter.Address, SmartContractUID = legacy.Uid, WithdrawalRequestHash = legacy.Request }));
            Assert.False((bool)prepared["Success"]!);
            Assert.Contains(NotWatched, (string)prepared["Message"]!);
            var raw = Newtonsoft.Json.Linq.JObject.Parse(await api.GetRawCompleteWithdrawalTxData(new VerifiedXCore.Bitcoin.Controllers.RawCompleteWithdrawalTxPayload
                { SmartContractUID = legacy.Uid, FromAddress = Minter.Address, WithdrawalRequestHash = legacy.Request, BTCTransactionHash = new string('e', 64), Amount = 0.0005M, BTCDestination = BtcDest }));
            Assert.False((bool)raw["Success"]!);
            Assert.Contains(NotWatched, (string)raw["Message"]!);
        }

        [Fact]
        public async Task BeforeTheFreeze_AnUnwatchedVaultsWithdrawalIsStillSignedThroughRoundTwo()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            Globals.BitcoinAttestationHeight = Tip + 2; // the migration window: the next block is not frozen yet
            Assert.Null(FrostSigningAuthorization.UnwatchedVaultRefusal(legacy.Uid));
            var start = await Taken(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false));
            await ShareGiven(start, Minter);
        }

        [Fact]
        public async Task AWatchedVaultsPinnedWithdrawal_IsStillSignedThroughRoundTwo()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(vault.Script, coins: 1, sats: 150_000);
            var (request, pinned) = await Withdraw(vault.Uid, 0.001M);
            HoldShare(vault.Uid);
            Serve();
            Assert.Null(FrostSigningAuthorization.UnwatchedVaultRefusal(vault.Uid));
            var start = await Taken(StartOf(vault.Uid, vault.Script, request.Hash, pinned, Signers[0]));
            await ShareGiven(start, Signers[0]);
        }
    }
}
