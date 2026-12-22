using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A full creation room's places went to whoever paid more in fees for each place than the owner, and an ordinary owner had
    /// paid next to nothing: keeping every owner out cost a few thousandths of a VFX. Now a full room's place goes only to a
    /// leader that paid the priority fee (1 VFX) for each place it would hold over the last 50 blocks; above it, by fees for
    /// each place, then by what it holds for each place. A start kept out for want of it is told so, and a web wallet's
    /// coordinator holding the owner's signed fee sends it then, once, and runs the ceremony again with those validators.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        [Fact]
        public void AFullRoomsPlace_GoesOnlyToALeaderThatPaidThePriorityFeeForEachPlace_ThenByFees_ThenByHoldings()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var now = TimeUtil.GetTime();
            var sessions = new List<DKGSession>();
            DKGSession Open(string leader)
            {
                var s = new DKGSession { SessionId = Guid.NewGuid().ToString(), LeaderAddress = leader, StartTimestamp = now, LastProgressTimestamp = now };
                sessions.Add(s);
                return s;
            }
            var tickets = new Dictionary<string, decimal> { ["xSquatter"] = 2M };                // 0.5 for each of four places
            var balances = new Dictionary<string, decimal> { ["xSquatter"] = 10M, ["xOwner"] = 1M };
            decimal Spent(string a) => tickets.TryGetValue(a, out var t) ? t : 0M;
            decimal Of(string a) => balances.TryGetValue(a, out var b) ? b : 0M;
            var squatted = Enumerable.Range(0, 4).Select(_ => Open("xSquatter")).ToList();

            // Below the floor: no place, and told why.
            tickets["xOwner"] = 0.9M;
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent));
            Assert.StartsWith(DkgPriorityFee.Marker, FrostSessionStorage.DkgFullRoomRefusal(sessions, now, "xOwner", Spent));
            // At it: a place held below the floor is given up first.
            tickets["xOwner"] = 1M;
            Assert.Contains(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent), squatted);

            // A leader holding a place here already needs the fee for each place it would hold.
            Open("xOwner");
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent));
            Assert.Contains("2", FrostSessionStorage.DkgFullRoomRefusal(sessions, now, "xOwner", Spent));
            tickets["xOwner"] = 2M;
            Assert.Contains(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent), squatted);

            // Above the floor: by fees for each place, then by holdings for each place.
            tickets["xSquatter"] = 4M;                                                          // 1 for each of its four places
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent));             // 1 each; it holds 0.5 a place against 2.5
            Assert.Equal(FrostSessionStorage.DkgRoomFullReason, FrostSessionStorage.DkgFullRoomRefusal(sessions, now, "xOwner", Spent)); // it paid: room full, no fee asked
            balances["xOwner"] = 6M;                                                            // 3 held for each of its two places
            Assert.Contains(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent), squatted);
        }

        /// <summary>Through /frost/dkg/start: a full room tells a leader that has not paid the priority fee that it is needed, and lets it in once paid.</summary>
        [Fact]
        public async Task AFullRoom_AsksForThePriorityFee_AndLetsInALeaderThatPaidIt()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var client = await Participant();
            FrostSessionStorage.DKGSessions.Clear();
            var fillers = new List<DKGSession>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xFill" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 1_000M);
                fillers.Add(Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24"));
            }
            var owner = NewKey();
            Holds(owner.Address, 10M);
            try
            {
                FrostSessionStorage.TicketFeesForTests = a => a == owner.Address ? 0.01M : 0.5M;
                var (status, body) = await Post(client, StartBy(owner));
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                Assert.Contains(DkgPriorityFee.Marker, body);
                Assert.All(fillers, f => Assert.False(f.IsAborted));

                FrostSessionStorage.TicketFeesForTests = a => a == owner.Address ? 1M : 0.5M;
                (status, body) = await Post(client, StartBy(owner));
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.Single(fillers, f => f.IsAborted);
            }
            finally { FrostSessionStorage.TicketFeesForTests = null; }
        }

        /// <summary>
        /// The coordinator: validators that refuse the start for want of the priority fee, more than the participation floor can
        /// spare (6 of 20 with a floor of 15), are not left out while the owner's signed fee is held; it is sent once and the
        /// ceremony runs again with them. As many as the floor can spare (5) are left out and the fee is kept: their word
        /// that their places are full is not checked. With free places it is never sent; with no fee held they are left out,
        /// as any refusal.
        /// </summary>
        [Theory]
        [InlineData(true, true, 6)]
        [InlineData(true, true, 5)]
        [InlineData(true, false, 5)]
        [InlineData(false, true, 6)]
        public async Task TheCoordinator_SendsTheHeldPriorityFeeOnce_OnlyWhenTheFloorNeedsThoseAskingForIt(bool roomsFull, bool feeHeld, int askingCount)
        {
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var asking = validators.Take(askingCount).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var needed = askingCount > 20 - 15;
            var sent = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                if (roomsFull && sent == 0 && participants.Any(p => asking.Contains(p.ValidatorAddress)))
                {
                    foreach (var p in participants.Where(p => asking.Contains(p.ValidatorAddress)))
                    {
                        attempt.Failed[p.ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                        attempt.Busy.Add(p.ValidatorAddress);
                    }
                    attempt.Error = "places full";
                }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: feeHeld ? () => { sent++; return Task.FromResult(true); } : null);
                Assert.NotNull(run.Result);
                var paid = roomsFull && feeHeld && needed;
                Assert.Equal(paid ? 1 : 0, sent);
                if (roomsFull && !paid) Assert.Equal(asking, run.Excluded.Keys.ToHashSet(StringComparer.Ordinal));   // left out, as any refusal
                else
                {
                    Assert.Empty(run.Excluded);
                    Assert.Equal(20, run.Result!.ParticipantAddresses.Count);
                }
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// One validator asking for the priority fee makes the owner pay only when the ceremony cannot go on without it: with
        /// the floor able to spare it, it is left out and the fee kept; with other refusals leaving the ceremony exactly one
        /// short, the fee is sent once and it is kept in; when even keeping it leaves the ceremony short, the fee is not spent
        /// on an attempt that cannot meet the floor.
        /// </summary>
        [Theory]
        [InlineData(0, false, true)]
        [InlineData(5, true, true)]
        [InlineData(6, false, false)]
        public async Task OneValidatorAskingForTheFee_MakesTheOwnerPay_OnlyWhenTheCeremonyNeedsIt(int otherRefusals, bool paid, bool completes)
        {
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var asker = validators[0].ValidatorAddress;
            var refusing = validators.Skip(1).Take(otherRefusals).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var sent = 0;
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                if (attempts++ == 0)
                {
                    attempt.Failed[asker] = FrostMPCService.PriorityFeeNeededFailure;
                    attempt.Busy.Add(asker);
                    foreach (var address in refusing) attempt.Failed[address] = "did not answer the DKG start";
                    attempt.Error = "places full";
                }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: () => { sent++; return Task.FromResult(true); });
                Assert.Equal(paid ? 1 : 0, sent);
                Assert.Equal(completes, run.Result != null);
                if (completes) Assert.Equal(paid, run.Result!.ParticipantAddresses.Contains(asker));
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// The fee an owner signs is a plain transfer of nothing from its address to itself with the priority fee as its fee: what
        /// the prepare route gives is that, signed it passes, and it is admitted as any transaction; changed, it is refused.
        /// </summary>
        [Fact]
        public async Task ThePriorityFeeTransaction_IsTheOwnersPlainFee_AndPassesAsAnyTransaction()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            var tx = DkgPriorityFee.Template(owner.Address);
            Assert.Equal(owner.Address, tx.FromAddress);
            Assert.Equal(owner.Address, tx.ToAddress);
            Assert.Equal(0M, tx.Amount);
            Assert.Equal(1M, tx.Fee);
            Assert.Equal("No priority fee transaction.", DkgPriorityFee.Refusal(null, owner.Address));
            Assert.Contains("not signed", DkgPriorityFee.Refusal(tx, owner.Address));
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            Assert.Null(DkgPriorityFee.Refusal(tx, owner.Address));
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            Assert.True(ok, "VerifyTX: " + why);

            var cheaper = DkgPriorityFee.Template(owner.Address);
            cheaper.Fee = 0.5M;
            cheaper.Build();
            cheaper.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(cheaper.Hash, owner.Key, owner.Pub);
            Assert.Contains("at least", DkgPriorityFee.Refusal(cheaper, owner.Address));
            var toAnother = DkgPriorityFee.Template(owner.Address);
            toAnother.ToAddress = NewKey().Address;
            toAnother.Build();
            toAnother.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(toAnother.Hash, owner.Key, owner.Pub);
            Assert.Contains("to itself", DkgPriorityFee.Refusal(toAnother, owner.Address));
            var edited = DkgPriorityFee.Template(owner.Address);
            edited.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(edited.Hash, owner.Key, owner.Pub);
            edited.Fee = 2M;                                                                   // its hash no longer its content's
            Assert.Contains("hash", DkgPriorityFee.Refusal(edited, owner.Address));
        }

        /// <summary>
        /// A creation a wallet leads with its owner's key: validators its floor needs ask for the priority fee, and it is paid from the
        /// owner's account, once, shown in the wallet, and the ceremony runs again with them. Not paid without the owner's key, for
        /// a ceremony signed elsewhere, where what is left would not lead the ceremony, or out of a validator's stake.
        /// </summary>
        [Theory]
        [InlineData("holds enough", true)]
        [InlineData("another wallet's owner", false)]
        [InlineData("signed elsewhere", false)]
        [InlineData("holds the fee only", false)]
        [InlineData("validates on what it holds", false)]
        public async Task ACreationAWalletLeads_PaysTheFeeFromItsOwnersAccount_WhenTheFloorNeedsThoseAskingForIt(string owner, bool paid)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var (priorPoll, priorTip) = (DkgPriorityFee.PollMilliseconds, Globals.LastBlock);
            DkgPriorityFee.PollMilliseconds = 10;
            var key = NewKey();
            var validating = owner == "validates on what it holds";
            var held = owner == "holds the fee only" ? 1M : validating ? ValidatorService.ValidatorRequiredAmount() + 1M : 10M;
            Holds(key.Address, held);
            if (owner != "another wallet's owner")
                AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = held, IsValidating = validating });
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            List<Transaction> Sent() => TransactionData.GetPool().Find(t => t.FromAddress == key.Address).ToList();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                if (Sent().Count == 0)
                {
                    foreach (var p in participants.Take(6)) attempt.Failed[p.ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                    attempt.Error = "places full";
                }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                return Task.FromResult(attempt);
            };
            try
            {
                var auths = owner != "signed elsewhere" ? null : Enumerable.Range(0, 3)
                    .Select(_ => new PreSignedLeaderAuth { SessionId = Guid.NewGuid().ToString(), StartSignature = "s", StartTimestamp = 1 }).ToList();
                var ceremony = FrostMPCService.CoordinateDKGCeremony("c", key.Address, validators, 51, preSignedAuths: auths,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable");
                // The next block holds what this wallet sent.
                for (var i = 0; i < 1_000 && !ceremony.IsCompleted && Sent().Count == 0; i++) await Task.Delay(10);
                var next = new Block { Height = priorTip.Height + 1, Hash = "b-fee-of-" + key.Address, PrevHash = priorTip.Hash, Transactions = Sent() };
                BlockchainData.GetBlocks().InsertSafe(next);
                Globals.LastBlock = next;
                var run = await ceremony;

                Assert.Equal(paid ? 20 : 0, run.Result?.ParticipantAddresses.Count ?? 0);
                Assert.Equal(paid ? 1 : 0, Sent().Count);
                if (!paid) return;
                var fee = Sent()[0];
                Assert.Null(DkgPriorityFee.Refusal(fee, key.Address));
                Assert.Equal(1M, fee.Fee);
                var shown = TransactionData.GetAll().FindOne(t => t.Hash == fee.Hash);
                Assert.Equal((-1M, TransactionStatus.Pending), (shown?.Fee, shown?.TransactionStatus));      // so it is followed until mined, or given up
                Assert.Equal(held - 1M, AccountData.GetSingleAccount(key.Address)!.Balance);
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                (DkgPriorityFee.PollMilliseconds, Globals.LastBlock) = (priorPoll, priorTip);
                BlockchainData.GetBlocks().DeleteManySafe(b => b.Hash == "b-fee-of-" + key.Address);
            }
        }

        /// <summary>
        /// The fee is paid once where the ceremony was begun again: an earlier one still waiting to be mined is waited for, and one mined
        /// since the ceremony began is the fee it was asked for. A block's transactions leave the pool some time after it became the tip:
        /// a fee found there then is in that block. A ceremony its owner cancelled pays none, and makes no further attempt.
        /// </summary>
        [Theory]
        [InlineData("an earlier fee waits")]
        [InlineData("an earlier fee is mined meanwhile")]
        [InlineData("an earlier fee is in the tip and still in the pool")]
        [InlineData("cancelled")]
        [InlineData("cancelled while its fee waits")]
        public async Task ACreationAWalletLeads_PaysNoSecondFee_AndNoneOnceCancelled(string how)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var (priorPoll, priorTip) = (DkgPriorityFee.PollMilliseconds, Globals.LastBlock);
            DkgPriorityFee.PollMilliseconds = 10;
            var key = NewKey();
            // The one whose fee was mined validates, and holds what a validator must and no more: another fee could not be paid.
            var validating = how == "an earlier fee is mined meanwhile";
            var held = validating ? ValidatorService.ValidatorRequiredAmount() : 10M;
            Holds(key.Address, held);
            AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = held, IsValidating = validating });
            var cancelled = how.StartsWith("cancelled");
            var inThePool = how is "an earlier fee waits" or "an earlier fee is in the tip and still in the pool" or "cancelled while its fee waits";
            var earlier = DkgPriorityFee.Template(key.Address);
            earlier.Timestamp -= 60;
            earlier.Build();
            earlier.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(earlier.Hash, key.Key, key.Pub);
            if (inThePool) TransactionData.GetPool().InsertSafe(earlier);
            List<Transaction> Waiting() => TransactionData.GetPool().Find(t => t.FromAddress == key.Address).ToList();
            void Mine(List<Transaction> transactions)
            {
                var next = new Block { Height = Globals.LastBlock.Height + 1, Hash = $"b-{Globals.LastBlock.Height + 1}-{key.Address}", PrevHash = Globals.LastBlock.Hash, Transactions = transactions };
                BlockchainData.GetBlocks().InsertSafe(next);
                Globals.LastBlock = next;
            }

            var ceremonies = (System.Collections.Concurrent.ConcurrentDictionary<string, MPCCeremonyState>)typeof(VerifiedXCore.Bitcoin.Controllers.VBTCController)
                .GetField("_ceremonies", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var state = new MPCCeremonyState { CeremonyId = "c-" + key.Address, OwnerAddress = key.Address, Status = CeremonyStatus.Round1InProgress, InitiatedTimestamp = TimeUtil.GetTime() };
            ceremonies[state.CeremonyId] = state;

            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = async (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                if (++attempts > 1)
                {
                    attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                    return attempt;
                }
                if (how is "an earlier fee is mined meanwhile" or "an earlier fee is in the tip and still in the pool") Mine(new List<Transaction> { earlier });
                if (how == "cancelled") await new VerifiedXCore.Bitcoin.Controllers.VBTCController().CancelCeremony(state.CeremonyId, key.Address);
                foreach (var p in participants.Take(6)) attempt.Failed[p.ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                attempt.Error = "places full";
                return attempt;
            };
            try
            {
                var ceremony = FrostMPCService.CoordinateDKGCeremony(state.CeremonyId, key.Address, validators, 51,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    stillWanted: () => VerifiedXCore.Bitcoin.Controllers.VBTCController.StillHeld(state.CeremonyId, state));
                for (var i = 0; i < 100 && !ceremony.IsCompleted; i++) await Task.Delay(10);
                if (how == "cancelled while its fee waits") await new VerifiedXCore.Bitcoin.Controllers.VBTCController().CancelCeremony(state.CeremonyId, key.Address);
                if (how != "an earlier fee is in the tip and still in the pool") Mine(Waiting());             // whatever waits by now is mined
                for (var i = 0; i < DkgPriorityFee.MinedWithinBlocks; i++) Mine(new List<Transaction>());      // and nothing is waited for past that
                var run = await ceremony;
                Assert.Equal(cancelled ? 1 : 2, attempts);

                Assert.Equal(cancelled ? 0 : 20, run.Result?.ParticipantAddresses.Count ?? 0);
                Assert.Equal(inThePool ? new[] { earlier.Hash } : Array.Empty<string>(), Waiting().Select(t => t.Hash));
                Assert.Equal(held, AccountData.GetSingleAccount(key.Address)!.Balance);                       // nothing sent from here
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                ceremonies.TryRemove(state.CeremonyId, out _);
                (DkgPriorityFee.PollMilliseconds, Globals.LastBlock) = (priorPoll, priorTip);
                BlockchainData.GetBlocks().DeleteManySafe(b => b.Hash.EndsWith("-" + key.Address));
            }
        }

        /// <summary>A web wallet that signed one session only: a refusal for want of the fee on that, the last, attempt is not paid for (no attempt is left to use it).</summary>
        [Fact]
        public async Task TheCoordinator_DoesNotPayTheFee_OnTheLastAttempt()
        {
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var sent = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "places full" };
                // More than the floor can spare, so only the last-attempt rule keeps the fee.
                foreach (var p in participants.Take(6)) attempt.Failed[p.ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                return Task.FromResult(attempt);
            };
            try
            {
                var auths = new List<PreSignedLeaderAuth> { new() { SessionId = Guid.NewGuid().ToString(), StartSignature = "s", StartTimestamp = 1 } };
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51, preSignedAuths: auths,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: () => { sent++; return Task.FromResult(true); });
                Assert.Null(run.Result);
                Assert.Equal(0, sent);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>The held fee lapses once the owner's account has used its nonce: it is not sent, and nothing reaches the pool.</summary>
        [Fact]
        public async Task AHeldFee_IsNotSent_OnceTheOwnersNonceMovedOn()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            var tx = DkgPriorityFee.Template(owner.Address);
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            var account = StateData.GetSpecificAccountStateTrei(owner.Address)!;
            account.Nonce = tx.Nonce + 1;                                                  // the owner sent something else
            StateData.GetAccountStateTrei().UpdateSafe(account);
            Assert.False(await DkgPriorityFee.SendAndWaitAsync(tx));
            Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash));
        }

        /// <summary>A fee an outside signer wrote with the high form of s is the same signature: put in the node's form, it passes as the raw route takes it.</summary>
        [Fact]
        public async Task AFeeSignedWithTheHighFormOfS_IsTakenInTheNodesForm()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            var tx = DkgPriorityFee.Template(owner.Address);
            var low = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            var halves = low.Split('.');
            var sig = VerifiedXCore.EllipticCurve.Signature.fromBase64(halves[0]);
            tx.Signature = new VerifiedXCore.EllipticCurve.Signature(sig.r, VerifiedXCore.EllipticCurve.Curves.secp256k1.N - sig.s).toBase64() + "." + halves[1];
            Assert.False(SignatureSpelling.HasLowS(tx.Signature));
            DkgPriorityFee.Normalize(tx);
            Assert.True(SignatureSpelling.HasLowS(tx.Signature));
            Assert.Null(DkgPriorityFee.Refusal(tx, owner.Address));
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            Assert.True(ok, why);
        }

        /// <summary>The coordinator waits for the fee it sent to be in a block, not for the owner's fees as a whole: fees paid before counted already.</summary>
        [Fact]
        public async Task TheWait_IsForTheSentFeeItself_InABlock()
        {
            var priorPoll = DkgPriorityFee.PollMilliseconds;
            var priorTip = Globals.LastBlock;
            DkgPriorityFee.PollMilliseconds = 10;
            try
            {
                var from = (Globals.LastBlock?.Height ?? 0) + 1_000;
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = from + 2, Hash = "b-fee", PrevHash = "b-prev", Transactions = new List<Transaction> { new() { Hash = "fee-hash" } } });
                Globals.LastBlock = new Block { Height = from + DkgPriorityFee.MinedWithinBlocks };
                Assert.True(await DkgPriorityFee.WaitUntilMinedAsync("fee-hash", from));
                Assert.False(await DkgPriorityFee.WaitUntilMinedAsync("another-hash", from));

                // A height looked at without the fee, then replaced by a branch that holds it there: still found.
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = from + 3, Hash = "b-old", PrevHash = "b-fee", Transactions = new List<Transaction>() });
                Globals.LastBlock = new Block { Height = from + 3 };
                var waiting = DkgPriorityFee.WaitUntilMinedAsync("branch-fee", from + 2);   // looks at from + 3: no fee
                await Task.Delay(50);
                BlockchainData.GetBlocks().DeleteManySafe(b => b.Height == from + 3);
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = from + 3, Hash = "b-new", PrevHash = "b-fee", Transactions = new List<Transaction> { new() { Hash = "branch-fee" } } });
                Globals.LastBlock = new Block { Height = from + 2 + DkgPriorityFee.MinedWithinBlocks };   // the window ends: it is looked at once more
                Assert.True(await waiting);
            }
            finally { DkgPriorityFee.PollMilliseconds = priorPoll; Globals.LastBlock = priorTip; }
        }
    }
}
