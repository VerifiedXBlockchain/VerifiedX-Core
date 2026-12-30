using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A creation is run as paid only while its fee counts with the validators: one that is too old, or whose block a branch left out,
    /// counts nowhere, and the creation that relied on it was refused by every full validator and ended.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        /// <summary>
        /// Six of the twenty validators have every place taken, and give one for the fee, as they count it from the blocks; fifteen are needed.
        /// <paramref name="starts"/> is told of each attempt as it begins, with its number. None begins with fewer than are <paramref name="needed"/> then.
        /// </summary>
        private static Task<FrostMPCService.FrostDkgRun> CreationThatNeedsTheFee(V owner, Func<int, Task>? starts = null, IReadOnlyList<Transaction>? signed = null, Func<bool>? stillWanted = null,
            int? signedAttempts = null, Func<bool>? hasRoom = null, Action? progress = null, decimal? chosen = null, Func<int>? needed = null, long? signedAt = null)
        {
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var full = validators.Take(6).Select(v => v.ValidatorAddress).ToHashSet();
            var attempts = 0;
            needed ??= () => 15;
            FrostMPCService.AttemptRunnerForTests = async (uid, _, participants, _, _) =>
            {
                Assert.InRange(participants.Count, needed(), 20);
                if (starts != null) await starts(++attempts);
                var attempt = new FrostMPCService.DkgAttempt { Error = "places full" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                if (FrostSessionStorage.LeaderTicketNow(owner.Address) >= FrostSessionStorage.DkgPriorityFeePerPlace)
                {
                    if (hasRoom?.Invoke() == false) foreach (var a in here.Where(full.Contains)) { attempt.Failed[a] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(a); }
                }
                else
                    foreach (var a in here.Where(full.Contains)) (attempt.Failed[a], attempt.FeeThatWins[a]) = (FrostMPCService.PriorityFeeNeededFailure, FrostSessionStorage.DkgPriorityFeePerPlace);
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = here };
                return attempt;
            };
            var begunAt = Globals.LastBlock.Height;
            var coordinator = signedAttempts == null ? null : FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
            return FrostMPCService.CoordinateDKGCeremony("c", owner.Address, validators, 51, participantShortfall: n => n >= needed() ? null : $"Only {n} validator(s) are reachable",
                progressCallback: progress == null ? null : (_, _) => progress(),
                preSignedAuths: signedAttempts is { } count ? Enumerable.Range(0, count).Select(i => new PreSignedLeaderAuth { SessionId = "s" + i, StartSignature = "x", StartTimestamp = signedAt ?? VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = coordinator }).ToList() : null,
                payPriorityFee: signed == null ? null : () => DkgPriorityFee.SendAndWaitAsync(signed, begunAt, stillWanted), stillWanted: stillWanted, priorityFee: chosen);
        }

        private static void InThisWallet(V owner, decimal held) =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x"), Balance = held });

        public enum DroppedFee { IsInNoPool, WaitsInThePool, IsMinedAgainSomeBlocksLater, WasMinedWithAnEmptyBlockAfterIt, IsMinedInPartInALaterBlock }

        /// <summary>
        /// The chain drops the block with the fee once the creation goes on with it. No validator counts the fee then, and nobody puts the
        /// transactions of a dropped block back into this node's pool. The creation sends the same ones again and waits until they are mined:
        /// it completes, and the owner has paid once.
        /// </summary>
        [Theory]
        [InlineData(DroppedFee.IsInNoPool, false)]
        [InlineData(DroppedFee.IsInNoPool, true)]
        [InlineData(DroppedFee.WaitsInThePool, false)]
        [InlineData(DroppedFee.IsMinedAgainSomeBlocksLater, false)]
        [InlineData(DroppedFee.IsMinedAgainSomeBlocksLater, true)]
        [InlineData(DroppedFee.WasMinedWithAnEmptyBlockAfterIt, false)]
        [InlineData(DroppedFee.IsMinedInPartInALaterBlock, false)]
        [InlineData(DroppedFee.IsMinedInPartInALaterBlock, true)]
        public async Task AFeeWhoseBlockIsDropped_IsMinedAgain_AndTheCreationCompletes(DroppedFee after, bool signedBefore)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            if (!signedBefore) InThisWallet(owner, 10M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            var (paid, attempts) = (new List<Transaction>(), 0);
            try
            {
                var run = await chain.Until(CreationThatNeedsTheFee(owner, async attempt =>
                {
                    attempts = attempt;
                    if (attempt != 2) return;                                                   // the first with the fee
                    Assert.Equal(1M, chain.Paid);
                    if (after == DroppedFee.WasMinedWithAnEmptyBlockAfterIt) await chain.Mine();
                    paid = await chain.DropThroughFee();
                    if (after == DroppedFee.WaitsInThePool) foreach (var tx in paid) TransactionData.GetPool().InsertSafe(tx);
                    if (after == DroppedFee.IsMinedAgainSomeBlocksLater) chain.LeftOutOf = 7;
                    if (after != DroppedFee.IsMinedInPartInALaterBlock) return;
                    await chain.Mine();
                    await chain.Mine(true, paid.OrderBy(tx => tx.Nonce).First());               // the branch has the first of the two, another node knew it
                }, signedBefore ? SignedFee(owner) : null));

                Assert.True(run.Result != null, run.Error);
                Assert.Equal(paid.Select(tx => tx.Hash).OrderBy(h => h), chain.Mined.Select(tx => tx.Hash).OrderBy(h => h));  // the same, and no other
                Assert.Equal(1M, chain.Paid);
                Assert.Empty(chain.Waiting());
                Assert.InRange(attempts, 3, 5);                                                 // it waits for the fee, and does not use its attempts up
                if (!signedBefore) Assert.Equal(9M, AccountData.GetSingleAccount(owner.Address)!.Balance);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// One more validator is needed by the time the fee is mined, or mined again as the chain dropped its block. The floor goes by the tip: those that
        /// take part are chosen again then. A key of too few is refused in the end, with the fee spent.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhereMoreAreNeededOnceTheFeeIsMined_TheyComeBackBeforeTheNextStart(bool dropped)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            var (sitOut, hasDropped) = (Enumerable.Range(15, 5).Select(i => $"xV{i}").ToList(), false);
            foreach (var address in sitOut) FrostMPCService.RecentDkgFailures[address] = (long.MaxValue, "did not finish the key ceremony");
            try
            {
                var run = await chain.Until(CreationThatNeedsTheFee(owner, attempt =>
                {
                    if (attempt != 2 || !dropped) return Task.CompletedTask;
                    while (chain.Mined.Count > 0) chain.Drop(1);
                    hasDropped = true;
                    return Task.CompletedTask;
                }, SignedFee(owner), needed: () => chain.Paid >= 1M && hasDropped == dropped ? 16 : 15));
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((1M, dropped ? 3 : 2), (chain.Paid, run.Attempts));
                Assert.InRange(run.Result!.ParticipantAddresses.Count, 16, 20);
            }
            finally
            {
                FrostMPCService.AttemptRunnerForTests = null;
                foreach (var address in sitOut) FrostMPCService.RecentDkgFailures.TryRemove(address, out _);
            }
        }

        /// <summary>
        /// A rollback gives the owner's wallet back what the dropped fee paid, and takes the transactions out of it. Sent again they are shown there as
        /// before: pending, and off the balance.
        /// </summary>
        [Fact]
        public async Task ADroppedFeeThatIsSentAgain_IsInTheOwnersWalletAsBefore()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            InThisWallet(owner, 10M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            await chain.Mine();
            (decimal, int) Wallet() => (AccountData.GetSingleAccount(owner.Address)!.Balance, TransactionData.GetAll().Find(t => t.FromAddress == owner.Address).Count());
            var (paid, shown) = (new List<Transaction>(), new List<(decimal, int)>());
            try
            {
                chain.OnTip = () => { if (paid.Count > 0 && chain.Waiting().Count > 0) shown.Add(Wallet()); };
                var run = await chain.Until(CreationThatNeedsTheFee(owner, async attempt =>
                {
                    if (attempt != 2) return;
                    Assert.Equal((9M, 2), Wallet());
                    while (BlockchainData.GetBlockByHeight(Globals.LastBlock.Height)!.Transactions.Count == 0) chain.Drop(1);
                    var fee = BlockchainData.GetBlockByHeight(Globals.LastBlock.Height)!.Transactions.ToList();
                    Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
                    Assert.Equal((10M, 0), Wallet());
                    chain.Mined.Clear();
                    (paid, chain.LeftOutOf) = (fee, 5);
                }));
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((2, 1M), (paid.Count, chain.Paid));
                Assert.NotEmpty(shown);
                Assert.All(shown, wallet => Assert.Equal((9M, 2), wallet));
                Assert.Equal((9M, 2), Wallet());
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>A dropped fee that no block takes again is waited for as long as one just sent. Then the creation goes on as one whose fee was not paid, and says so; no other fee is sent.</summary>
        [Fact]
        public async Task AFeeWhoseBlockIsDropped_AndIsNotMinedAgain_IsNotPaidAnew()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            InThisWallet(owner, 10M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            var (paid, droppedAt) = (new List<Transaction>(), 0L);
            try
            {
                var run = await chain.Until(CreationThatNeedsTheFee(owner, async attempt =>
                {
                    if (attempt != 2) return;
                    paid = await chain.DropThroughFee();
                    (chain.LeftOutOf, droppedAt) = (int.MaxValue, Globals.LastBlock.Height);
                }));
                Assert.Null(run.Result);
                Assert.Contains("was not in time", run.Error);
                Assert.Empty(chain.Mined);
                Assert.Equal(paid.Select(tx => tx.Hash).OrderBy(h => h), chain.Waiting().Select(tx => tx.Hash).OrderBy(h => h));
                Assert.InRange(Globals.LastBlock.Height - droppedAt, DkgPriorityFee.MinedWithinBlocks, DkgPriorityFee.MinedWithinBlocks + 5);
                Assert.Equal(9M, AccountData.GetSingleAccount(owner.Address)!.Balance);          // it may still be mined: the owner's next creation counts it
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>A creation that is cancelled while it waits for its dropped fee ends then, and no fee is sent again for it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACreationCancelled_WhileItsDroppedFeeIsWaitedFor_Ends(bool beforeItIsSentAgain)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            var (paid, attempts, wanted) = (new List<Transaction>(), 0, true);
            try
            {
                var creation = CreationThatNeedsTheFee(owner, async attempt =>
                {
                    attempts = attempt;
                    if (attempt != 2) return;
                    paid = await chain.DropThroughFee();
                    chain.LeftOutOf = int.MaxValue;
                    wanted = !beforeItIsSentAgain;
                }, SignedFee(owner), () => wanted && (attempts < 2 || chain.LeftOutOf > int.MaxValue - 3));
                var run = await chain.Until(creation);
                Assert.Null(run.Result);
                Assert.Equal("The ceremony was cancelled.", run.Error);
                Assert.Equal(2, attempts);
                Assert.Equal(beforeItIsSentAgain ? 0 : paid.Count, chain.Waiting().Count);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// The block with the fee is dropped during the last attempt, which is refused for that. A creation led by the owner's own node waits for the
        /// fee and has one attempt more. A web wallet's owner signed no other start: the creation is over, and the fee is not sent again for it.
        /// </summary>
        [Theory]
        [InlineData(null, 1.0)]
        [InlineData(2, 0.0)]
        public async Task AFeeDroppedDuringTheLastAttempt_IsMinedAgainWhereAnotherAttemptCanBeMade(int? signedAttempts, decimal paid)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address);
            var (last, dropped, priorTime) = (signedAttempts ?? FrostMPCService.MaxDkgAttempts(5), new List<Transaction>(), Globals.BlockTime);
            Globals.BlockTime = 1;                                                              // no block comes, and is waited for a moment: the fee counts to the end
            try
            {
                var run = await chain.Until(CreationThatNeedsTheFee(owner, attempt =>
                {
                    if (attempt == last) dropped = chain.Drop(1);
                    return Task.CompletedTask;
                }, SignedFee(owner), signedAttempts: signedAttempts, hasRoom: () => dropped.Count > 0));
                Assert.Equal(2, dropped.Count);
                Assert.Equal((signedAttempts == null, signedAttempts ?? last + 1), (run.Result != null, run.Attempts));
                Assert.Equal((paid, 0), (chain.Paid, chain.Waiting().Count));
            }
            finally { (FrostMPCService.AttemptRunnerForTests, Globals.BlockTime) = (null, priorTime); }
        }

        /// <summary>
        /// Validators that stay without room are asked in turns: those asked next are not always those that just refused for want of the dropped
        /// fee. It is mined again all the same, before they are asked, and before the last attempt is over.
        /// </summary>
        [Theory]
        [InlineData(16)]
        [InlineData(17)]
        [InlineData(18)]
        [InlineData(19)]
        public async Task AFeeDroppedDuringTheLastAttempt_IsMinedAgain_WhoeverIsAskedNext(int turnsFrom)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address);
            var (last, dropped, priorTime, signed, sentAt) = (FrostMPCService.MaxDkgAttempts(5), new List<Transaction>(), Globals.BlockTime, SignedFee(owner), Globals.LastBlock.Height);
            Globals.BlockTime = 1;                                                              // no block comes, and is waited for a moment: the fee counts to the end
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var (attempts, withoutTheFee) = (0, 0);
            FrostMPCService.AttemptRunnerForTests = (_, _, participants, _, _) =>
            {
                attempts++;
                var asked = participants.Select(v => v.ValidatorAddress).ToList();
                var attempt = new FrostMPCService.DkgAttempt { Error = "places full" };
                attempt.KeepPlaces.UnionWith(asked);
                if (attempts == last) dropped = chain.Drop(1);
                var feeCounts = FrostSessionStorage.LeaderTicketNow(owner.Address) >= 1M;
                if (dropped.Count > 0 && attempts > last && !feeCounts) withoutTheFee++;
                foreach (var address in asked)
                {
                    // Three of the five it can spare are gone from the start, and every other one asks for the fee.
                    if (attempts == 1 && address is "xV17" or "xV18" or "xV19") { attempt.Failed[address] = "did not answer the DKG start"; continue; }
                    var full = attempts == 1 || (!(feeCounts && dropped.Count > 0)
                        && (address is "xV00" or "xV02" || (address == "xV03" && attempts < turnsFrom) || (address == "xV01" && attempts > turnsFrom)));
                    if (!full) continue;
                    attempt.Failed[address] = feeCounts ? "refused the DKG start (HTTP 429)" : FrostMPCService.PriorityFeeNeededFailure;
                    attempt.Busy.Add(address);
                }
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = asked };
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await chain.Until(FrostMPCService.CoordinateDKGCeremony("c", owner.Address, validators, 51,
                    participantShortfall: count => count >= 15 ? null : $"Only {count}.", payPriorityFee: () => DkgPriorityFee.SendAndWaitAsync(signed, sentAt)));
                Assert.Equal(2, dropped.Count);
                Assert.Equal((true, last + 1, 0), (run.Result != null, run.Attempts, withoutTheFee));
                Assert.Equal((1M, 0), (chain.Paid, chain.Waiting().Count));
            }
            finally { (FrostMPCService.AttemptRunnerForTests, Globals.BlockTime) = (null, priorTime); }
        }

        /// <summary>
        /// A creation with few attempts left waits many blocks between them. The fee is looked for meanwhile: dropped, it is sent again with the next
        /// block, not once the wait is over.
        /// </summary>
        [Fact]
        public async Task AFeeDroppedDuringTheWaitForAPlace_IsSentAgainAtOnce()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            var (dropAt, droppedAt, minedAgainAt) = (0L, 0L, 0L);
            chain.Then = _ => minedAgainAt = droppedAt > 0 ? Globals.LastBlock.Height : 0;
            try
            {
                var creation = CreationThatNeedsTheFee(owner, attempt =>
                {
                    if (attempt == 2) dropAt = Globals.LastBlock.Height + 3;                    // two are left after it: 24 blocks to the next
                    return Task.CompletedTask;
                }, SignedFee(owner), signedAttempts: 4, hasRoom: () => droppedAt > 0);
                chain.OnTip = () =>
                {
                    if (dropAt == 0 || droppedAt > 0 || Globals.LastBlock.Height < dropAt) return;
                    droppedAt = Globals.LastBlock.Height;
                    while (chain.Mined.Count > 0) chain.Drop(1);
                };
                var run = await chain.Until(creation);
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((1M, 3), (chain.Paid, run.Attempts));
                Assert.InRange(minedAgainAt, 1, droppedAt + 3);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// The chain drops the fee's block when the starts that a web wallet's owner signed are good for seconds only (<paramref name="nearlyOver"/>): no
        /// start would follow the fee once it is mined again, so it is not sent again and stays the owner's. Else it is, once.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ADroppedFee_IsNotSentAgain_ForStartsThatAreNearlyOver(bool nearlyOver)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            const int goodFor = 320;                                                             // more than the first payment asks for
            var (signedAt, prior, dropped) = (VerifiedXCore.Utilities.TimeUtil.GetTime() - FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + goodFor, FrostMPCService.StartsLeftToSendAgainSeconds, 0);
            Assert.True(Globals.CeremonyLivenessHeight > Globals.LastBlock.Height + 1_000);      // validators judge the starts by the time their owner signed
            try
            {
                var run = await chain.Until(CreationThatNeedsTheFee(owner, attempt =>
                {
                    if (attempt != 2) return Task.CompletedTask;
                    if (nearlyOver) FrostMPCService.StartsLeftToSendAgainSeconds = goodFor + 1;
                    while (chain.Mined.Count > 0) dropped += chain.Drop(1).Count;
                    return Task.CompletedTask;
                }, SignedFee(owner), signedAttempts: 6, signedAt: signedAt));
                Assert.Equal((2, !nearlyOver), (dropped, run.Result != null));
                Assert.Equal((nearlyOver ? 0M : 1M, 0), (chain.Paid, chain.Waiting().Count));
            }
            finally { (FrostMPCService.AttemptRunnerForTests, FrostMPCService.StartsLeftToSendAgainSeconds) = (null, prior); }
        }

        /// <summary>
        /// Once the fee is paid, validators that have no room are asked again with the next block, not at once. The wait counts as progress for the
        /// time limits around the ceremony; it is over when the ceremony is cancelled, and after a while where no block comes.
        /// </summary>
        [Theory]
        [InlineData("a place comes free")]
        [InlineData("cancelled")]
        [InlineData("no block comes")]
        public async Task ValidatorsWithoutRoom_AreAskedAgainWithTheNextBlock(string how)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address) { Steadily = how != "no block comes" };
            var (askedAt, progress, wanted, priorTime) = (new List<long>(), 0, true, Globals.BlockTime);
            if (how != "a place comes free") Globals.BlockTime = how == "cancelled" ? 600_000 : 50;
            try
            {
                var run = await chain.Until(CreationThatNeedsTheFee(owner, attempt =>
                {
                    askedAt.Add(Globals.LastBlock.Height);
                    if (how == "cancelled" && attempt == 3)
                    {
                        chain.Steadily = false;
                        _ = Task.Delay(100).ContinueWith(_ => wanted = false);
                    }
                    return Task.CompletedTask;
                }, SignedFee(owner), () => wanted, hasRoom: () => askedAt.Count > 6, progress: () => progress++));
                Assert.Equal(how != "cancelled", run.Result != null);
                if (how == "cancelled") Assert.Equal(("The ceremony was cancelled.", 3), (run.Error, askedAt.Count));
                else Assert.Equal(7, askedAt.Count);
                if (how == "a place comes free") Assert.Equal(askedAt.Skip(1).Distinct(), askedAt.Skip(1));
                Assert.True(progress >= askedAt.Count - 1 + askedAt.Count - 2, $"{progress} for {askedAt.Count} attempts");   // the start of each but the first, and each wait
            }
            finally { (FrostMPCService.AttemptRunnerForTests, Globals.BlockTime) = (null, priorTime); }
        }

        /// <summary>
        /// The owner chose a higher fee, two thirds of which it had paid 35 blocks before. Once those count no more, what is left is a place's price:
        /// the validators are asked with each new block for as long as that counts, not until the attempts are used up in the same block.
        /// </summary>
        [Fact]
        public async Task AChosenFeePaidInPart_IsAskedWithForAsLongAsAPlacesPriceCounts()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 20M);
            using var chain = new Miner(owner.Address) { Steadily = true };
            await chain.Mine(true, SignedFee(owner, 2M).ToArray());
            for (var i = 0; i < 34; i++) await chain.Mine();
            var (askedAt, begun) = (new List<long>(), Globals.LastBlock.Height);
            try
            {
                FrostSessionStorage.DkgPriorityFeePerPlace = 2.5M;                               // others pay: what it paid before is not enough
                var run = await chain.Until(CreationThatNeedsTheFee(owner, attempt =>
                {
                    if (attempt == 2) FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
                    askedAt.Add(Globals.LastBlock.Height);
                    return Task.CompletedTask;
                }, SignedFee(owner, 3M), hasRoom: () => Globals.LastBlock.Height >= begun + 30, chosen: 3M));
                Assert.True(run.Result != null, $"{run.Error} after {run.Attempts} attempts, asked at {string.Join(" ", askedAt.Select(at => at - begun))}");
                Assert.Equal(3M, chain.Paid);
                Assert.Equal(askedAt.Skip(1).Distinct(), askedAt.Skip(1));
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// The owner was outbid with a fee it paid 35 blocks before, and pays the rest to a higher one. Once the first counts no more, what is left is less than a
        /// place's price. The creation has its places by then, and one validator has room later: it is asked with each new block for as long as the rest
        /// counts, not until the attempts are used up in the same block. Where it never has room, the creation ends with the rest: what its owner pays for an ordinary
        /// transfer meanwhile keeps no place. There a block comes only when the creation waits for one: the attempts left once the rest counts no more are made one
        /// after another, and how many blocks a steady miner made meanwhile went by the machine's load.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARestPaidToAHigherFee_IsAskedWithForAsLongAsItCounts(bool hasRoomInTime)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 20M);
            using var chain = new Miner(owner.Address) { Steadily = hasRoomInTime };
            if (!hasRoomInTime) FrostMPCService.BlocksPassForTests = async blocks => { for (; blocks > 0; blocks--) await chain.Mine(); };
            await chain.Mine(true, SignedFee(owner, 1M).ToArray());
            for (var i = 0; i < 34; i++) await chain.Mine();
            var (askedAt, begun, signed) = (new List<long>(), Globals.LastBlock.Height, SignedFee(owner, 1.5M));
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var transfer = false;
            FrostMPCService.AttemptRunnerForTests = async (_, _, participants, _, _) =>
            {
                askedAt.Add(Globals.LastBlock.Height);
                if (!hasRoomInTime && !transfer && Globals.LastBlock.Height >= begun + 40)
                {
                    transfer = true;
                    var tx = new Transaction { FromAddress = owner.Address, ToAddress = NewKey().Address, Amount = 1.0M, Fee = 0.00001M, Nonce = StateData.GetSpecificAccountStateTrei(owner.Address)!.Nonce,
                        Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), TransactionType = TransactionType.TX };
                    tx.Build();
                    await chain.Mine(true, Signed(tx, owner));
                }
                var (attempt, here) = (new FrostMPCService.DkgAttempt { Error = "places full" }, participants.Select(p => p.ValidatorAddress).ToList());
                attempt.KeepPlaces.UnionWith(here);
                if (askedAt.Count == 1) foreach (var a in here.Take(6)) (attempt.Failed[a], attempt.FeeThatWins[a]) = (FrostMPCService.PriorityFeeNeededFailure, 1.5M);
                else if (!hasRoomInTime || Globals.LastBlock.Height < begun + 30) attempt.Failed["xV00"] = "refused the DKG start (HTTP 429)";
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = here };
                attempt.Busy.UnionWith(attempt.Failed.Keys);
                return attempt;
            };
            try
            {
                var run = await chain.Until(FrostMPCService.CoordinateDKGCeremony("c", owner.Address, validators, 51, participantShortfall: n => n >= 20 ? null : $"Only {n}",
                    payPriorityFee: () => DkgPriorityFee.SendAndWaitAsync(signed, begun), priorityFee: 1.5M));
                Assert.True((run.Result != null) == hasRoomInTime, $"{run.Error} after {run.Attempts} attempts, asked at {string.Join(" ", askedAt.Select(at => at - begun))}");
                if (!hasRoomInTime)
                {
                    Assert.True(transfer);
                    Assert.Equal(49, askedAt.Last() - begun);                                // the rest was mined in the first block and counts in fifty: the last wait ends one before
                    return;
                }
                Assert.Equal(1.5M, chain.Paid);
                Assert.Equal(askedAt.Skip(1).Distinct(), askedAt.Skip(1));
            }
            finally { (FrostMPCService.AttemptRunnerForTests, FrostMPCService.BlocksPassForTests) = (null, null); }
        }

        /// <summary>
        /// The block with the fee is dropped during the last attempt, and one fewer is needed from then on: the ceremony goes on without all that stayed full, so
        /// nobody comes back. The fee is looked for before the attempt that is added for it all the same: others keep their places for it.
        /// </summary>
        [Fact]
        public async Task AFeeDroppedDuringTheLastAttempt_IsMinedAgain_WhereNobodyComesBack()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address);
            var (last, dropped, priorTime, signed, sentAt) = (FrostMPCService.MaxDkgAttempts(4), new List<Transaction>(), Globals.BlockTime, SignedFee(owner), Globals.LastBlock.Height);
            Globals.BlockTime = 1;                                                              // no block comes, and is waited for a moment: the fee counts to the end
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var (attempts, withoutTheFee, needed, lastAsked) = (0, 0, 16, new List<string>());
            FrostMPCService.AttemptRunnerForTests = (_, _, participants, _, _) =>
            {
                attempts++;
                lastAsked = participants.Select(v => v.ValidatorAddress).ToList();
                var attempt = new FrostMPCService.DkgAttempt { Error = "places full" };
                attempt.KeepPlaces.UnionWith(lastAsked);
                if (attempts == last) (dropped, needed) = (chain.Drop(1), 15);
                var feeCounts = FrostSessionStorage.LeaderTicketNow(owner.Address) >= 1M;
                if (attempts > last && !feeCounts) withoutTheFee++;
                // Five stay full. A sixth has room for the fee alone.
                foreach (var address in lastAsked.Where(a => string.CompareOrdinal(a, "xV05") < 0 || (a == "xV05" && !feeCounts)))
                {
                    attempt.Failed[address] = feeCounts ? "refused the DKG start (HTTP 429)" : FrostMPCService.PriorityFeeNeededFailure;
                    attempt.Busy.Add(address);
                }
                if (attempts == last) attempt.Failed.Remove("xV05");                             // it is asked before the fee is gone
                if (attempt.Failed.Count == 0) attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = lastAsked };
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await chain.Until(FrostMPCService.CoordinateDKGCeremony("c", owner.Address, validators, 51,
                    participantShortfall: count => count >= needed ? null : $"Only {count}.", payPriorityFee: () => DkgPriorityFee.SendAndWaitAsync(signed, sentAt)));
                Assert.Equal(2, dropped.Count);
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((last + 1, 0, 15), (run.Attempts, withoutTheFee, lastAsked.Count));
                Assert.Equal((1M, 0), (chain.Paid, chain.Waiting().Count));
            }
            finally { (FrostMPCService.AttemptRunnerForTests, Globals.BlockTime) = (null, priorTime); }
        }

        /// <summary>
        /// The fee takes some blocks to be mined, the first time and once the chain dropped its block. The ceremony says that it goes on with each of them: whoever
        /// waits for it gave it up ten minutes after its last word, which a chain that stands still takes too.
        /// </summary>
        [Fact]
        public async Task WhileTheFeeIsWaitedFor_TheCreationSaysThatItGoesOn()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address) { LeftOutOf = 6 };
            var (waitsFor, said) = (1, new[] { new HashSet<long>(), new HashSet<long>(), new HashSet<long>() });
            try
            {
                var run = await chain.Until(CreationThatNeedsTheFee(owner, attempt =>
                {
                    waitsFor = attempt;
                    if (attempt != 2) return Task.CompletedTask;
                    while (chain.Mined.Count > 0) chain.Drop(1);
                    chain.LeftOutOf = 6;
                    return Task.CompletedTask;
                }, SignedFee(owner), progress: () => { if (waitsFor <= 2 && chain.Paid == 0M) lock (said) said[waitsFor].Add(Globals.LastBlock.Height); }));
                Assert.True(run.Result != null, run.Error);
                Assert.Equal((1M, 3), (chain.Paid, run.Attempts));
                Assert.InRange(said[1].Count, 4, 10);
                Assert.InRange(said[2].Count, 4, 10);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>For how many blocks a fee still counts, as validators count it: with the blocks its latest parts are in.</summary>
        [Fact]
        public async Task TheBlocksAFeeStillCounts_AreThoseInWhichValidatorsCountIt()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address);
            Assert.Equal(-1, FrostSessionStorage.BlocksAFeeStillCounts(owner.Address, 1M));
            foreach (var tx in SignedFee(owner, 1.5M)) await chain.Mine(true, tx);                // 0.75 each, a block apart
            var first = Globals.LastBlock.Height - 1;
            Assert.Equal((49, 48, -1), (FrostSessionStorage.BlocksAFeeStillCounts(owner.Address, 0.75M), FrostSessionStorage.BlocksAFeeStillCounts(owner.Address, 1M), FrostSessionStorage.BlocksAFeeStillCounts(owner.Address, 1.6M)));
            for (var height = first + 1; height <= first + 52; height++)
            {
                Globals.LastBlock = new Block { Height = height, Hash = "b-" + height };
                foreach (var fee in new[] { 0.75M, 1M, 1.5M })
                    Assert.Equal((height, fee, FrostSessionStorage.LeaderTicketNow(owner.Address) >= fee), (height, fee, FrostSessionStorage.BlocksAFeeStillCounts(owner.Address, fee) >= 0));
            }
        }

        /// <summary>What a leader paid is counted anew where another block takes the tip's place at the same height.</summary>
        [Fact]
        public async Task WhatALeaderPaid_IsCountedFromTheBlocksOfTheBranchTheNodeIsOn()
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var owner = NewKey();
            Holds(owner.Address, 10M);
            using var chain = new Miner(owner.Address);
            await chain.Mine(true, SignedFee(owner).ToArray());
            var height = Globals.LastBlock.Height;
            Assert.Equal(1M, FrostSessionStorage.LeaderTicketNow(owner.Address));
            var fee = chain.Drop(1);
            await chain.Mine();
            Assert.Equal((height, 0M), (Globals.LastBlock.Height, FrostSessionStorage.LeaderTicketNow(owner.Address)));
            chain.Drop(1);
            await chain.Mine(true, fee.ToArray());
            Assert.Equal((height, 1M), (Globals.LastBlock.Height, FrostSessionStorage.LeaderTicketNow(owner.Address)));
        }

        /// <summary>
        /// A fee the owner paid since the ceremony began takes the place of this creation's own while it counts, with the blocks to spare that
        /// a fee may take to be mined. One that is older counts nowhere, or not for long enough: the creation's own is sent, in full. So is
        /// what an earlier part does not pay, and of a part that counts no more nothing is taken off.
        /// </summary>
        [Theory]
        [InlineData(1, 1.0, 0.0)]
        [InlineData(40, 1.0, 0.0)]                                                              // counts for ten blocks more
        [InlineData(41, 1.0, 1.0)]
        [InlineData(50, 1.0, 1.0)]                                                              // the last block it counts in
        [InlineData(51, 1.0, 1.0)]
        [InlineData(80, 1.0, 1.0)]
        [InlineData(40, 0.5, 0.5)]
        [InlineData(80, 0.5, 1.0)]
        public async Task AnEarlierFee_TakesThePlaceOfTheCreationsOwn_OnlyWhileItCounts(int blocksOld, decimal earlier, decimal sent)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            foreach (var signedBefore in new[] { false, true })
            {
                var owner = NewKey();
                Holds(owner.Address, 10M);
                if (!signedBefore) InThisWallet(owner, 10M);
                using var chain = new Miner(owner.Address);
                var begunAt = Globals.LastBlock.Height;
                var parts = SignedFee(owner);
                foreach (var tx in parts) { tx.Timestamp -= 60; Signed(tx, owner); }
                await chain.Mine(true, parts.Take(earlier == 1M ? 2 : 1).ToArray());
                var own = SignedFee(owner);                                                     // another of the owner's nodes paid the earlier one
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + blocksOld - 1, Hash = "b-later" };  // the block it is in counts as the first

                Assert.True(await chain.Until(signedBefore ? DkgPriorityFee.SendAndWaitAsync(own, begunAt) : DkgPriorityFee.PayFromThisWalletAsync(owner.Address, begunAt)));
                Assert.Equal((signedBefore, earlier + sent), (signedBefore, chain.Paid));
                Assert.True(FrostSessionStorage.LeaderTicketNow(owner.Address) >= 1M, "it is run as paid, and no validator counts its fee");
                Assert.Empty(chain.Waiting());
            }
        }

        /// <summary>
        /// Where the creation's own fee cannot be sent, one of the owner's that still counts in the next block is relied on, though there would be too
        /// few blocks left for it if another could be sent. The owner signed its own beforehand, on the nonce that the other one took since, or too
        /// long ago for a block to take it; or it holds too little to pay twice. One that counts no more is not relied on.
        /// </summary>
        [Theory]
        [InlineData(41, true)]
        [InlineData(49, true)]
        [InlineData(50, false)]                                                                 // the last block it counts in: not the next one
        [InlineData(80, false)]
        public async Task AnEarlierFee_IsReliedOnWhileItCounts_WhereTheCreationsOwnCannotBeSent(int blocksOld, bool reliedOn)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            foreach (var (why, fee) in new[] { ("lapsed", 1M), ("lapsed", 3M), ("signed too long ago", 1M), ("signed too long ago", 3M), ("holds too little", 1M) })
            {
                var owner = NewKey();
                var signedBefore = why != "holds too little";
                Holds(owner.Address, signedBefore ? 10M : FrostSessionStorage.MinDkgLeaderBalance + 1.5M);
                if (!signedBefore) InThisWallet(owner, 10M);
                using var chain = new Miner(owner.Address);
                var begunAt = Globals.LastBlock.Height;
                var own = SignedFee(owner, fee);
                var other = SignedFee(owner, fee);
                foreach (var tx in other) { tx.Timestamp -= 60; Signed(tx, owner); }
                await chain.Mine(true, other.ToArray());
                if (why == "signed too long ago")
                {
                    own = SignedFee(owner, fee);
                    foreach (var tx in own) { tx.Timestamp -= 2 * 3600; Signed(tx, owner); }
                }
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + blocksOld - 1, Hash = "b-later" };

                Assert.Equal((why, fee, reliedOn), (why, fee, await chain.Until(signedBefore ? DkgPriorityFee.SendAndWaitAsync(own, begunAt) : DkgPriorityFee.PayFromThisWalletAsync(owner.Address, begunAt))));
                Assert.Equal((fee, 0), (chain.Paid, chain.Waiting().Count));                     // nothing was sent
            }
        }
    }
}
