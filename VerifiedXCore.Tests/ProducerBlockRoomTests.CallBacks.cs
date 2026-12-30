using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A reserve account's CallBack() of a payment that has not settled takes its place in a block beside the Recover()s, whatever else waits, and a
    /// block of the chain that has it not is noted against its committee.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        /// <summary>A payment of the reserve, in a block, that settles in a day.</summary>
        private async Task<Transaction> Pending(Reserve r, decimal amount = 5M)
        {
            var tx = Sign(new Transaction
            {
                FromAddress = r.Address, ToAddress = AKey().Address, Amount = amount.ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, r.Vault);
            Assert.True(await PeerTakes(tx));
            Assert.Contains((await CraftAndRelay()).Transactions, t => t.Hash == tx.Hash);
            return tx;
        }

        private static Transaction CallBack(Reserve r, Transaction payment, int size = 0, long? timestamp = null, long nonce = 0) => Sized(pad => Sign(new Transaction
        {
            FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
            Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = payment.Hash })[..^1] + new string(' ', pad) + "}",
        }, r.Vault, timestamp), size);

        /// <summary><paramref name="tx"/> at another fee than a wallet would choose.</summary>
        private static Transaction AtFee(Transaction tx, Key signer, decimal fee)
        {
            tx.Fee = fee.ToNormalizeDecimal();
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Priv, signer.Pub);
            return tx;
        }

        /// <summary>
        /// More than a block of payments, older than the owner's CallBack(), waits: the call is in the next block, beside a Recover() of another reserve.
        /// </summary>
        [Fact]
        public async Task ACallBackBehindABlockOfPayments_IsInTheNextBlock()
        {
            await Start();
            var reserve = AReserve();
            var payment = await Pending(reserve);
            var now = Now;
            foreach (var (size, i) in FillSizes.Select((s, i) => (s, i)))
                Assert.True(await PeerTakes(Pay(Funded(), 0, timestamp: now - 3000 + i, size: size)));
            var (call, recovery) = (CallBack(reserve, payment), Recover(AReserve()));
            foreach (var tx in new[] { call, recovery }) Assert.True(await PeerTakes(tx));
            Assert.True(PoolBytes() > MempoolSizeUtility.PriorityLaneBytes);
            Assert.True(MempoolSizeUtility.InPriorityLane(call));

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Equal((true, true), (hashes.Contains(call.Hash), hashes.Contains(recovery.Hash)));
            Assert.True(TransactionData.GetPool().Count() > 0);                                    // not everything had room
            Assert.Equal(1_000M - payment.Fee - call.Fee, StateData.GetSpecificAccountStateTrei(reserve.Address)!.Balance);
        }

        /// <summary>A reserve with a call for each of many payments has all of them taken first, but none of the later ones before another reserve's first.</summary>
        [Fact]
        public async Task ManyCallBacksOfOneReserve_AreNotBeforeAnothersFirst()
        {
            await Start();
            var (many, one) = (AReserve(), AReserve());
            Transaction Call(Reserve r, int i) => CallBack(r, new Transaction { Hash = $"{i:x64}" }, timestamp: Now - 600 + i);
            var rows = Enumerable.Range(0, 100).Select(i => Call(many, i)).Append(Call(one, 500)).Append(Recover(AReserve())).ToList();
            foreach (var row in rows) row.TransactionRating = TransactionRating.A;
            var lane = new MempoolSizeUtility.BlockCut(rows, Globals.LastBlock.Hash).Order(MempoolSizeUtility.Lane.Priority).Select(x => x.Hash).ToList();
            Assert.Equal(102, lane.Count);
            Assert.Equal(rows.Skip(100).Select(x => x.Hash).Append(lane.First(h => rows.Take(100).Any(x => x.Hash == h))).ToHashSet(), lane.Take(3).ToHashSet());
        }

        /// <summary>
        /// A reserve's calls go before all else of it: first its Recover()s, when none of them can be taken its CallBack()s, and when none of those can either, the rest.
        /// Each is taken on its own, whatever its nonce.
        /// </summary>
        [Fact]
        public async Task AReservesOtherTransactions_AreOfferedOnceNoneOfItsCallsCanBeTaken()
        {
            await Start();
            var r = AReserve();
            Transaction Call(int i, long nonce) => CallBack(r, new Transaction { Hash = $"{i:x64}" }, timestamp: Now - 60 + i, nonce: nonce);
            var (recovery, first, second, payment) = (Recover(r, nonce: 9), Call(1, 8), Call(2, 7), ReserveRow(r, 0, Now - 600, 0));
            var rows = new List<Transaction> { payment, second, first, recovery };
            foreach (var row in rows) row.TransactionRating = TransactionRating.A;
            var cut = new MempoolSizeUtility.BlockCut(rows, Globals.LastBlock.Hash);
            HashSet<string> Offered() => Enum.GetValues<MempoolSizeUtility.Lane>().SelectMany(lane => cut.Order(lane)).Where(cut.IsOpen).Select(x => x.Hash).ToHashSet();
            Assert.Equal(new HashSet<string> { recovery.Hash }, Offered());
            Assert.True(cut.Failed(recovery));
            Assert.Equal(new HashSet<string> { recovery.Hash, first.Hash, second.Hash }, Offered());
            Assert.False(cut.Failed(first));                                                       // the other may still be taken
            Assert.DoesNotContain(payment.Hash, Offered());
            Assert.True(cut.Failed(second));
            Assert.Contains(payment.Hash, Offered());
        }

        // ── What waits already keeps no call out ───────────────────────────────────────────────────────

        /// <summary>
        /// A producer is drawn long before its block, and whoever has the reserve's key can send it something else before it hears of the owner's call. Whatever that is, the call is
        /// taken into its pool and is in the block it makes next, or one that does the same is.
        /// </summary>
        [Theory]
        [InlineData("a payment of all it may spend")]
        [InlineData("150 others")]
        [InlineData("a move and a call of one contract")]
        [InlineData("payments dear to apply, sent before it, beside a block of the like")]
        [InlineData("a call back of the same payment, made half a minute before")]
        [InlineData("a call back of the same payment, about to lapse")]
        [InlineData("a call back of the same payment, dated ahead")]
        public async Task WhateverWaitsOfAReserve_ItsCallIsInTheNextBlock(string what)
        {
            var writes = Globals.BlockWriteLimitHeight;
            try
            {
                foreach (var recover in new[] { false, true })
                {
                    if (!recover) await StartWithCodeRules();
                    var reserve = AReserve();
                    var asKey = new Key(reserve.Vault.Priv, reserve.Vault.Pub, reserve.Address);
                    var payment = await Pending(reserve, 900M);
                    var waiting = new List<Transaction>();
                    switch (what)
                    {
                        case "a payment of all it may spend":
                            var left = StateData.GetSpecificAccountStateTrei(reserve.Address)!.Balance;
                            waiting.Add(ReserveSends(reserve, AKey().Address, left - 0.501M));
                            break;
                        case "150 others":
                            waiting.AddRange(Enumerable.Range(0, 150).Select(i => ReserveRow(reserve, 0, Now - 200 + i, 0)));
                            break;
                        case "a move and a call of one contract":
                            var uid = NewContractUid();
                            var minter = Funded();
                            Store(uid, CodeOf(uid, minter, evolving: false), minter, asKey);
                            Transaction Of(string function, long nonce, string to) => Sign(new Transaction
                            {
                                FromAddress = reserve.Address, ToAddress = to, Amount = 0.0M, Nonce = nonce, TransactionType = TransactionType.NFT_TX, UnlockTime = TimeUtil.GetReserveTime(),
                                Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = (string?)null, MD5List = "NA", ToAddress = to } }),
                            }, reserve.Vault);
                            waiting.AddRange(new[] { Of("Nothing()", 1, AKey().Address), Of("Transfer()", 0, AKey().Address) });
                            break;
                        case "payments dear to apply, sent before it, beside a block of the like":
                            Globals.BlockWriteLimitHeight = Tip + 1;
                            var many = AKey().Address;
                            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = many, Balance = 1M, Nonce = 0, TokenAccounts = Enumerable.Range(0, 1_000).Select(i =>
                                new TokenAccount { SmartContractUID = Guid.NewGuid().ToString("N") + ":1", TokenName = new string('n', 450), TokenTicker = "T" + i, Balance = 1M }).ToList() });
                            foreach (var _ in Enumerable.Range(0, 260))
                            {
                                var from = Funded();
                                Assert.True(await PeerTakes(Sign(new Transaction { FromAddress = from.Address, ToAddress = many, Amount = (0.01M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX }, from)));
                            }
                            waiting.AddRange(Enumerable.Range(0, 3).Select(i => ReserveSends(reserve, many, 0.01M, nonce: i)));
                            break;
                        default:
                            waiting.Add(CallBack(reserve, payment, timestamp: Now + (what.EndsWith("before") ? -30 : what.EndsWith("ahead") ? 50 : -3_500)));
                            break;
                    }
                    foreach (var tx in waiting) Assert.True(await PeerTakes(tx), what);
                    if (what == "150 others") Assert.False(await PeerTakes(ReserveRow(reserve, 0, Now, 0)));
                    var before = (await Proposed()).Where(t => t.FromAddress == reserve.Address).ToList();
                    Assert.True(before.Count > 0 || Globals.BlockWriteLimitHeight <= Tip + 1, what);    // it would be in the block without the owner's; where not all fit, when its turn is drawn

                    var call = recover ? Recover(reserve, nonce: 3) : CallBack(reserve, payment, nonce: 3);
                    var takesOver = recover || !what.StartsWith("a call back") || what.EndsWith("lapse");
                    Assert.Equal((what, takesOver), (what, await PeerTakes(call)));
                    var ofIt = (await CraftAndRelay()).Transactions.Where(t => t.FromAddress == reserve.Address).ToList();
                    Assert.Equal((what, (takesOver ? call : waiting[0]).Hash), (what, Assert.Single(ofIt).Hash));
                    if (!recover) Assert.InRange(StateData.GetSpecificAccountStateTrei(reserve.Address)!.Balance, 999.9M, 1_000M);
                    foreach (var row in TransactionData.GetPool().FindAll().ToList()) TransactionData.RemoveRefusedFromPool(TransactionData.GetPool(), row);
                }
            }
            finally { Globals.BlockWriteLimitHeight = writes; RestoreReplaced(); }
        }

        /// <summary>An ordinary payment of the reserve's own, that settles a day later.</summary>
        private static Transaction ReserveSends(Reserve r, string to, decimal amount, long nonce = 0) => Sign(new Transaction
        {
            FromAddress = r.Address, ToAddress = to, Amount = amount.ToNormalizeDecimal(), Nonce = nonce, TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
        }, r.Vault);

        /// <summary>
        /// A call that a producer might leave aside is taken by no node, from a peer or from its own wallet and routes: it would keep out the owner's, which is taken. A block that has one is valid as before.
        /// </summary>
        [Theory]
        [InlineData("names a contract", "nothing but what a wallet writes")]
        [InlineData("names a contract that is not made yet", "nothing but what a wallet writes")]
        [InlineData("names its payment twice", "nothing but what a wallet writes")]
        [InlineData("carries an amount", "carries no amount")]
        [InlineData("a Recover() that carries an amount", "carries no amount")]
        [InlineData("a Recover() that names a contract among its tokens", "nothing but what a wallet writes")]
        [InlineData("pays all the reserve has", "fee of at most 0.01")]
        [InlineData("is filled up with text", "at most 512 characters")]
        [InlineData("a Recover() that pays all the reserve has", "fee of at most 0.01")]
        public async Task ACallThatAProducerMightLeaveAside_IsTakenByNoNode(string what, string why)
        {
            try
            {
                await StartWithCodeRules();
                var (reserve, minter, uid) = (AReserve(), Funded(), NewContractUid());
                Store(uid, CodeOf(uid, minter, evolving: false), minter, minter);
                var payment = await Pending(reserve, 5M);
                var left = StateData.GetSpecificAccountStateTrei(reserve.Address)!.Balance;
                Transaction Odd(object data, decimal amount = 0M) => Sign(new Transaction
                {
                    FromAddress = reserve.Address, ToAddress = "Reserve_Base", Amount = amount.ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.RESERVE,
                    Data = data as string ?? JsonConvert.SerializeObject(data),
                }, reserve.Vault);
                var recovers = JsonConvert.DeserializeObject<Dictionary<string, object>>(Recover(reserve).Data)!;
                var bad = what switch
                {
                    "names a contract" => Odd(new { Function = "CallBack()", Hash = payment.Hash, ContractUID = uid }),
                    "names a contract that is not made yet" => Odd(new { Function = "CallBack()", Hash = payment.Hash, SCUID = "ABC" + NewContractUid().ToUpperInvariant() }),
                    "names its payment twice" => Odd($"{{\"Function\":\"CallBack()\",\"Hash\":\"{new string('0', 64)}\",\"Hash\":\"{payment.Hash}\"}}"),
                    "carries an amount" => Odd(new { Function = "CallBack()", Hash = payment.Hash }, left / 2),
                    "a Recover() that carries an amount" => Odd(recovers, left / 2),
                    "a Recover() that names a contract among its tokens" => Odd(new Dictionary<string, object>(recovers) { ["Tokens"] = new { SCUID = "ABC" + NewContractUid().ToUpperInvariant() } }),
                    "pays all the reserve has" => AtFee(CallBack(reserve, payment), reserve.Vault, 0.99M),
                    "is filled up with text" => CallBack(reserve, payment, size: 2_000),
                    _ => AtFee(Recover(reserve), reserve.Vault, 0.99M),
                };
                Assert.False(await PeerTakes(bad), what);
                var (submitted, added) = await TransactionData.AdmitSubmitted(bad, async () => await TransactionValidatorService.VerifyTX(bad) is (false, var refused) ? refused : null);
                Assert.Equal((what, false), (what, added));
                Assert.Contains(why, submitted);
                Assert.Equal(0, TransactionData.GetPool().Count());

                var (valid, said) = await TransactionValidatorService.VerifyTX(bad, false, true, false, null, false, Tip + 1, Now);
                if (what != "names its payment twice") Assert.True(valid, said);                       // in a block, as before
                Assert.True(await PeerTakes(what.Contains("Recover()") ? Recover(reserve) : CallBack(reserve, payment)));
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>
        /// One call back of a payment waits. Another takes its place when it was made a minute later or more, so that one about to lapse keeps none out, and is refused otherwise; the two do
        /// not wait together. Those of other payments stay. A Recover() takes the place of one that lapses sooner, by either of its times.
        /// </summary>
        [Fact]
        public async Task ACallGoodForLonger_TakesThePlaceOfTheOneThatWaits()
        {
            await Start();
            var reserve = AReserve();
            var (payment, other) = (await Pending(reserve), await Pending(reserve));
            var now = Now;
            var (first, ofTheOther) = (CallBack(reserve, payment, timestamp: now - 600), CallBack(reserve, other, timestamp: now - 600));
            var (sooner, later) = (CallBack(reserve, payment, timestamp: now - 600 + 59), CallBack(reserve, payment, timestamp: now - 600 + 60));
            Assert.Equal((true, true, false, true, false), (await PeerTakes(first), await PeerTakes(ofTheOther), await PeerTakes(sooner), await PeerTakes(later), await PeerTakes(first)));
            Assert.Equal(new HashSet<string> { later.Hash, ofTheOther.Hash }, TransactionData.GetPool().FindAll().Select(t => t.Hash).ToHashSet());

            var (long_, shorter) = (Recover(reserve, signedAt: now - 100, timestamp: now - 100), Recover(reserve, signedAt: now - 50, timestamp: now - 3_400));
            Assert.Equal((true, false), (await PeerTakes(long_), await PeerTakes(shorter)));              // signed later, but its hour is up in 200 seconds
            var longest = Recover(reserve, signedAt: now - 50, timestamp: now - 50);
            Assert.True(await PeerTakes(longest));
            Assert.Equal(new HashSet<string> { longest.Hash, later.Hash, ofTheOther.Hash }, TransactionData.GetPool().FindAll().Select(t => t.Hash).ToHashSet());
        }

        // ── What the chain's blocks have not ───────────────────────────────────────────────────────────

        /// <summary>Whichever way a call comes into this node's pool, it is passed on at the next turn; other transactions are not.</summary>
        [Theory]
        [InlineData("a peer sent it")]
        [InlineData("submitted signed")]
        [InlineData("this node's own")]
        public async Task ACall_IsPassedOnAsItComes_WhicheverWay(string way)
        {
            await Start();
            var prior = Globals.EarlyTermEndHeight;
            var sent = new List<string>();
            try
            {
                var reserve = AReserve();
                var call = CallBack(reserve, await Pending(reserve));                                 // a validator by now
                Globals.EarlyTermEndHeight = 1;
                ReserveCallsLeftOut.ResetForTests();
                ReserveCallsLeftOut.Send = tx => { sent.Add(tx.Hash); return Task.FromResult(true); };
                ReserveCallsLeftOut.WasDrawn = _ => true;
                Assert.True(await PeerTakes(Pay(Funded(), 0)));
                Assert.True(way switch
                {
                    "a peer sent it" => await PeerTakes(call),
                    "submitted signed" => (await TransactionData.AdmitSubmitted(call, async () => await TransactionValidatorService.VerifyTX(call) is (false, var refused) ? refused : null)).Added,
                    _ => await TransactionData.AddToPool(call),
                });
                await ReserveCallsLeftOut.PassOnAsync();
                await ReserveCallsLeftOut.PassOnAsync();
                Assert.Equal(new[] { call.Hash }, sent);
            }
            finally
            {
                Globals.EarlyTermEndHeight = prior;
                ReserveCallsLeftOut.ResetForTests();
            }
        }

        /// <summary>This node takes a block as an elector does: the chain's blocks, made by the same key in these tests, are not its own then.</summary>
        private static async Task<T> AsAnElector<T>(Func<Task<T>> takes)
        {
            var maker = Globals.ValidatorAddress;
            Globals.ValidatorAddress = "an elector";
            try { return await takes(); }
            finally { Globals.ValidatorAddress = maker; }
        }

        /// <summary>
        /// This validator was passed over once by chance, with a call of a reserve waiting that no producer had. The reserve has less than the half VFX it must keep, so a block takes one call of it, and the sender gives this
        /// validator another one that comes first, beside as many as fill the room for them. The committee takes that block: it makes up for the one missed, whatever else it carried.
        /// </summary>
        [Theory]
        [InlineData("nothing")]
        [InlineData("one Recover() of another reserve")]
        [InlineData("25 calls of another reserve")]
        public async Task ABlockOfItsOwnThatCarriedAnotherCallOfTheReserve_MakesUpForTheOneItMissed(string beside)
        {
            await Start();
            var prior = (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight, Globals.ValidatorAddress);
            var peers = Enumerable.Range(1, 5).Select(i => new NodeInfo { NodeIP = $"198.51.100.{i}", NodeHeight = 1 }).ToList();
            try
            {
                foreach (var p in peers) Globals.Nodes[p.NodeIP] = p;
                var pool = TransactionData.GetPool();
                var (reserve, other) = (AReserve(), AReserve());
                var payments = Enumerable.Range(0, 2).Select(i => ReserveSends(reserve, AKey().Address, 0.0000005M, nonce: i)).ToList();
                var others = Enumerable.Range(0, 25).Select(i => ReserveSends(other, AKey().Address, 0.0000005M, nonce: i)).ToList();
                foreach (var p in payments.Concat(others)) Assert.True(await PeerTakes(p));
                await CraftAndRelay();
                Globals.LastBlock.Timestamp = Math.Min(Globals.LastBlock.Timestamp, Now - 1);
                var account = StateData.GetSpecificAccountStateTrei(reserve.Address)!;
                account.Balance = 0.4M;
                StateData.GetAccountStateTrei().UpdateSafe(account);

                (Globals.EarlyTermEndHeight, Globals.BlockWriteLimitHeight) = (1, 1);
                ReserveCallsLeftOut.ResetForTests();
                (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => Now - 100, _ => Task.FromResult(true));
                var drawn = false;
                ReserveCallsLeftOut.WasDrawn = _ => drawn;
                async Task<Block> Crafts()
                {
                    var height = Tip + 1;
                    var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                    return (await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true))!;
                }
                var call = CallBack(reserve, payments[0], timestamp: Now - 90);
                for (var i = 0; i < ReserveCallsLeftOut.Needed; i++)
                {
                    var pooled = pool.FindAll().ToList();
                    pool.DeleteManySafe(x => x.Hash == call.Hash);
                    var chains = await Crafts();
                    if (i > 0) foreach (var row in pooled) pool.InsertSafe(row);
                    else Assert.True(await PeerTakes(call));
                    Globals.NextValidatorBlock = await Crafts();
                    VreeElection.NoteArrival(Tip, Now - 12);
                    await ReserveCallsLeftOut.PassOnAsync();
                    drawn = i == ReserveCallsLeftOut.Needed - 1;                                   // the last one is missed
                    Assert.True(await AsAnElector(() => BlockValidatorService.ValidateBlock(Relayed(chains), false)));
                    Globals.LastBlock.Timestamp = Math.Min(Globals.LastBlock.Timestamp, Now - 1);
                }
                Assert.NotNull(ReserveCallsLeftOut.Proof(0));

                var given = CallBack(reserve, payments[1]);
                Assert.True(await PeerTakes(given));
                call = CallBack(reserve, payments[0]);                                             // renewed: it stands behind that one
                Assert.True(await PeerTakes(call));
                var full = beside.StartsWith("one") ? new List<Transaction> { Recover(AReserve()) } : beside.StartsWith("25") ? others.Select(p => CallBack(other, p)).ToList() : new();
                foreach (var tx in full) Assert.True(await PeerTakes(tx));
                await ReserveCallsLeftOut.PassOnAsync();
                Assert.NotNull(ReserveCallsLeftOut.Proof(0));

                var own = Globals.NextValidatorBlock = await Crafts();
                Assert.Equal(full.Append(given).Select(t => t.Hash).ToHashSet(), own.Transactions.Where(t => t.TransactionType == TransactionType.RESERVE).Select(t => t.Hash).ToHashSet());
                VreeElection.NoteArrival(Tip, Now - 12);
                Globals.ValidatorAddress = Producer.Address;
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(own), false));
                Assert.Equal((true, true), (pool.Exists(x => x.Hash == call.Hash), CandidateFacts.Holds(call.Hash))); // it waits on
                Assert.Null(ReserveCallsLeftOut.Proof(0));
            }
            finally
            {
                foreach (var p in peers) Globals.Nodes.TryRemove(p.NodeIP, out _);
                (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight, Globals.ValidatorAddress) = prior;
                ReserveCallsLeftOut.ResetForTests();
            }
        }

        /// <summary>
        /// A reserve that has just over the half VFX it must keep can have one call in a block: two together are an overspend. It calls many small payments back; the producers have the calls in one order, and this
        /// elector the last of theirs first. Each honest block carries another one, and none is held against them.
        /// </summary>
        [Fact]
        public async Task BlocksThatCarryOneOfManyCallsOfAReserveWithNoMoreThanItMustKeep_AreHeldAgainstNobody()
        {
            await Start();
            var prior = (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight);
            var peers = Enumerable.Range(1, 5).Select(i => new NodeInfo { NodeIP = $"198.51.100.{i}", NodeHeight = 1 }).ToList();
            try
            {
                foreach (var p in peers) Globals.Nodes[p.NodeIP] = p;
                var reserve = AReserve();
                var payments = Enumerable.Range(0, ReserveCallsLeftOut.Needed + 5).Select(i => ReserveSends(reserve, AKey().Address, 0.0000005M, nonce: i)).ToList();
                foreach (var p in payments) Assert.True(await PeerTakes(p));
                var paid = await CraftAndRelay();
                Assert.All(payments, p => Assert.Contains(paid.Transactions, t => t.Hash == p.Hash));
                var account = StateData.GetSpecificAccountStateTrei(reserve.Address)!;
                account.Balance = 0.500002M;
                StateData.GetAccountStateTrei().UpdateSafe(account);

                (Globals.EarlyTermEndHeight, Globals.BlockWriteLimitHeight) = (1, 1);
                ReserveCallsLeftOut.ResetForTests();
                (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => Now - 100, _ => Task.FromResult(true));
                ReserveCallsLeftOut.WasDrawn = _ => true;
                var calls = payments.Select(p => CallBack(reserve, p)).ToList();
                foreach (var c in calls) Assert.True(await PeerTakes(c));
                for (var i = 0; i < 6; i++) await ReserveCallsLeftOut.PassOnAsync();
                async Task<Block> Crafts(IEnumerable<Transaction> inOrder)
                {
                    TransactionData.GetPool().DeleteAllSafe();
                    foreach (var row in inOrder) { row.Id = LiteDB.ObjectId.NewObjectId(); TransactionData.GetPool().InsertSafe(row); }
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                    var height = Tip + 1;
                    var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                    return (await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true))!;
                }
                var waiting = TransactionData.GetPool().FindAll().OrderBy(t => calls.FindIndex(c => c.Hash == t.Hash)).ToList(); // as they were rated
                for (var i = 0; i < ReserveCallsLeftOut.Needed + 2; i++)
                {
                    var chains = await Crafts(waiting);
                    var one = Assert.Single(chains.Transactions, t => t.FromAddress == reserve.Address);
                    Globals.NextValidatorBlock = await Crafts(waiting.Skip(waiting.Count - 1).Concat(waiting.SkipLast(1)));
                    Assert.Equal(calls[^1].Hash, Assert.Single(Globals.NextValidatorBlock.Transactions, t => t.FromAddress == reserve.Address).Hash);
                    VreeElection.NoteArrival(Tip, Now - 12);
                    Assert.True(await AsAnElector(() => BlockValidatorService.ValidateBlock(Relayed(chains), false)));
                    waiting.RemoveAll(t => t.Hash == one.Hash);
                    Assert.Null(ReserveCallsLeftOut.Proof(0));
                }
                Assert.Equal(0, ReserveCallsLeftOut.MostForTests().Blocks);
            }
            finally
            {
                foreach (var p in peers) Globals.Nodes.TryRemove(p.NodeIP, out _);
                (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight) = prior;
                ReserveCallsLeftOut.ResetForTests();
            }
        }

        /// <summary>
        /// Two CallBack()s of one payment, made in the same second: the producers of the next blocks get the one at a fee of 0.01 first, the electors the one at a wallet's fee, and neither takes the place of the other.
        /// For one block the reserve can not pay 0.01 and keep as much, which it must as the payment is a small one (TransactionValidatorService.CallBackCostRefusal): the producers drop theirs, and the electors keep theirs. It is passed on as a new one then, before what is only passed on once more, so the producers have it whatever
        /// else its sender does: <paramref name="flood"/> calls of another reserve that were never passed on, or (-1) another such pair each minute. Each block of the chain is what the node makes of a pool as the producers have it.
        /// </summary>
        [Theory]
        [InlineData(680)]
        [InlineData(-1)]
        public async Task ACallTheProducersDropWhenItsReserveCannotPayForABlock_IsHeldAgainstNobody(int flood)
        {
            await Start();
            var prior = (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight, MempoolSizeUtility.BlockTimeForProposals);
            var peers = Enumerable.Range(1, 5).Select(i => new NodeInfo { NodeIP = $"198.51.100.{i}", NodeHeight = 1 }).ToList();
            try
            {
                foreach (var p in peers) Globals.Nodes[p.NodeIP] = p;
                var pool = TransactionData.GetPool();
                var (reserve, other, payer) = (AReserve(), AReserve(), Funded());
                const int Stage = 5;
                var small = Enumerable.Range(0, Stage + 2 + (flood < 0 ? 12 : 0)).Select(i => ReserveSends(reserve, AKey().Address, 0.0000005M, nonce: i)).ToList();
                var payee = AKey().Address;
                var others = Enumerable.Range(0, Math.Max(0, flood)).Select(i => ReserveSends(other, payee, 0.0000005M + 0.00000001M * i, nonce: i)).ToList();
                foreach (var p in small) Assert.True(await PeerTakes(p));
                await CraftAndRelay();
                foreach (var some in others.Chunk(45))
                {
                    foreach (var p in some) Assert.True(await PeerTakes(p));
                    var paid = await CraftAndRelay();
                    Globals.LastBlock.Timestamp = Math.Min(Globals.LastBlock.Timestamp, Now - 1);
                    Assert.All(some, p => Assert.Contains(paid.Transactions, t => t.Hash == p.Hash));
                }
                async Task<Block> Crafts()
                {
                    var height = Tip + 1;
                    var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                    return (await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true))!;
                }
                void Holds(Reserve r, decimal balance)
                {
                    var account = StateData.GetSpecificAccountStateTrei(r.Address)!;
                    account.Balance = balance;
                    StateData.GetAccountStateTrei().UpdateSafe(account);
                }
                decimal BalanceOf(Reserve r) => StateData.GetSpecificAccountStateTrei(r.Address)!.Balance;
                Holds(reserve, 0.0202M);                                                            // as calls at 0.01 each have left it: half a VFX
                Holds(other, 0.500001M);                                                            // all but what it must keep is paid away

                ReserveCallsLeftOut.ResetForTests();
                Globals.BlockWriteLimitHeight = 1;
                MempoolSizeUtility.BlockTimeForProposals = () => 2_400;                             // the test makes two blocks a height; what is looked at first is the same
                long sim = Now;
                var passedOn = new List<string>();
                (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => sim, tx => { passedOn.Add(tx.Hash); return Task.FromResult(true); });
                ReserveCallsLeftOut.WasDrawn = _ => true;

                var made = Now;
                var call = CallBack(reserve, small[0], timestamp: made);                           // the electors'
                var twin = AtFee(CallBack(reserve, small[0], timestamp: made, nonce: 1), reserve.Vault, 0.01M);   // the producers'
                Transaction? producersTwin = null;
                var producersHaveIt = false;
                // The pool is the electors'. The producers' is the same but for the call and its twin.
                async Task<T> AsAProducer<T>(Func<Task<T>> work)
                {
                    var mine = pool.FindOne(x => x.Hash == call.Hash);
                    if (mine != null && !producersHaveIt) pool.DeleteManySafe(x => x.Hash == call.Hash);
                    if (producersTwin != null) pool.InsertSafe(producersTwin);
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                    Globals.EarlyTermEndHeight = long.MaxValue;                                     // a producer's own notes are not this elector's
                    try { return await work(); }
                    finally
                    {
                        producersTwin = pool.FindOne(x => x.Hash == twin.Hash);
                        producersHaveIt = pool.Exists(x => x.Hash == call.Hash);
                        pool.DeleteManySafe(x => x.Hash == twin.Hash || x.Hash == call.Hash);
                        if (mine != null) pool.InsertSafe(mine);
                        MempoolEvictionUtility.InvalidateAdmissionStats();
                        Globals.EarlyTermEndHeight = 1;
                    }
                }

                Globals.EarlyTermEndHeight = 1;
                Block? chains = null, own = null;
                async Task Made() { chains = await AsAProducer(Crafts); own = await Crafts(); }
                var (refused, offered, nextTurn, lastOffered) = (0, 0, sim, sim);
                async Task Comes()
                {
                    var before = sim;
                    sim += 12;
                    for (; nextTurn < sim; nextTurn += 5)                                           // the loop's turns, every five seconds
                    {
                        var (at, had) = (sim, passedOn.Count);
                        sim = nextTurn;
                        await ReserveCallsLeftOut.PassOnAsync();
                        sim = at;
                        if (!passedOn.Skip(had).Contains(call.Hash)) continue;
                        offered++;
                        lastOffered = nextTurn;
                        if (!await AsAProducer(() => PeerTakes(call))) refused++;
                    }
                    VreeElection.NoteArrival(Tip, before);
                    VreeElection.NoteArrival(Tip + 1, sim);
                    Globals.NextValidatorBlock = own!;
                    await AsAnElector(() => { ReserveCallsLeftOut.SawBlock(chains!); return Task.FromResult(true); });
                    Globals.EarlyTermEndHeight = long.MaxValue;
                    Assert.True(await AsAnElector(() => BlockValidatorService.ValidateBlock(Relayed(chains!), false)));
                    Globals.EarlyTermEndHeight = 1;
                    Globals.LastBlock.Timestamp = Math.Min(Globals.LastBlock.Timestamp, Now - 1);
                    await Made();
                }

                // Some calls of the reserve come to all, then to each side its own of the two.
                var firstOnes = small.Skip(1).Take(Stage).Select(p => CallBack(reserve, p)).ToList();
                var dear = AtFee(CallBack(reserve, small[Stage + 1]), reserve.Vault, 0.01M);
                foreach (var tx in firstOnes.Append(dear)) Assert.True(await PeerTakes(tx));
                Assert.True(await PeerTakes(call));
                Assert.False(await PeerTakes(twin));                                               // whichever came first stays
                Assert.True(await AsAProducer(() => PeerTakes(twin)));
                await Made();
                for (var i = 0; i < Stage; i++)
                {
                    // One a block: the reserve holds less than it must keep beside several. Meanwhile each elector sends what waits to the others seven times (MempoolBroadcastService), and passes it on.
                    Assert.Equal(firstOnes[i].Hash, Assert.Single(chains!.Transactions, t => t.FromAddress == reserve.Address).Hash);
                    for (var n = 0; n < 2; n++) Assert.False(await AsAProducer(() => PeerTakes(call)));
                    await Comes();
                }
                Assert.Equal((1, 1), (offered, refused));                                           // passed on as it came, and no producer of the next blocks took it
                Assert.Equal(dear.Hash, Assert.Single(chains!.Transactions, t => t.FromAddress == reserve.Address).Hash);
                Assert.NotNull(producersTwin);
                var topUp = Sign(new Transaction { FromAddress = payer.Address, ToAddress = reserve.Address, Amount = flood < 0 ? 0.01015M : 0.3M, Nonce = 0, TransactionType = TransactionType.TX }, payer);
                Assert.True(await PeerTakes(topUp));
                foreach (var p in others) Assert.True(await PeerTakes(CallBack(other, p)));
                await Comes();                                                                      // the block with the dear one
                Assert.InRange(BalanceOf(reserve), 0.01M, 0.0199M);
                Assert.Null(producersTwin);                                                         // they dropped it as they made the next block
                Assert.Contains(own!.Transactions, t => t.Hash == call.Hash);                       // and the electors kept theirs
                Assert.Contains(chains!.Transactions, t => t.Hash == topUp.Hash);
                await Comes();
                Assert.True(BalanceOf(reserve) >= 0.02M);

                var blocks = 0;
                var (again, spent) = (0, false);
                for (; blocks < 70 && ReserveCallsLeftOut.Proof(0) == null && pool.Exists(x => x.Hash == call.Hash); blocks++)
                {
                    if (spent)
                    {
                        // Lands in the block after the one that leaves the reserve less than 0.02.
                        Assert.True(await PeerTakes(Sign(new Transaction { FromAddress = payer.Address, ToAddress = reserve.Address, Amount = 0.01015M, Nonce = again, TransactionType = TransactionType.TX }, payer)));
                        spent = false;
                    }
                    else if (flood < 0 && sim + 12 >= lastOffered + ReserveCallsLeftOut.AgainAfterSeconds && again < 12)
                    {
                        Assert.True(await PeerTakes(AtFee(CallBack(reserve, small[Stage + 2 + again]), reserve.Vault, 0.01M)));
                        twin = AtFee(CallBack(reserve, small[0], timestamp: made, nonce: 2 + again++), reserve.Vault, 0.01M);
                        Assert.Null(producersTwin);
                        if (!producersHaveIt) Assert.True(await AsAProducer(() => PeerTakes(twin)));
                        spent = true;
                    }
                    await Comes();
                }
                Assert.Null(ReserveCallsLeftOut.Proof(0));
                Assert.False(pool.Exists(x => x.Hash == call.Hash));                                // a block has carried it
                Assert.InRange(blocks, 0, 20);
            }
            finally
            {
                foreach (var p in peers) Globals.Nodes.TryRemove(p.NodeIP, out _);
                (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight, MempoolSizeUtility.BlockTimeForProposals) = prior;
                ReserveCallsLeftOut.ResetForTests();
            }
        }

        /// <summary>
        /// What the count adds to a block for the node that takes it, at the worst: its own block is full of calls that the chain's has not, that has as many as can be, each of a reserve with many tokens,
        /// and as many calls as are kept are known already. Each row is read once.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(100)]
        public async Task ABlockIsNotHeldUp_ByTheCallsItLeavesOut(int reserves)
        {
            await Start();
            var prior = (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight);
            var peers = Enumerable.Range(1, 5).Select(i => new NodeInfo { NodeIP = $"198.51.100.{i}", NodeHeight = 1 }).ToList();
            try
            {
                foreach (var p in peers) Globals.Nodes[p.NodeIP] = p;
                await Pending(AReserve());                                                         // a validator by now
                (Globals.EarlyTermEndHeight, Globals.BlockWriteLimitHeight) = (1, 1);
                ReserveCallsLeftOut.ResetForTests();
                Reserve Rich()
                {
                    var r = AReserve();
                    var row = StateData.GetSpecificAccountStateTrei(r.Address)!;
                    row.TokenAccounts = Enumerable.Range(0, 500).Select(i => new TokenAccount { SmartContractUID = Guid.NewGuid().ToString("N") + ":1700000000", TokenName = new string('n', 64), TokenTicker = "T" + i, Balance = 1M }).ToList();
                    StateData.GetAccountStateTrei().UpdateSafe(row);
                    return r;
                }
                var (rows, payee) = (new List<ReserveTransactions>(), AKey().Address);
                Transaction Call(string from, long since)
                {
                    rows.Add(new ReserveTransactions { Hash = $"{rows.Count:x64}", FromAddress = from, ToAddress = payee, Amount = 1M, ConfirmTimestamp = Now + 80_000, ReserveTransactionStatus = ReserveTransactionStatus.Pending, TransactionType = TransactionType.TX });
                    return new Transaction { Hash = "c" + rows.Count, FromAddress = from, ToAddress = "Reserve_Base", TransactionType = TransactionType.RESERVE, Timestamp = since, Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = rows[^1].Hash }) };
                }
                var mine = Enumerable.Range(0, reserves).Select(_ => Rich()).ToList();
                var own = Enumerable.Range(0, 1_000).Select(i => Call(mine[i % reserves].Address, Now)).ToList();
                var few = Enumerable.Range(0, ReserveCallsLeftOut.Crowded - 1).Select(_ => Call(Rich().Address, Now)).ToList();
                var known = Enumerable.Range(0, ReserveCallsLeftOut.MostKept).Select(i => Call("xRBXother" + i % 100, Now)).ToList();
                ReserveTransactions.GetReserveTransactionsDb()!.InsertBulk(rows);
                foreach (var tx in known) ReserveCallsLeftOut.Arrived(tx, TransactionData.GetPool());
                var height = Tip + 1;
                Globals.NextValidatorBlock = new Block { Height = height, PrevHash = "p", Hash = "own", Transactions = own };
                VreeElection.NoteArrival(height - 1, Now - 12);
                VreeElection.NoteArrival(height, Now);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                ReserveCallsLeftOut.SawBlock(new Block { Height = height, PrevHash = "p", Hash = "chain", Transactions = few });
                watch.Stop();
                Assert.True(watch.ElapsedMilliseconds < 2_000, $"{watch.ElapsedMilliseconds} ms");
                Assert.Equal(ReserveCallsLeftOut.MostKept, ReserveCallsLeftOut.MostForTests().Kept);
            }
            finally
            {
                foreach (var p in peers) Globals.Nodes.TryRemove(p.NodeIP, out _);
                (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock, Globals.BlockWriteLimitHeight) = prior;
                ReserveCallsLeftOut.ResetForTests();
            }
        }

        /// <summary>
        /// The way the node goes: a validator makes its own block for the next height, with the owner's call in it, then takes the chain's block for that height,
        /// which has it not. The call is passed on as it comes, and after thirty such blocks there is a proof. The same blocks with nothing left out give none.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BlocksThatHaveNotWhatThisNodesOwnHas_AreNotedAsItTakesThem(bool leftOut)
        {
            await Start();
            var prior = (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock);
            var peers = Enumerable.Range(1, 5).Select(i => new NodeInfo { NodeIP = $"198.51.100.{i}", NodeHeight = 1 }).ToList();
            var sent = new List<string>();
            try
            {
                foreach (var p in peers) Globals.Nodes[p.NodeIP] = p;
                Globals.EarlyTermEndHeight = 1;
                ReserveCallsLeftOut.ResetForTests();
                ReserveCallsLeftOut.Now = () => Now - 100;                                         // so that it was passed on in good time
                ReserveCallsLeftOut.Send = tx => { sent.Add(tx.Hash); return Task.FromResult(true); };
                ReserveCallsLeftOut.WasDrawn = _ => true;
                var reserve = AReserve();
                var payment = await Pending(reserve);
                var call = CallBack(reserve, payment);
                async Task<Block> Crafts()
                {
                    var height = Tip + 1;
                    var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                    return (await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true))!;
                }
                for (var i = 0; i < ReserveCallsLeftOut.Needed; i++)
                {
                    Assert.Null(ReserveCallsLeftOut.Proof(0));
                    var pooled = TransactionData.GetPool().FindAll().ToList();                     // the chain's is made without the call, which waits in this node all the while
                    TransactionData.GetPool().DeleteManySafe(x => x.Hash == call.Hash);
                    var (height, chains) = (Tip + 1, await Crafts());
                    if (i > 0) foreach (var row in pooled) TransactionData.GetPool().InsertSafe(row);
                    else if (leftOut) Assert.True(await PeerTakes(call));
                    Globals.NextValidatorBlock = await Crafts();
                    Assert.Equal(leftOut, Globals.NextValidatorBlock.Transactions.Any(t => t.Hash == call.Hash));
                    VreeElection.NoteArrival(Tip, Now - 12);
                    await ReserveCallsLeftOut.PassOnAsync();
                    Assert.True(await AsAnElector(() => BlockValidatorService.ValidateBlock(Relayed(chains), false)));
                    Assert.Equal(height, Tip);
                }
                Assert.Equal(leftOut ? new[] { call.Hash } : Array.Empty<string>(), sent);
                Assert.Equal(leftOut ? "30 of its blocks left out a reserve's CallBack()" : null, ReserveCallsLeftOut.Proof(0));
            }
            finally
            {
                foreach (var p in peers) Globals.Nodes.TryRemove(p.NodeIP, out _);
                (Globals.EarlyTermEndHeight, Globals.NextValidatorBlock) = prior;
                ReserveCallsLeftOut.ResetForTests();
            }
        }
    }
}
