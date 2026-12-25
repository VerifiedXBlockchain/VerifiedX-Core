using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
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
            Assert.StartsWith(DkgPriorityFee.Marker, FrostSessionStorage.DkgFullRoomRefusal(sessions, now, "xOwner", Spent, Of).Why);
            // At it: a place held below the floor is given up first.
            tickets["xOwner"] = 1M;
            Assert.Contains(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent), squatted);

            // A leader holding a place here already needs the fee for each place it would hold.
            Open("xOwner");
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent));
            Assert.Contains("2 VFX for this one", FrostSessionStorage.DkgFullRoomRefusal(sessions, now, "xOwner", Spent, Of).Why);
            tickets["xOwner"] = 2M;
            Assert.Contains(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent), squatted);

            // Above the floor: by fees for each place, then by holdings for each place.
            tickets["xSquatter"] = 4M;                                                          // 1 for each of its four places
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xOwner", Of, Spent));             // 1 each; it holds 0.5 a place against 2.5
            // It paid: no fee is asked for, and it is told the one that wins a place.
            var (why, wins) = FrostSessionStorage.DkgFullRoomRefusal(sessions, now, "xOwner", Spent, Of);
            Assert.StartsWith(FrostSessionStorage.DkgRoomFullReason, why);
            Assert.DoesNotContain(DkgPriorityFee.Marker, why);
            Assert.Equal(2.01M, wins);
            Assert.Contains("2.01 VFX in fees over the last 50 blocks would win one (2 VFX paid)", why);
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
        /// The chain as the fee meets it, on a network where a transaction's fee must be below 1 VFX: a block holds what the producer's pass
        /// over the pool takes, it is the tip before its transactions are applied to the payer's account, and they leave the pool last.
        /// </summary>
        private sealed class Miner : IDisposable
        {
            private readonly string _payer;
            private readonly (Block Tip, long Rule, int Poll) _prior = (Globals.LastBlock, Globals.FeeBelowOneVfxHeight, DkgPriorityFee.PollMilliseconds);
            private readonly long _begin = Globals.LastBlock.Height;
            private int _branch;
            private readonly SemaphoreSlim _one = new(1, 1);                                    // blocks come and go one at a time, whoever asks
            public readonly List<Transaction> Mined = new();
            /// <summary>What happens once a block's transaction is applied.</summary>
            public Action<Transaction>? Then;
            /// <summary>Called after each block, once <see cref="Until{T}"/> mined it.</summary>
            public Action? OnTip;
            /// <summary>Blocks come while nothing waits to be mined, too.</summary>
            public bool Steadily;
            /// <summary>The blocks a waiting transaction is left out of, before one takes it.</summary>
            public int LeftOutOf;

            public Miner(string payer)
            {
                _payer = payer;
                Globals.FeeBelowOneVfxHeight = 0;
                DkgPriorityFee.PollMilliseconds = 5;
                FrostSessionStorage.ForgetTicketFees();
            }

            public decimal Paid => Mined.Sum(t => t.Fee);
            public List<Transaction> Waiting() => TransactionData.GetPool().Find(t => t.FromAddress == _payer).Where(t => Mined.All(m => m.Hash != t.Hash)).ToList();

            public async Task Mine(bool leaveThePool = true, params Transaction[] transactions)
            {
                await _one.WaitAsync();
                try { await MineOne(leaveThePool, transactions); }
                finally { _one.Release(); }
            }

            private async Task MineOne(bool leaveThePool, Transaction[] transactions)
            {
                var next = new Block { Height = Globals.LastBlock.Height + 1, Hash = $"b-{Globals.LastBlock.Height + 1}-{_branch}-{_payer}", PrevHash = Globals.LastBlock.Hash, Transactions = transactions.ToList() };
                // What a validator of the block checks of a sender's plain transfers (BlockValidatorService.ValidateBlock): each, and what they take together.
                var (debits, nonces) = (new SameBlockDebitGuard.State { BlockHeight = next.Height }, new Dictionary<string, long>());
                foreach (var tx in transactions)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, processedNonces: nonces, skipPrivatePlonkProofVerification: true, blockHeight: next.Height);
                    Assert.True(ok, why);
                    (ok, why) = SameBlockDebitGuard.TryRegister(tx, debits);
                    Assert.True(ok, why);
                }
                BlockchainData.GetBlocks().InsertSafe(next);
                Mined.AddRange(transactions);
                foreach (var tx in transactions) Globals.MemBlocks[tx.Hash] = next.Height;
                Globals.LastBlock = next;
                await Task.Delay(30);
                foreach (var tx in transactions)
                {
                    Assert.True(tx.Fee < 1M, $"no block takes a fee of {tx.Fee}");
                    var account = StateData.GetSpecificAccountStateTrei(_payer)!;
                    (account.Nonce, account.Balance) = (account.Nonce + 1, account.Balance - tx.Fee);
                    StateData.GetAccountStateTrei().UpdateSafe(account);
                    Then?.Invoke(tx);
                    if (leaveThePool) TransactionData.GetPool().DeleteManySafe(t => t.Hash == tx.Hash);
                }
            }

            /// <summary>
            /// The node moves to a branch without the last blocks, <paramref name="count"/> of them: as a rollback leaves it, what they did to the
            /// payer's account is undone, and their transactions are in no block and not in this node's pool. They are given back.
            /// </summary>
            public List<Transaction> Drop(int count)
            {
                _one.Wait();
                try { return DropLast(count); }
                finally { _one.Release(); }
            }

            private List<Transaction> DropLast(int count)
            {
                var dropped = new List<Transaction>();
                _branch++;
                for (; count > 0; count--)
                {
                    var last = BlockchainData.GetBlockByHeight(Globals.LastBlock.Height)!;
                    BlockchainData.GetBlocks().DeleteManySafe(b => b.Height == last.Height);
                    foreach (var tx in last.Transactions)
                    {
                        var account = StateData.GetSpecificAccountStateTrei(_payer)!;
                        (account.Nonce, account.Balance) = (account.Nonce - 1, account.Balance + tx.Fee);
                        StateData.GetAccountStateTrei().UpdateSafe(account);
                        Mined.RemoveAll(m => m.Hash == tx.Hash);
                        dropped.Add(tx);
                    }
                    Globals.LastBlock = BlockchainData.GetBlockByHeight(last.Height - 1) ?? new Block { Height = last.Height - 1, Hash = last.PrevHash };
                }
                VerifiedXCore.Utilities.BlockRollbackUtility.PruneMemBlocksAbove(Globals.LastBlock.Height);
                return dropped;
            }

            /// <summary>Mines what the producer takes of the payer's until <paramref name="work"/> is done.</summary>
            public async Task<T> Until<T>(Task<T> work)
            {
                for (var end = DateTime.UtcNow.AddSeconds(60); !work.IsCompleted;)
                {
                    Assert.True(DateTime.UtcNow < end, "not done within a minute");
                    var taken = Waiting().Count == 0 ? new List<Transaction>() : (await TransactionData.ProcessTxPool()).Where(t => t.FromAddress == _payer && Mined.All(m => m.Hash != t.Hash)).ToList();
                    if (taken.Count > 0 && LeftOutOf == 0) await Mine(true, taken.ToArray());
                    else if (taken.Count > 0 || Steadily)
                    {
                        if (taken.Count > 0) LeftOutOf--;
                        await Mine();
                    }
                    else { await Task.Delay(5); continue; }
                    OnTip?.Invoke();
                }
                return await work;
            }

            public void Dispose()
            {
                (Globals.LastBlock, Globals.FeeBelowOneVfxHeight, DkgPriorityFee.PollMilliseconds) = _prior;
                BlockchainData.GetBlocks().DeleteManySafe(b => b.Height > _begin && b.Hash.EndsWith("-" + _payer));
                foreach (var tx in Mined) Globals.MemBlocks.TryRemove(tx.Hash, out _);
                TransactionData.GetPool().DeleteManySafe(t => t.FromAddress == _payer);
                FrostSessionStorage.ForgetTicketFees();
            }
        }

        private static Transaction Signed(Transaction tx, V owner)
        {
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            return tx;
        }

        private static List<Transaction> SignedFee(V owner, decimal? fee = null) => DkgPriorityFee.Templates(owner.Address, fee).Select(tx => Signed(tx, owner)).ToList();

        /// <summary>
        /// The fee an owner signs is plain transfers of nothing from its address to itself that pay the priority fee together, each a fee
        /// that a block takes (below 1 VFX): what the prepare route gives is that, signed it passes, and each is admitted as any
        /// transaction; changed, it is refused.
        /// </summary>
        [Fact]
        public async Task ThePriorityFeeTransactions_AreTheOwnersPlainFee_AndPassAsAnyTransaction()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address);                                         // a fee of 1 VFX or more is refused
            var fee = DkgPriorityFee.Templates(owner.Address);
            Assert.All(fee, tx => Assert.Equal((owner.Address, owner.Address, 0M, 0.5M), (tx.FromAddress, tx.ToAddress, tx.Amount, tx.Fee)));
            Assert.Equal(new[] { 0L, 1L }, fee.Select(tx => tx.Nonce));
            Assert.Equal("No priority fee transaction.", DkgPriorityFee.Refusal(null, owner.Address));
            Assert.Equal("No priority fee transaction.", DkgPriorityFee.Refusal(new Transaction[] { null! }, owner.Address));
            Assert.Contains("not signed", DkgPriorityFee.Refusal(fee, owner.Address));
            fee = SignedFee(owner);
            Assert.Null(DkgPriorityFee.Refusal(fee, owner.Address));
            foreach (var tx in fee)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, "VerifyTX: " + why);
            }

            string? Refused(Action<List<Transaction>> change)
            {
                var changed = DkgPriorityFee.Templates(owner.Address);
                change(changed);
                return DkgPriorityFee.Refusal(changed.Select(tx => Signed(tx, owner)).ToList(), owner.Address);
            }
            Assert.Null(Refused(_ => { }));
            Assert.Contains("at least", Refused(f => f[1].Fee = 0.4M));
            Assert.Contains("at least", Refused(f => f.RemoveAt(1)));
            Assert.Contains("below 1 VFX", Refused(f => f[0].Fee = 1M));                          // no block takes it
            Assert.Contains("to itself", Refused(f => f[1].ToAddress = NewKey().Address));
            Assert.Contains("transfer of nothing", Refused(f => f[1].Amount = 0.1M));
            Assert.Contains("one nonce after another", Refused(f => f[1].Nonce = 0));
            Assert.Contains("at most", Refused(f => { for (var i = 0; i < DkgPriorityFee.MostTransactions; i++) f.Add(f[0]); }));
            fee[0].Fee = 0.9M;                                                                 // its hash no longer its content's
            Assert.Contains("hash", DkgPriorityFee.Refusal(fee, owner.Address));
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
            var key = NewKey();
            var validating = owner == "validates on what it holds";
            var held = owner == "holds the fee only" ? 1M : validating ? ValidatorService.ValidatorRequiredAmount() + 1M : 10M;
            Holds(key.Address, held);
            if (owner != "another wallet's owner")
                AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = held, IsValidating = validating });
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            using var chain = new Miner(key.Address);
            var start = Globals.LastBlock.Height;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                if (chain.Paid < 1M)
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
                    .Select(_ => new PreSignedLeaderAuth { SessionId = Guid.NewGuid().ToString(), StartSignature = "s", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime() }).ToList();
                var run = await chain.Until(FrostMPCService.CoordinateDKGCeremony("c", key.Address, validators, 51, preSignedAuths: auths,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable"));

                Assert.Equal(paid ? 20 : 0, run.Result?.ParticipantAddresses.Count ?? 0);
                Assert.Empty(chain.Waiting());
                Assert.Equal(paid ? 1M : 0M, chain.Paid);
                if (!paid) return;
                Assert.Null(DkgPriorityFee.Refusal(chain.Mined.OrderBy(t => t.Nonce).ToList(), key.Address));
                Assert.Equal(1, Globals.LastBlock.Height - start);                             // one block takes all of it
                foreach (var part in chain.Mined)
                {
                    var shown = TransactionData.GetAll().FindOne(t => t.Hash == part.Hash);
                    Assert.Equal((-part.Fee, TransactionStatus.Pending), (shown?.Fee ?? 0M, shown?.TransactionStatus));  // so it is followed until mined, or given up
                }
                Assert.Equal(held - 1M, AccountData.GetSingleAccount(key.Address)!.Balance);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// The fee is paid once where the ceremony was begun again: a part of an earlier one still waiting to be mined is waited for and counts,
        /// as does what was mined since the ceremony began. A block's transactions leave the pool some time after it became the tip:
        /// a fee found there then is in that block. A ceremony its owner cancelled pays no more, and makes no further attempt: nor where it is
        /// cancelled while its fee is checked. A cancel that comes as the fee enters the mempool is answered once it has.
        /// </summary>
        [Theory]
        [InlineData("a part of an earlier fee waits", 0.5)]
        [InlineData("an earlier fee is mined meanwhile", 0)]
        [InlineData("an earlier fee is in the tip and still in the pool", 0)]
        [InlineData("cancelled", 0)]
        [InlineData("cancelled while a part of an earlier fee waits", 0)]
        [InlineData("cancelled while the fee is checked", 0)]
        [InlineData("cancelled as the fee enters the mempool", 1)]
        public async Task ACreationAWalletLeads_PaysNoSecondFee_AndNoneOnceCancelled(string how, decimal paidByThisWallet)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            // The one whose fee was mined validates, and holds what a validator must and no more: another fee could not be paid.
            var validating = how == "an earlier fee is mined meanwhile";
            var held = validating ? ValidatorService.ValidatorRequiredAmount() : 10M;
            Holds(key.Address, held);
            AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = held, IsValidating = validating });
            var cancelled = how.StartsWith("cancelled");
            var inTheTip = how == "an earlier fee is in the tip and still in the pool";
            var earlier = DkgPriorityFee.Templates(key.Address);
            foreach (var tx in earlier)
            {
                tx.Timestamp -= 60;
                tx.TransactionRating = TransactionRating.D;                                    // as it entered the pool; one without is taken into no block
                Signed(tx, key);
            }
            using var chain = new Miner(key.Address);
            if (how.EndsWith("a part of an earlier fee waits")) TransactionData.GetPool().InsertSafe(earlier[0]);
            if (inTheTip) foreach (var tx in earlier) TransactionData.GetPool().InsertSafe(tx);

            var ceremonies = (System.Collections.Concurrent.ConcurrentDictionary<string, MPCCeremonyState>)typeof(VerifiedXCore.Bitcoin.Controllers.VBTCController)
                .GetField("_ceremonies", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            var state = new MPCCeremonyState { CeremonyId = "c-" + key.Address, OwnerAddress = key.Address, Status = CeremonyStatus.Round1InProgress, InitiatedTimestamp = TimeUtil.GetTime() };
            ceremonies[state.CeremonyId] = state;
            void Cancel() => new VerifiedXCore.Bitcoin.Controllers.VBTCController().CancelCeremony(state.CeremonyId, key.Address).Wait();
            if (how == "cancelled while a part of an earlier fee waits") chain.Then = _ => Cancel();
            var (attempts, asked, answeredBeforeItEntered) = (0, 0, false);
            var cancelling = new System.Threading.Thread(Cancel);                              // another request's: a thread of its own
            bool StillWanted()
            {
                var held = VerifiedXCore.Bitcoin.Controllers.VBTCController.StillHeld(state.CeremonyId, state);
                if (attempts != 1) return held;
                // Asked as the next attempt begins, then before the fee is checked, and once more as it enters the mempool.
                asked++;
                if (asked == 2 && how == "cancelled while the fee is checked") Cancel();
                if (asked == 3 && how == "cancelled as the fee enters the mempool")
                {
                    cancelling.Start();
                    answeredBeforeItEntered = cancelling.Join(300);
                }
                return held;
            }

            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            FrostMPCService.AttemptRunnerForTests = async (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                if (++attempts > 1)
                {
                    attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                    return attempt;
                }
                if (how == "an earlier fee is mined meanwhile" || inTheTip) await chain.Mine(!inTheTip, earlier.ToArray());
                if (how == "cancelled") Cancel();
                foreach (var p in participants.Take(6)) attempt.Failed[p.ValidatorAddress] = FrostMPCService.PriorityFeeNeededFailure;
                attempt.Error = "places full";
                return attempt;
            };
            try
            {
                var run = await chain.Until(FrostMPCService.CoordinateDKGCeremony(state.CeremonyId, key.Address, validators, 51,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    stillWanted: StillWanted));
                if (how == "cancelled as the fee enters the mempool") Assert.True(cancelling.Join(30_000));
                Assert.False(answeredBeforeItEntered);
                Assert.Equal(cancelled ? 1 : 2, attempts);

                Assert.Equal(cancelled ? 0 : 20, run.Result?.ParticipantAddresses.Count ?? 0);
                Assert.Null(run.PriorityFeeThatWins);
                Assert.Empty(chain.Waiting());
                Assert.Equal(how == "cancelled while a part of an earlier fee waits" ? 0.5M : cancelled ? paidByThisWallet : 1M, chain.Paid); // the earlier one's parts and this wallet's
                Assert.Equal(held - paidByThisWallet, AccountData.GetSingleAccount(key.Address)!.Balance);
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                ceremonies.TryRemove(state.CeremonyId, out _);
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
            var fee = SignedFee(owner);
            var account = StateData.GetSpecificAccountStateTrei(owner.Address)!;
            account.Nonce = fee[^1].Nonce + 1;                                              // the owner sent something else
            StateData.GetAccountStateTrei().UpdateSafe(account);
            Assert.False(await DkgPriorityFee.SendAndWaitAsync(fee));
            Assert.Empty(TransactionData.GetPool().Find(t => t.FromAddress == owner.Address));
        }

        /// <summary>
        /// A stop of the node that comes as the fee enters the pool waits until the owner's wallet shows it as well. One that is to be
        /// sent after that is not sent at all.
        /// </summary>
        [Fact]
        public async Task AFeeBeingSentAsTheNodeStops_IsInThePoolAndInTheWallet_AndALaterOneIsNotSent()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var (owner, late) = (NewKey(), NewKey());
            Holds(owner.Address, 10M);
            Holds(late.Address, 10M);
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x"), Balance = 10M });
            var (priorTimers, priorQuiet) = (Globals.StopAllTimers, NodeShutdown.QuietAfterSends);
            NodeShutdown.ResetForTests();
            NodeShutdown.QuietAfterSends = TimeSpan.FromMilliseconds(50);
            var files = "";
            using var chain = new Miner(owner.Address);
            try
            {
                Task<bool>? stop = null;
                var asked = 0;
                bool Refused()
                {
                    using (ExecutionContext.SuppressFlow())
                        return Task.Run(() =>
                        {
                            try { NodeShutdown.BeginSend().Dispose(); return false; }
                            catch (InvalidOperationException) { return true; }
                        }).GetAwaiter().GetResult();
                }
                var fee = SignedFee(owner);
                var sending = Task.Run(() => DkgPriorityFee.SendAndWaitAsync(fee, stillWanted: () =>
                {
                    if (++asked < 2) return true;                                        // the second time is on the way into the pool
                    stop = NodeShutdown.CloseAsync("test");
                    Assert.True(SpinWait.SpinUntil(Refused, 20_000));
                    return true;
                }));
                Assert.True(SpinWait.SpinUntil(() => stop != null || sending.IsCompleted, 30_000));
                Assert.True(await stop!);
                files = NodeShutdownTests.CopyOfTheFiles();
                var hashes = fee.Select(t => t.Hash).OrderBy(h => h).ToList();
                List<string> In(string file, string collection) => NodeShutdownTests.FromFiles(files, file, db =>
                    db.GetCollection(collection).FindAll().Select(d => d["Hash"].AsString).Where(hashes.Contains).OrderBy(h => h).ToList());
                Assert.Equal(hashes, In(DbContext.RSRV_DB_MEMPOOL, DbContext.RSRV_TRANSACTION_POOL));
                Assert.Equal(hashes, In(DbContext.RSRV_DB_WALLET_NAME, DbContext.RSRV_TRANSACTIONS));

                Assert.False(await DkgPriorityFee.SendAndWaitAsync(SignedFee(late)).WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.Empty(TransactionData.GetPool().Find(t => t.FromAddress == late.Address));
                Assert.True(await chain.Until(sending));
            }
            finally
            {
                NodeShutdown.ResetForTests();
                NodeShutdown.QuietAfterSends = priorQuiet;
                Globals.StopAllTimers = priorTimers;
                TransactionData.GetPool().DeleteManySafe(t => t.FromAddress == late.Address);
                AccountData.GetAccounts().DeleteManySafe(a => a.Address == owner.Address);
                try { if (files != "") System.IO.Directory.Delete(files, true); } catch { }
            }
        }

        /// <summary>A fee an outside signer wrote with the high form of s is the same signature: put in the node's form, it passes as the raw route takes it.</summary>
        [Fact]
        public async Task AFeeSignedWithTheHighFormOfS_IsTakenInTheNodesForm()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            var fee = SignedFee(owner);
            var tx = fee[1];
            var low = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            var halves = low.Split('.');
            var sig = VerifiedXCore.EllipticCurve.Signature.fromBase64(halves[0]);
            tx.Signature = new VerifiedXCore.EllipticCurve.Signature(sig.r, VerifiedXCore.EllipticCurve.Curves.secp256k1.N - sig.s).toBase64() + "." + halves[1];
            Assert.False(SignatureSpelling.HasLowS(tx.Signature));
            DkgPriorityFee.Normalize(tx);
            Assert.True(SignatureSpelling.HasLowS(tx.Signature));
            Assert.Null(DkgPriorityFee.Refusal(fee, owner.Address));
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            Assert.True(ok, why);
        }

        /// <summary>
        /// The owner sends something small as the creation begins. Its fee is not taken off the priority fee this wallet pays later: the first to count no
        /// more, it left that less than the price of a place. The creation waits for a place at a validator for as long as the fee counts.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(38)]
        [InlineData(45)]
        public async Task ASmallFeeBeforeThePriorityFee_DoesNotEndTheWaitForAPlace(int blocksBefore)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            Holds(key.Address, 10M);
            AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = 10M });
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var small = DkgPriorityFee.Templates(key.Address, null)[0];
            (small.Fee, small.ToAddress, small.Amount, small.TransactionRating) = (0.0001M, NewKey().Address, 0.1M, VerifiedXCore.Models.TransactionRating.A);
            Signed(small, key);
            using var chain = new Miner(key.Address);
            var (prior, waited, attempts) = (FrostMPCService.WaitBetweenAttempts, 0.0, 0);
            FrostMPCService.WaitBetweenAttempts = async time => { waited += time.TotalSeconds; if ((int)waited % 12 == 0) await chain.Mine(); };
            FrostMPCService.BlocksPassForTests = async blocks => { for (; blocks > 0; blocks--) await chain.Mine(); };    // the other wait: not counted here
            FrostMPCService.AttemptRunnerForTests = async (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                if (++attempts == 1)
                {
                    await chain.Mine(true, small);
                    for (var i = 1; i < blocksBefore; i++) await chain.Mine();
                    foreach (var address in here.Take(6)) { attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add(address); }
                    return attempt;
                }
                attempt.KeepPlaces.UnionWith(here);
                if (waited < 100) { attempt.Failed["xV00"] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add("xV00"); attempt.AtItsMost.Add("xV00"); }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return attempt;
            };
            try
            {
                var run = await chain.Until(FrostMPCService.CoordinateDKGCeremony("c", key.Address, validators, 51, participantShortfall: n => n >= 20 ? null : $"Only {n} validator(s)"));
                Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts and {waited:0} s");
                Assert.Equal(1.0001M, chain.Paid);
            }
            finally { (FrostMPCService.AttemptRunnerForTests, FrostMPCService.WaitBetweenAttempts, FrostMPCService.BlocksPassForTests) = (null, prior, null); }
        }

        /// <summary>
        /// The fees of the owner's other transactions are no part of the priority fee, which is paid in full beside them, by this wallet or with what the owner signed
        /// beforehand: they count no more some blocks before it does, and it wins a place in every block it counts in all the same. A priority fee
        /// that the owner paid before is part of it: only what is missing is paid.
        /// </summary>
        [Theory]
        [InlineData(null, 1, 0, false)]
        [InlineData(null, 1, 0, true)]
        [InlineData(null, 38, 0, false)]
        [InlineData(null, 38, 0, true)]
        [InlineData(null, 5, 0.4, false)]
        [InlineData(null, 5, 0.4, true)]
        [InlineData(1.5, 5, 0, false)]
        [InlineData(1.5, 5, 0, true)]
        [InlineData(1.5, 5, 0.4, false)]
        [InlineData(1.5, 5, 0.4, true)]
        public async Task TheOwnersOtherFees_AreNoPartOfThePriorityFee(double? chosen, int blocksBefore, double paidBefore, bool webWallet)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var (key, fee) = (NewKey(), (decimal?)chosen);
            Holds(key.Address, 10M);
            AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = 10M });
            using var chain = new Miner(key.Address);
            var begunAt = Globals.LastBlock.Height;
            Transaction Pays(decimal amount, string to, decimal pays)
            {
                var tx = DkgPriorityFee.Templates(key.Address, null)[0];
                (tx.Fee, tx.ToAddress, tx.Amount, tx.TransactionRating) = (pays, to, amount, VerifiedXCore.Models.TransactionRating.A);
                return Signed(tx, key);
            }
            await chain.Mine(true, Pays(0.1M, NewKey().Address, 0.0003M));
            if (paidBefore > 0) await chain.Mine(true, Pays(0M, key.Address, (decimal)paidBefore));
            for (var i = 1; i < blocksBefore; i++) await chain.Mine();
            Assert.True(await chain.Until(webWallet ? DkgPriorityFee.SendAndWaitAsync(SignedFee(key, fee), begunAt) : DkgPriorityFee.PayFromThisWalletAsync(key.Address, begunAt, fee)));
            // A web wallet signs the usual fee in two halves, and both are needed for the 0.6 VFX that are missing. It signed no more than that.
            Assert.Equal((fee ?? 1M) + (webWallet && fee == null ? (decimal)paidBefore : 0M), chain.Mined.Where(tx => tx.ToAddress == key.Address).Sum(tx => tx.Fee));
            if (paidBefore > 0) return;
            for (var i = 1; i < FrostSessionStorage.DkgTicketBlocks; i++)
            {
                Assert.True(FrostSessionStorage.LeaderTicketNow(key.Address) >= (fee ?? 1M), $"{FrostSessionStorage.LeaderTicketNow(key.Address)} counts {i} blocks after the fee");
                await chain.Mine();
            }
        }

        /// <summary>
        /// A creation of 20 validators, all needed, that waits for a place at xV00: there this network has as many as it may until <paramref name="freeAfter"/>
        /// seconds after the fee. A block comes every twelve seconds. Without signed starts the owner's key is in this wallet, and with
        /// <paramref name="halfPaidBefore"/> half a priority fee of its was mined so many blocks before, since the creation began. Gives how the creation
        /// ended, and for each start after the fee the blocks since it and what the owner's fees come to one block later.
        /// </summary>
        private static async Task<(FrostMPCService.FrostDkgRun Run, List<(long Blocks, decimal Counts)> Starts)> WaitsForAPlace(Miner chain, V key, int freeAfter, int? signedStarts, decimal? chosen, int halfPaidBefore = 0)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), Balance = 10M });
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var (prior, seconds, paidAt, starts) = (FrostMPCService.WaitBetweenAttempts, 0.0, (long?)null, new List<(long, decimal)>());
            async Task Pass(double time) { var blocks = (int)(seconds / 12); seconds += time; for (; blocks < (int)(seconds / 12); blocks++) await chain.Mine(); }
            FrostMPCService.WaitBetweenAttempts = time => Pass(time.TotalSeconds);
            FrostMPCService.BlocksPassForTests = blocks => Pass(12 * blocks);
            FrostMPCService.AttemptRunnerForTests = async (uid, _, participants, _, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                if (paidAt == null)
                {
                    var half = DkgPriorityFee.Templates(key.Address, null)[0];
                    half.TransactionRating = VerifiedXCore.Models.TransactionRating.A;
                    for (var i = 0; i < halfPaidBefore; i++) await chain.Mine(true, i == 0 ? new[] { Signed(half, key) } : Array.Empty<Transaction>());
                    foreach (var address in here.Take(6)) { attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add(address); attempt.FeeThatWins[address] = chosen ?? 1M; }
                    return attempt;
                }
                starts.Add((Globals.LastBlock.Height - paidAt.Value, FrostSessionStorage.LeaderTicketAhead(key.Address, 1)));
                attempt.KeepPlaces.UnionWith(here);
                await Pass(5);
                if (seconds < freeAfter) { attempt.Failed["xV00"] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add("xV00"); attempt.AtItsMost.Add("xV00"); }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return attempt;
            };
            try
            {
                var (fee, begunAt, coordinator) = (SignedFee(key, chosen), Globals.LastBlock.Height, FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString()));
                var auths = signedStarts is not { } count ? null : Enumerable.Range(0, count).Select(i => new PreSignedLeaderAuth { SessionId = "s" + i, StartSignature = "x", StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = coordinator }).ToList();
                var run = await chain.Until(FrostMPCService.CoordinateDKGCeremony("c", key.Address, validators, 51, participantShortfall: n => n >= 20 ? null : $"Only {n} validator(s)", priorityFee: chosen,
                    preSignedAuths: auths, payPriorityFee: async () => { var paid = await (auths == null ? DkgPriorityFee.PayFromThisWalletAsync(key.Address, begunAt, chosen) : DkgPriorityFee.SendAndWaitAsync(fee, begunAt)); paidAt = Globals.LastBlock.Height; return paid; }));
                return (run, starts);
            }
            finally { (FrostMPCService.AttemptRunnerForTests, FrostMPCService.WaitBetweenAttempts, FrostMPCService.BlocksPassForTests) = (null, prior, null); }
        }

        /// <summary>
        /// The owner was outbid with 1 VFX and begins again with 1.5: what it paid is not paid again, so 0.5 is sent, and counts alone once the
        /// earlier fee does no more. The creation waits on for a place all the same, for as long as that counts.
        /// </summary>
        [Theory]
        [InlineData(30, 6, 300)]
        [InlineData(38, 6, 200)]
        [InlineData(38, 20, 300)]
        public async Task AChosenFeePaidInPart_KeepsTheWaitForAPlaceGoing(int blocksBefore, int signedStarts, int freeAfter)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            Holds(key.Address, 10M);
            using var chain = new Miner(key.Address);
            await chain.Mine(true, SignedFee(key).ToArray());
            for (var i = 1; i < blocksBefore; i++) await chain.Mine();
            var (run, starts) = await WaitsForAPlace(chain, key, freeAfter, signedStarts, 1.5M);
            Assert.True(run.Result != null, $"{run.Error} Starts: {string.Join(" ", starts)}");
            Assert.Equal(1.5M, chain.Paid);
            Assert.Equal(0.5M, starts[^1].Counts);
        }

        /// <summary>The same with the usual fee, half of which the owner paid since the creation began: the other half is sent, and counts alone in the end.</summary>
        [Theory]
        [InlineData(35, 500)]
        [InlineData(38, 550)]
        public async Task TheUsualFeePaidInPart_KeepsTheWaitForAPlaceGoing(int halfPaidBefore, int freeAfter)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            Holds(key.Address, 10M);
            using var chain = new Miner(key.Address);
            var (run, starts) = await WaitsForAPlace(chain, key, freeAfter, null, null, halfPaidBefore);
            Assert.True(run.Result != null, $"{run.Error} Starts: {string.Join(" ", starts)}");
            Assert.Equal(1M, chain.Paid);
            Assert.Equal(0.5M, starts[^1].Counts);
        }

        /// <summary>
        /// No place comes free there: the creation waits for one nearly as long as validators count the fee, and its last start is sent while they do, also
        /// those a block ahead of this node.
        /// </summary>
        [Fact]
        public async Task AWaitForAPlace_EndsBeforeTheFeeCountsNoMore()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var key = NewKey();
            Holds(key.Address, 10M);
            using var chain = new Miner(key.Address);
            var (run, starts) = await WaitsForAPlace(chain, key, int.MaxValue, 6, null);
            Assert.Null(run.Result);
            Assert.True(starts.All(start => start.Counts >= 1M), $"sent as the fee counted no more: {string.Join(" ", starts)}");
            Assert.InRange(starts[^1].Blocks, FrostSessionStorage.DkgTicketBlocks - 4, FrostSessionStorage.DkgTicketBlocks - 2);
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
