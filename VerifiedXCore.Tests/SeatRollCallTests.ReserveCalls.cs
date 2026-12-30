using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A committee that keeps a reserve account's CallBack() or Recover() out of blocks until the payment it is about has settled. It makes blocks on
    /// time and carries every vote. The same network as in the other tests of the early term end; this node and with it every elector has the call
    /// in the block it makes itself for each height.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>A reserve account, the key that recovers it, and an address it pays.</summary>
        private sealed record Reserve(Seat Vault, Seat Recovery, Seat Payee);

        private static Reserve NewReserve(decimal balance = 1_000M)
        {
            Seat vault;
            do
            {
                var s = NewSeat();
                vault = s with { Address = ReserveAccount.GetHumanAddress(s.Pub) };
            } while (!vault.Address.StartsWith("xRBX", StringComparison.Ordinal));                 // not every key yields the prefix
            var reserve = new Reserve(vault, NewSeat(), NewSeat());
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = vault.Address, Balance = balance, Nonce = 0, RecoveryAccount = reserve.Recovery.Address });
            return reserve;
        }

        private static Transaction FromReserve(Reserve r, TransactionType type, string to, decimal amount, object? data, long? unlock, long? made = null)
        {
            var tx = new Transaction
            {
                Timestamp = made ?? TimeUtil.GetTime(), FromAddress = r.Vault.Address, ToAddress = to, Amount = amount, Fee = 0,
                Nonce = StateData.GetSpecificAccountStateTrei(r.Vault.Address)!.Nonce, TransactionType = type, Data = data == null ? null : JsonConvert.SerializeObject(data), UnlockTime = unlock,
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, r.Vault.Key, r.Vault.Pub);
            return tx;
        }

        /// <summary>A payment of the reserve that settles at the earliest a block takes one for: 21 hours and a little from now.</summary>
        private static Transaction Pays(Reserve r, decimal amount) => FromReserve(r, TransactionType.TX, r.Payee.Address, amount, null, TimeUtil.GetTime() + 21 * 3_600 + 120);

        private static Transaction CallsBack(Reserve r, Transaction payment, long? made = null) =>
            FromReserve(r, TransactionType.RESERVE, "Reserve_Base", 0M, new { Function = "CallBack()", Hash = payment.Hash }, 0, made);

        private static Transaction Recovers(Reserve r, long? made = null)
        {
            var at = made ?? TimeUtil.GetTime();
            return FromReserve(r, TransactionType.RESERVE, "Reserve_Base", 0M, new
            {
                Function = "Recover()", RecoveryAddress = r.Recovery.Address,
                RecoverySigScript = SignatureService.CreateSignature($"{at}{r.Recovery.Address}", r.Recovery.Key, r.Recovery.Pub), SignatureTime = at,
            }, 0, at);
        }

        /// <summary>Applies the next block, timed at <paramref name="time"/>, as the node does: what has fallen due by then settles after it.</summary>
        private static async Task ApplyAt(long time, params Transaction[] txs)
        {
            var height = Globals.LastBlock.Height + 1;
            foreach (var tx in txs) tx.Height = height;
            var block = new Block { Height = height, Hash = Hex(height), PrevHash = Hex(height - 1), StateRoot = "root" + height, Timestamp = time, Transactions = txs.ToList() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
            await ReserveService.Run();
            VreeElection.NoteArrival(height, _seconds += 12);
        }

        private static decimal Holds(Seat s) => StateData.GetSpecificAccountStateTrei(s.Address)?.Balance ?? 0M;

        /// <summary>
        /// The network, on this node's own clock, as the times of transactions are by it, with a payment of 900 by a reserve that holds 1,000. A call
        /// goes to whoever this node passes it on to: <see cref="_passedOn"/>.
        /// </summary>
        private async Task<(Reserve Reserve, Transaction Payment)> AReserveThatPaid(long ruleFrom = Start)
        {
            _seconds = Math.Max(_seconds, TimeUtil.GetTime());
            await NetworkThatEndsTerms(ruleFrom);
            _passedOn.Clear();
            (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, tx => { _passedOn.Add(tx.Hash); return Task.FromResult(true); });
            ReserveCallsLeftOut.WasDrawn = _ => true;
            var reserve = NewReserve();
            var payment = Pays(reserve, 900M);
            var (taken, why) = await TransactionValidatorService.VerifyTX(payment, false, true, false, null, false, Globals.LastBlock.Height + 1, payment.Timestamp);
            Assert.True(taken, why);
            await ApplyAt(payment.Timestamp, payment);
            Assert.Equal((0M, true), (Holds(reserve.Payee), Holds(reserve.Vault) < 101M));
            return (reserve, payment);
        }

        /// <summary>The calls this node passed on, in order.</summary>
        private readonly List<string> _passedOn = new();

        /// <summary>Those that came into this node's pool.</summary>
        private readonly HashSet<string> _came = new();

        /// <summary>A transaction comes into this node's pool as every one does, the first time: it is noted there, and what it takes the place of goes.</summary>
        private Transaction Waits(Transaction tx)
        {
            if (_came.Add(tx.Hash)) Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out var why), why);
            return tx;
        }

        /// <summary>
        /// Runs the chain through <paramref name="until"/>, each block as the committee makes it: without calls, or with <paramref name="carried"/>. This node's
        /// own block for the height has <paramref name="mine"/>. Then what the node does when it takes a block (BlockchainData.AddBlock), and a turn of its loop.
        /// </summary>
        private async Task Without(long until, Func<long, Transaction?> mine, List<(FinalityVotePool.Received Vote, long At)>? due = null,
            Func<long, Transaction?>? carried = null, Func<long, long>? seconds = null, Func<Task>? turn = null)
        {
            due ??= new();
            while (Globals.LastBlock.Height < until)
            {
                var h = Globals.LastBlock.Height + 1;
                Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Globals.LastBlock.Hash, Hash = "own" + h, Transactions = mine(h) is { } own ? new List<Transaction> { Waits(own) } : new List<Transaction>() };
                await RunCommittee(h, _ => _seats, Honest, due: due, seconds: seconds);
                var chains = new Block { Height = h, PrevHash = Globals.LastBlock.PrevHash, Hash = Globals.LastBlock.Hash, Transactions = carried?.Invoke(h) is { } has ? new List<Transaction> { has } : new List<Transaction>() };
                ReserveCallsLeftOut.SawBlock(chains);
                await (turn ?? ReserveCallsLeftOut.PassOnAsync)();
            }
        }

        private static string? HeldAgainst() => TermEnd.ProofAgainst(Globals.LastBlock.Height);

        // ── The committee is replaced in time ─────────────────────────────────────────────────────────

        /// <summary>
        /// A thief with the reserve's key makes a payment, and the committee keeps the owner's call out of every block. The payment would settle 21 hours after
        /// its block, within the committee's term. The electors see the call left out of thirty blocks, end the term, and the committee
        /// they elect carries the call in its first block, minutes after it was made: the thief gets nothing.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACommitteeThatKeepsAReservesCallOut_IsReplaced_AndTheCallIsInABlockInTime(bool recover)
        {
            var (r, stolen) = await AReserveThatPaid();
            ByTheDraw();                                                                           // one block in ten is this node's
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            var (from, began) = (Globals.LastBlock.Height + 1, _seconds);
            Transaction? call = null;
            // The owner makes a new one every eight minutes: a recovery is good for ten.
            Transaction Owners(long h) => (h - from) % 40 == 0 || call == null ? call = recover ? Recovers(r, _seconds) : call ?? CallsBack(r, stolen, _seconds) : call;

            await WithPeers(() => WithSeats(async _ =>
            {
                while (TermEnd.Standing() == null)
                {
                    Assert.InRange(Globals.LastBlock.Height, from - 1, from + 200);
                    await Without(Globals.LastBlock.Height + 1, Owners, due, turn: TermEndService.TickAsync);
                }
            }));
            var order = TermEnd.Standing()!;
            Assert.Contains(recover ? "a reserve's Recover()" : "a reserve's CallBack()", HeldAgainst());
            Assert.Null(Finality.CommitteeStopsFinality(Globals.LastBlock.Height));                // all else about the committee is as it should be
            Assert.True(TermEnd.LastBlocksTook(Globals.LastBlock.Height) <= 25 * 12);
            Assert.Equal(4, order.Signatures.Count);
            Assert.Contains(call!.Hash, _passedOn);

            await Without(order.EndsAt - 1, Owners, due);
            var (taken, step) = await Takes(RealBlock(Office));
            Assert.False(taken);
            Assert.StartsWith("BlockValidatorService.ValidateBlock()-termEnd", step);
            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            Assert.Empty(elected!.Casters.Select(c => c.Address).Intersect(Office.Select(s => s.Address)));
            var carried = recover ? Recovers(r) : CallsBack(r, stolen);
            var (first, why) = await Takes(RealBlock(MembersOf(elected), elected, null, carried));
            Assert.True(first, why);
            Assert.Null(TermEnd.Standing());
            Assert.Null(HeldAgainst());                                                            // nor against the new one
            Assert.InRange(_seconds - began, 0, 60 * 60);
            Assert.True(_seconds + 20 * 3_600 < began + 21 * 3_600);

            await ApplyAt(stolen.UnlockTime!.Value + 60);
            Assert.Equal(0M, Holds(r.Payee));
            Assert.InRange(recover ? Holds(r.Recovery) : Holds(r.Vault), 999M, 1_000M);
        }

        /// <summary>The rule is that of the early term end, and of the draw by a validator's key: below either height nothing is noted, passed on or signed, and from both on the electors sign.</summary>
        [Theory]
        [InlineData(742, 1)]                                                                       // an order signed at 710 ends the term there
        [InlineData(Start, 710)]
        public async Task AReservesCallLeftOut_CountsOnlyFromTheRulesHeight(long ends, long draws)
        {
            var (r, stolen) = await AReserveThatPaid(ends);
            Globals.DrawByKeyHeight = draws;
            var (call, due) = (CallsBack(r, stolen, _seconds), new List<(FinalityVotePool.Received Vote, long At)>());
            await WithPeers(async () =>
            {
                await Without(709, _ => call, due);
                Assert.Equal((0, null, ends == 742 ? "a term is not ended early at this height" : NoProof), (_passedOn.Count, HeldAgainst(), Answer(690)));
                await Without(713 + ReserveCallsLeftOut.Needed - 1, _ => call, due);                // seen at 710, passed on after it, and with the others for half a minute as 713 came
                Assert.Equal((call.Hash, null, NoProof), (_passedOn.Distinct().Single(), HeldAgainst(), Answer(730)));
                await Without(713 + ReserveCallsLeftOut.Needed, _ => call, due);
                Assert.Equal("signed", Answer(730));
            });
        }

        // ── The draw ─────────────────────────────────────────────────────────────────────────────

        /// <summary>Whether this node was drawn is told by the draw itself, not by the test: each seat holds what a validator must for a block of its own.</summary>
        private void ByTheDraw()
        {
            foreach (var s in _seats)
            {
                var account = StateData.GetSpecificAccountStateTrei(s.Address)!;
                account.Balance += ValidatorService.ValidatorRequiredAmount();
                StateData.GetAccountStateTrei().UpdateSafe(account);
            }
            Globals.VrfSeedHeight = Start + 110;                                                   // the seats were in force at the block an epoch's draw goes by
            VrfSeed.ClearCacheForTests();
            VreeElection.ClearCachesForTests();
            ReserveCallsLeftOut.WasDrawn = ReserveCallsLeftOut.ComesFirst;
        }

        /// <summary>For each height one validator comes first, the one the casters draw (ProofUtility.GenerateProofs, SortProofs), and none that made the block itself is passed over.</summary>
        [Fact]
        public async Task TheValidatorTheCastersDraw_KnowsThatItComesFirst()
        {
            await NetworkThatEndsTerms();
            ByTheDraw();
            var (self, swept) = (Globals.ValidatorAddress, Globals.ValidatorLivenessSweepComplete);
            var drawn = new HashSet<string>();
            try
            {
                Globals.ValidatorLivenessSweepComplete = true;
                Globals.NetworkValidators.Clear();
                for (var i = 0; i < 40; i++)
                {
                    var h = Globals.LastBlock.Height + 1;
                    await ValidatorSnapshotService.BuildSnapshot(h);
                    var winner = (await ProofUtility.SortProofs(await ProofUtility.GenerateProofs()))!.Address;
                    drawn.Add(winner);
                    Block MadeBy(string validator) => new() { Height = h, PrevHash = Globals.LastBlock.Hash, Hash = Hex(h), Validator = validator };
                    foreach (var s in _seats)
                    {
                        Globals.ValidatorAddress = s.Address;
                        Assert.Equal(s.Address == winner, ReserveCallsLeftOut.ComesFirst(MadeBy("another")));
                        Assert.False(ReserveCallsLeftOut.ComesFirst(MadeBy(s.Address)));
                    }
                    Globals.ValidatorAddress = self;
                    await Apply(h);
                }
                Assert.InRange(drawn.Count, 5, _seats.Count);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorLivenessSweepComplete) = (self, swept);
                ProofUtility.ClearProofGenerationCache();
            }
        }

        /// <summary>A block as this seat makes and signs it for the next height.</summary>
        private static Block SignedBy(Seat maker)
        {
            var (height, prev) = (Globals.LastBlock.Height + 1, Globals.LastBlock.Hash);
            return new Block { Height = height, PrevHash = prev, Hash = Hex(height), Validator = maker.Address, ValidatorSignature = SignatureService.CreateSignature(Hex(height), maker.Key, maker.Pub) };
        }

        private static Transaction LifeWithKey(Seat s, string? key, int at)
        {
            var data = Newtonsoft.Json.Linq.JObject.FromObject(new { ValidatorAddress = s.Address, IPAddress = AddressOf(at), IsS3C = false });
            if (key != null) data["FrostPublicKey"] = key;
            return Signed(s, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, data.ToString(Formatting.None));
        }

        /// <summary>
        /// Three seats of ten make blocks, and the validators' own lists no longer say of them what the casters' does, which is made anew every 500 blocks: their heartbeat has lapsed, or their last ones leave the key out or
        /// write it in capitals, all of which a block may carry. The casters draw them as before. Whoever comes after such a one was not passed over for it. A seat drawn first was, whoever made the block instead.
        /// </summary>
        [Theory]
        [InlineData("lapsed")]
        [InlineData("the key left out")]
        [InlineData("the key in capitals")]
        [InlineData("lapsed, the key in capitals before")]
        public async Task AValidatorTheCastersStillDraw_ThoughItsHeartbeatsSayOtherwise_IsNotTakenInPlaceOfAnother(string how)
        {
            await NetworkThatEndsTerms();
            ByTheDraw();
            var (self, swept, path, v3) = (Globals.ValidatorAddress, Globals.ValidatorLivenessSweepComplete, Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight);
            static string Capitals(Seat s) => "04" + s.Pub[2..].ToUpperInvariant();
            var (quiet, others) = (_seats.Skip(7).ToList(), _seats.Take(7).ToList());
            var (theirs, own) = (0, 0);
            try
            {
                (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight) = (1, 1);
                Globals.ValidatorLivenessSweepComplete = true;
                Globals.NetworkValidators.Clear();
                var last = Globals.LastBlock.Height;
                async Task Beat(IEnumerable<Seat> seats, Func<Seat, string?> key)
                {
                    var beats = seats.Select(s => LifeWithKey(s, key(s), _seats.IndexOf(s))).ToArray();
                    foreach (var beat in beats)
                    {
                        var (taken, why) = await TransactionValidatorService.VerifyTX(beat, false, true, false, null, false, Globals.LastBlock.Height + 1, TimeUtil.GetTime());
                        Assert.True(taken, why);
                    }
                    await Apply(Globals.LastBlock.Height + 1, beats);
                }
                async Task To(long height) { while (Globals.LastBlock.Height < height) await Apply(Globals.LastBlock.Height + 1); }
                await To(last + 199);
                if (how == "lapsed, the key in capitals before") await Beat(quiet, Capitals);
                await To(last + 699);
                await Beat(others, s => s.Pub);
                if (how == "the key left out") await Beat(quiet, _ => null);
                await To(1_500);
                await ValidatorSnapshotService.BuildSnapshot(1_501);
                if (how == "the key in capitals") await Beat(quiet, Capitals);
                await To(last + (how == "lapsed, the key in capitals before" ? 1_205 : 1_005));
                Assert.Equal((10, how.StartsWith("lapsed", StringComparison.Ordinal) ? 7 : 10), (ValidatorSnapshotService.CurrentSnapshot.Count, VBTCValidatorRegistry.GetPublicValidators().Count));
                if (how == "the key left out") Assert.Equal(3, VBTCValidatorRegistry.GetPublicValidators().Count(v => v.FrostPublicKey == ""));
                for (var i = 0; i < 100; i++)
                {
                    var winner = (await ProofUtility.SortProofs(await ProofUtility.GenerateProofs()))!.Address;
                    if (quiet.Any(q => q.Address == winner)) theirs++; else own++;
                    foreach (var s in others)
                    {
                        Globals.ValidatorAddress = s.Address;
                        Assert.Equal(s.Address == winner, ReserveCallsLeftOut.ComesFirst(SignedBy(s.Address == winner ? quiet[i % 3] : _seats.First(m => m.Address == winner))));
                    }
                    Globals.ValidatorAddress = self;
                    await Apply(Globals.LastBlock.Height + 1);
                }
                Assert.True(theirs >= 15 && own >= 40, $"{theirs} {own}");
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorLivenessSweepComplete, Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight) = (self, swept, path, v3);
                ProofUtility.ClearProofGenerationCache();
            }
        }

        /// <summary>An S3C validator is an elector until its exit, but the casters never draw it: nobody passes it over.</summary>
        [Fact]
        public async Task AnS3CValidator_IsNeverPassedOver()
        {
            await NetworkThatEndsTerms();
            ByTheDraw();
            var self = Globals.ValidatorAddress;
            var key = VreeService.LocalKey;
            var s3c = _seats[9];
            async Task<int> TimesFirst()
            {
                var times = 0;
                for (var i = 0; i < 60; i++)
                {
                    Globals.ValidatorAddress = s3c.Address;
                    if (ReserveCallsLeftOut.ComesFirst(new Block { Height = Globals.LastBlock.Height + 1, PrevHash = Globals.LastBlock.Hash, Validator = "another" })) times++;
                    Globals.ValidatorAddress = self;
                    await Apply(Globals.LastBlock.Height + 1);
                }
                return times;
            }
            try
            {
                VreeService.LocalKey = () => (s3c.Address, s3c.Key, s3c.Pub);
                Assert.InRange(await TimesFirst(), 1, 30);
                var beat = Newtonsoft.Json.Linq.JObject.FromObject(new { ValidatorAddress = s3c.Address, IPAddress = "8.8.8.8", FrostPublicKey = s3c.Pub, IsS3C = true });
                await Apply(Globals.LastBlock.Height + 1, Signed(s3c, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, beat.ToString(Newtonsoft.Json.Formatting.None)));
                Assert.Equal(0, await TimesFirst());
            }
            finally { (Globals.ValidatorAddress, VreeService.LocalKey) = (self, key); }
        }

        /// <summary>
        /// Sixty electors over a term, each drawn every hundredth block. Four in a hundred of the draws fail by chance, and the honest committee takes the elector's block at the others, with what a sender gave it to have there. All
        /// of them have thirty blocks counted for a call that no producer had. The misses do not add up: at no time do near two thirds of them hold something against the committee.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BlocksMissedByChance_DoNotAddUpOverATerm(bool given)
        {
            var (r, _) = await AReserveThatPaid();
            const int Electors = 60, Draws = 72;
            var (self, random, held, writes) = (Globals.ValidatorAddress, new Random(7), new int[Draws], Globals.BlockWriteLimitHeight);
            Globals.BlockWriteLimitHeight = 1;
            try
            {
                await WithPeers(async () =>
                {
                    for (var e = 0; e < Electors; e++)
                    {
                        ReserveCallsLeftOut.ResetForTests();
                        (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
                        var drawnAt = 0L;
                        ReserveCallsLeftOut.WasDrawn = b => b.Height == drawnAt;
                        var (payment, call, made) = (new Transaction { Hash = Hex(1_000_000 + e) }, (Transaction?)null, 0L);
                        async Task Renews()
                        {
                            if (call != null && _seconds < made + 2_000) return;
                            (call, made) = (CallsBack(r, payment, _seconds), _seconds);
                            Waits(call);
                            await ReserveCallsLeftOut.PassOnAsync();
                        }
                        void Comes(long h, string by, List<Transaction> has, List<Transaction> mine)
                        {
                            var block = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Validator = by, Transactions = has };
                            Globals.NextValidatorBlock = by == self ? block : new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Validator = self, Transactions = mine };
                            Globals.LastBlock = block;
                            VreeElection.NoteArrival(h - 1, _seconds);
                            VreeElection.NoteArrival(h, _seconds += 12);
                            ReserveCallsLeftOut.SawBlock(block);
                        }
                        var start = Globals.LastBlock.Height + 1;
                        var next = start;
                        await Renews();
                        for (; next < start + 40; next++) Comes(next, "another", new(), new List<Transaction> { call! });
                        Assert.Equal((30, null), (ReserveCallsLeftOut.MostForTests().Blocks, ReserveCallsLeftOut.Proof(0)));
                        var others = given ? new List<Transaction> { CallsBack(r, new Transaction { Hash = Hex(2_000_000 + e) }, _seconds), Recovers(NewReserve(), _seconds) } : new();
                        for (var draw = 0; draw < Draws; draw++)
                        {
                            drawnAt = next += 100;
                            _seconds += 1_188;
                            await Renews();
                            _seconds += 60;
                            var fails = random.Next(100) < 4;
                            Comes(drawnAt, fails ? "another" : self, fails ? new() : others, new());
                            if (ReserveCallsLeftOut.Proof(start) != null) held[draw]++;
                        }
                    }
                });
            }
            finally { Globals.BlockWriteLimitHeight = writes; }
            Assert.True(held.Sum() > 0 && held.Max() * 3 < Electors, string.Join(" ", held));
        }

        /// <summary>
        /// The producers of all blocks lack a call that this node has, whatever kept it from them: its sender, or this node's own line, which sent it to nobody though it took it for sent. An honest committee takes this node's
        /// block when it is drawn, and the call is in the chain, so nothing is held against it. One that takes another's then is held to it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACallTheProducersNeverGet_IsHeldAgainstNoCommitteeThatTakesTheBlockOfWhoIsDrawn(bool honest)
        {
            var (r, _) = await AReserveThatPaid();
            ByTheDraw();
            var (self, first, carried, proofs, most, passed) = (Globals.ValidatorAddress, Globals.LastBlock.Height + 1, 0, 0, 0, false);
            Transaction? call = null;
            await WithPeers(async () =>
            {
                for (var h = first; h < first + 300; h++)
                {
                    call ??= CallsBack(r, new Transaction { Hash = Hex(h) }, _seconds);
                    var mine = new Block { Height = h, PrevHash = Globals.LastBlock.Hash, Hash = "own" + h, Validator = self, Transactions = new List<Transaction> { Waits(call) } };
                    Globals.NextValidatorBlock = mine;
                    await Apply(h);
                    VreeElection.NoteArrival(h, _seconds += 12);
                    var another = new Block { Height = h, PrevHash = mine.PrevHash, Hash = Globals.LastBlock.Hash, Validator = "another", Transactions = new List<Transaction>() };
                    var drawn = ReserveCallsLeftOut.ComesFirst(another);
                    passed |= drawn;
                    ReserveCallsLeftOut.SawBlock(honest && drawn ? mine : another);
                    if (honest && drawn) (call, carried) = (null, carried + 1);
                    await ReserveCallsLeftOut.PassOnAsync();
                    most = Math.Max(most, ReserveCallsLeftOut.MostForTests().Blocks);
                    if (ReserveCallsLeftOut.Proof(0) != null) proofs++;
                    if (honest) continue;
                    Assert.Equal(passed && most == ReserveCallsLeftOut.Needed, ReserveCallsLeftOut.Proof(0) != null);
                    if (proofs > 0) break;
                }
            });
            if (honest) Assert.InRange(carried, 5, 100);
            Assert.Equal(honest ? 0 : 1, proofs);
        }

        /// <summary>
        /// That it was passed over is one block's: taken back with it, and not held against a committee that came later. A block of this node's that the committee takes ends it, as an honest one takes the next
        /// after one it missed by chance.
        /// </summary>
        [Fact]
        public async Task HavingBeenPassedOver_LastsUntilABlockOfItsOwnIsTaken()
        {
            var (r, stolen) = await AReserveThatPaid();
            var (call, first, drawnAt) = (CallsBack(r, stolen, _seconds), Globals.LastBlock.Height + 1, 0L);
            ReserveCallsLeftOut.WasDrawn = b => b.Height == drawnAt;
            const string Proof = "30 of its blocks left out a reserve's CallBack()";
            await WithPeers(async () =>
            {
                await Without(first + 45, _ => call);
                Assert.Equal((30, null), (ReserveCallsLeftOut.MostForTests().Blocks, ReserveCallsLeftOut.Proof(0)));
                drawnAt = first + 46;
                await Without(first + 46, _ => null, seconds: _ => 1);                             // hurried on, before this node had a block of its own
                Assert.Equal(Proof, ReserveCallsLeftOut.Proof(0));
                await TakesThisNodes();
                Assert.Null(ReserveCallsLeftOut.Proof(0));
                drawnAt = first + 48;
                await Without(first + 48, _ => call);
                Assert.Equal(Proof, ReserveCallsLeftOut.Proof(0));
                await Without(first + 48 + 35, _ => call);
                Assert.Equal(Proof, ReserveCallsLeftOut.Proof(first + 48));
                Assert.Null(ReserveCallsLeftOut.Proof(first + 49));                                // though it has left the call out of thirty as well
                drawnAt = 0;
                ReserveCallsLeftOut.SawBlock(new Block { Height = first + 48, PrevHash = Hex(first + 47), Hash = "another", Transactions = new List<Transaction>() });
                await Without(first + 48 + 70, _ => call);
                Assert.Equal((30, null), (ReserveCallsLeftOut.MostForTests().Blocks, ReserveCallsLeftOut.Proof(0)));
            });
        }

        /// <summary>The committee takes a block of this node's, which has these calls.</summary>
        private async Task TakesThisNodes(List<Transaction>? with = null)
        {
            var h = Globals.LastBlock.Height + 1;
            await RunCommittee(h, _ => _seats, Honest);
            var own = new Block { Height = h, PrevHash = Globals.LastBlock.PrevHash, Hash = Globals.LastBlock.Hash, Validator = Globals.ValidatorAddress, Transactions = with ?? new List<Transaction>() };
            Globals.NextValidatorBlock = own;
            ReserveCallsLeftOut.SawBlock(own);
        }

        /// <summary>
        /// A committee gives calls of its own to all, so that the blocks of honest validators are full of them, and takes those that have the owner's not among them. That makes up for nothing while the call waits.
        /// It does when that block had room for it, and when it does not wait here any more: nobody else's calls can make a block missed by chance last.
        /// </summary>
        [Theory]
        [InlineData("full", true)]
        [InlineData("one short of full", false)]
        [InlineData("full, and the call has gone", false)]
        [InlineData("full, and the call has lapsed", false)]
        public async Task ABlockOfItsOwnThatWasFull_MakesUpForNothingWhileTheCallWaits(string own, bool stillPassedOver)
        {
            var (r, stolen) = await AReserveThatPaid();
            var call = CallsBack(r, stolen, own.EndsWith("lapsed") ? _seconds - 3_600 + 48 * 12 : _seconds);
            await WithPeers(async () =>
            {
                await Without(Globals.LastBlock.Height + 40, _ => call);
                Assert.NotNull(ReserveCallsLeftOut.Proof(0));
                if (own.EndsWith("gone")) { TransactionData.GetPool().DeleteManySafe(x => x.Hash == call.Hash); CandidateFacts.Forget(call.Hash); }
                if (own.EndsWith("lapsed")) _seconds += 10 * 12;
                await TakesThisNodes(Enumerable.Range(0, own.StartsWith("full") ? ReserveCallsLeftOut.Crowded : ReserveCallsLeftOut.Crowded - 1).Select(_ => Recovers(NewReserve(), _seconds)).ToList());
                Assert.Equal((own, stillPassedOver), (own, ReserveCallsLeftOut.Proof(0) != null));
            });
        }

        /// <summary>A call this node has no more, or has only just got, says nothing about a block it was passed over for.</summary>
        [Theory]
        [InlineData("waits", true)]
        [InlineData("has gone", false)]
        [InlineData("has just come", false)]
        public async Task HavingBeenPassedOver_IsForWhatWaited(string call, bool counts)
        {
            var (r, stolen) = await AReserveThatPaid();
            var (tx, first, drawnAt) = (CallsBack(r, stolen, _seconds), Globals.LastBlock.Height + 1, 0L);
            ReserveCallsLeftOut.WasDrawn = b => b.Height == drawnAt;
            await WithPeers(async () =>
            {
                await Without(first + 45, _ => tx);
                if (call != "waits") { TransactionData.GetPool().DeleteManySafe(x => x.Hash == tx.Hash); CandidateFacts.Forget(tx.Hash); }
                if (call == "has just come") { _came.Clear(); Waits(tx); }
                drawnAt = first + 46;
                await Without(first + 46, _ => null);
                Assert.Equal((call, counts), (call, ReserveCallsLeftOut.Proof(0) != null));
            });
        }

        /// <summary>The seat the draw gives for a height: whichever says that it comes first.</summary>
        private Seat? First(long h)
        {
            var self = Globals.ValidatorAddress;
            try
            {
                foreach (var s in _seats)
                {
                    Globals.ValidatorAddress = s.Address;
                    if (ReserveCallsLeftOut.ComesFirst(new Block { Height = h, PrevHash = Hex(h - 1), Validator = "another" })) return s;
                }
                return null;
            }
            finally { Globals.ValidatorAddress = self; }
        }

        /// <summary>
        /// The committee knows the draw. A block for whose height an honest validator comes first it gives out a second after the one before, any other after a longer wait: twelve seconds a block in all, so nobody
        /// calls it slow. It is held to what it leaves out as any other.
        /// </summary>
        [Fact]
        public async Task ACommitteeThatHurriesWhenAnHonestValidatorIsDrawn_IsHeldToItToo()
        {
            var (r, stolen) = await AReserveThatPaid();
            ByTheDraw();
            var honest = _seats.Skip(5).Select(s => s.Address).ToHashSet();
            var (from, made) = (Globals.LastBlock.Height, 0L);
            Transaction? call = null;
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await WithPeers(async () =>
            {
                while (Globals.LastBlock.Height < from + 300 && ReserveCallsLeftOut.Proof(0) == null)
                {
                    if (call == null || _seconds > made + 3_000) (call, made) = (CallsBack(r, stolen, _seconds), _seconds);
                    var h = Globals.LastBlock.Height + 1;
                    var hurries = honest.Contains(First(h)!.Address);
                    await Without(h, _ => hurries ? null : call, due, seconds: _ => hurries ? 1 : 23); // no validator has a block of its own ready within the second
                }
            });
            Assert.NotNull(HeldAgainst());
            Assert.Null(Finality.CommitteeStopsFinality(Globals.LastBlock.Height));
        }

        /// <summary>
        /// The committee carries no heartbeat but its own for as long as the registry looks back, before the thief pays: the list the draw is made from has nobody else then. Each seat may still make a block, and counts itself in.
        /// </summary>
        [Fact]
        public async Task ACommitteeThatLeftHeartbeatsOut_IsHeldToTheDrawToo()
        {
            await NetworkThatEndsTerms();
            ByTheDraw();
            var from = Globals.LastBlock.Height;
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            for (var next = from + 1; next <= from + 1_001; next++)
                if (next % 100 != 7) await RunCommittee(next, _ => _seats, Honest, due: due);
                else
                {
                    await Apply(next, _seats.Take(5).Select((s, i) => Life(s, ip: AddressOf(i))).ToArray());
                    VreeElection.NoteArrival(next, _seconds += 12);
                }
            Assert.Equal(Office.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), VBTCValidatorRegistry.GetPublicValidators().Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal));
            Assert.Null(ProofUtility.ProducerIneligibility(Globals.ValidatorAddress, Globals.LastBlock.Height + 1));
            _seconds = Math.Max(_seconds, TimeUtil.GetTime());
            (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
            VreeElection.NoteArrival(Globals.LastBlock.Height, _seconds);
            var (r, paid, made) = (NewReserve(), Globals.LastBlock.Height, 0L);
            Transaction? call = null;
            await WithPeers(async () =>
            {
                while (Globals.LastBlock.Height < paid + 200 && ReserveCallsLeftOut.Proof(0) == null)
                {
                    if (call == null || _seconds > made + 3_000) (call, made) = (CallsBack(r, new Transaction { Hash = Hex(1) }, _seconds), _seconds);
                    await Without(Globals.LastBlock.Height + 1, _ => call, due);
                }
            });
            Assert.NotNull(HeldAgainst());
        }

        // ── What counts, and what does not ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Twice as many blocks as it takes are without a call that this node has in its pool, and the committee is blamed only where it could have had the
        /// call in them: the call was in this node's own block for the height and on the same parent, was passed on, and long enough before; this node
        /// was at the tip, knows when it took the blocks, and did not take them in passing.
        /// </summary>
        [Theory]
        [InlineData("left out", true)]
        [InlineData("not in the own block", false)]                                                // it is not valid, or has no room
        [InlineData("the own block is for another height", false)]
        [InlineData("the own block is on another parent", false)]
        [InlineData("the block is this node's own", false)]
        [InlineData("passed on to nobody", false)]
        [InlineData("not in the pool any more", false)]
        [InlineData("this node is behind", false)]
        [InlineData("this node has no peers", false)]
        [InlineData("blocks taken in passing", false)]
        [InlineData("carried now and then", false)]
        [InlineData("another call for it carried", false)]
        public async Task ACommitteeIsBlamed_OnlyForWhatItCouldHaveCarried(string what, bool blamed)
        {
            var (r, stolen) = await AReserveThatPaid();
            var call = CallsBack(r, stolen, _seconds);
            var another = CallsBack(r, stolen, _seconds + 1);
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            if (what == "passed on to nobody") ReserveCallsLeftOut.Send = _ => Task.FromResult(false);
            var until = Globals.LastBlock.Height + 3 + 2 * ReserveCallsLeftOut.Needed;
            var peers = what switch { "this node is behind" => Enumerable.Repeat(until + 10, 5), "this node has no peers" => Array.Empty<long>(), _ => Enumerable.Repeat(1L, 5) };
            await WithPeers(peers.ToList(), async () =>
            {
                while (Globals.LastBlock.Height < until)
                {
                    var h = Globals.LastBlock.Height + 1;
                    Globals.NextValidatorBlock = new Block
                    {
                        Height = what == "the own block is for another height" ? h - 1 : h, Hash = what == "the block is this node's own" ? Hex(h) : "own" + h,
                        PrevHash = what == "the own block is on another parent" ? Hex(h) : Hex(h - 1),
                        Transactions = what == "not in the own block" ? new List<Transaction>() : new List<Transaction>() { what == "not in the pool any more" ? call : Waits(call) },
                    };
                    await RunCommittee(h, _ => _seats, Honest, due: due, seconds: _ => what == "blocks taken in passing" ? 1 : 12);
                    var carried = what == "carried now and then" && h % 25 == 0 ? call : what == "another call for it carried" && h % 25 == 0 ? another : null;
                    ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = carried == null ? new List<Transaction>() : new List<Transaction>() { carried } });
                    await ReserveCallsLeftOut.PassOnAsync();
                }
            });
            Assert.Equal((what, blamed), (what, HeldAgainst() != null));
        }

        /// <summary>
        /// The honest histories the limit was taken from: of the 25 calls on both networks one was left out by fifteen blocks from half a minute after it was made. Twice that
        /// is blamed, one block fewer is not. It takes under half of the fifty blocks a Recover() is valid for.
        /// </summary>
        [Fact]
        public async Task ThirtyBlocksAreNeeded_AndTheyCountFromHalfAMinuteAfterTheCallWasPassedOn()
        {
            var (r, stolen) = await AReserveThatPaid();
            var (call, due) = (CallsBack(r, stolen, _seconds), new List<(FinalityVotePool.Received Vote, long At)>());
            var first = Globals.LastBlock.Height + 1;
            await WithPeers(async () =>
            {
                await Without(first, _ => call, due);
                Assert.Equal(new[] { call.Hash }, _passedOn);
                await Without(first + 3 + 15, _ => call, due);
                Assert.Null(HeldAgainst());
                await Without(first + 3 + 29, _ => call, due);                                     // the first three came too soon after it was sent
                Assert.Null(HeldAgainst());
                await Without(first + 3 + 30, _ => call, due);
                Assert.Equal("30 of its blocks left out a reserve's CallBack()", HeldAgainst());
                Assert.Equal(Enumerable.Repeat(call.Hash, 1 + 33 / 5), _passedOn);                     // as it came, and again every minute that blocks have it not
                Assert.True((3 + 30) * 12 < 600);

                // Once a block has it there is nothing left against the committee.
                await Without(first + 3 + 31, _ => null, due, carried: _ => call);
                Assert.Null(HeldAgainst());
            });
        }

        /// <summary>A committee is not charged with what the one before it left out, and a block this node took back is not counted.</summary>
        [Fact]
        public async Task OnlyTheBlocksOfTheCommitteeInOffice_ThatAreOnThisChain_Count()
        {
            var (r, stolen) = await AReserveThatPaid();
            var call = CallsBack(r, stolen, _seconds);
            var first = Globals.LastBlock.Height + 1;
            await WithPeers(async () =>
            {
                await Without(first + 3 + 30, _ => call);
                Assert.NotNull(ReserveCallsLeftOut.Proof(first + 4));
                Assert.Null(ReserveCallsLeftOut.Proof(first + 5));                                  // the committee took office a block later
                var tip = Globals.LastBlock;
                ReserveCallsLeftOut.SawBlock(new Block { Height = tip.Height - 5, PrevHash = Hex(tip.Height - 6), Hash = "another", Transactions = new List<Transaction>() });
                Assert.Null(ReserveCallsLeftOut.Proof(0));
            });
        }

        /// <summary>
        /// An owner who signs a new call while the last one is good is not set back by it, however often that is: producers had the one or the other all
        /// the while. After a call that lapsed the next one counts only once they had it for half a minute.
        /// </summary>
        [Fact]
        public async Task ACallMadeAnew_CountsOnWithTheOneBefore_UnlessThatHadLapsed()
        {
            var (r, _) = await AReserveThatPaid();
            var (first, due) = (Globals.LastBlock.Height + 1, new List<(FinalityVotePool.Received Vote, long At)>());
            await WithPeers(async () =>
            {
                await Without(first + 3 + 30, _ => Recovers(r, _seconds), due);                    // a new one for every block
                Assert.Equal("30 of its blocks left out a reserve's Recover()", HeldAgainst());
                Assert.Equal(34, _passedOn.Count);

                ReserveCallsLeftOut.SawBlock(new Block { Height = Globals.LastBlock.Height, PrevHash = "", Hash = "", Transactions = new List<Transaction> { Recovers(r, _seconds) } });
                Assert.Null(HeldAgainst());
                TransactionData.GetPool().DeleteAllSafe();                                             // it left the pool with that block
                first = Globals.LastBlock.Height + 1;
                await Without(first + 100, _ => Recovers(r, _seconds - 595), due);                 // each lapses before the next block
                Assert.Null(HeldAgainst());
            });
        }

        /// <summary>The new call comes after this node has made its own block for the height, as it mostly does: that block has the one before, and the count goes on.</summary>
        [Fact]
        public async Task ACallThatComesOnceTheOwnBlockIsMade_CountsOnWithTheOneInIt()
        {
            var (r, _) = await AReserveThatPaid();
            var (first, due) = (Globals.LastBlock.Height + 1, new List<(FinalityVotePool.Received Vote, long At)>());
            var newest = Waits(Recovers(r, _seconds));
            await WithPeers(async () =>
            {
                await Without(first + 3 + 30, _ =>
                {
                    var inTheOwn = newest;
                    newest = Waits(Recovers(r, _seconds + 5));
                    return inTheOwn;
                }, due);
            });
            Assert.Equal("30 of its blocks left out a reserve's Recover()", HeldAgainst());
            Assert.Equal(newest.Hash, _passedOn[^1]);
        }

        /// <summary>
        /// Fifty other reserves ask for a recovery at every block, each about to lapse, or one of them for a thousand payments back, and none is ever carried. They do not keep this node from passing the owner's
        /// call on, nor from counting the blocks without it.
        /// </summary>
        [Theory]
        [InlineData(50)]
        [InlineData(1)]
        public async Task CallsOfManyOthers_DoNotKeepTheOwnersFromBeingPassedOn(int many)
        {
            var (r, stolen) = await AReserveThatPaid();
            var others = Enumerable.Range(0, many).Select(_ => NewReserve()).ToList();
            var call = CallsBack(r, stolen, _seconds);
            if (many == 1)
                foreach (var i in Enumerable.Range(0, 1_000)) Waits(CallsBack(others[0], new Transaction { Hash = $"{i:x64}" }, _seconds));
            var first = Globals.LastBlock.Height + 1;
            await WithPeers(async () =>
            {
                for (var h = first; h <= first + 3 + 30 + others.Count / ReserveCallsLeftOut.PassedOnATurn; h++) // one of each is passed on in turn
                {
                    var theirs = many == 1 ? new List<Transaction>() : others.Select(x => Waits(Recovers(x, _seconds - 590))).ToList();
                    Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Transactions = theirs.Append(Waits(call)).ToList() };
                    Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                    await ReserveCallsLeftOut.PassOnAsync();                                       // every five seconds
                    VreeElection.NoteArrival(h, _seconds += 12);
                    ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = new List<Transaction>() });
                }
            });
            Assert.Equal("30 of its blocks left out a reserve's CallBack()", ReserveCallsLeftOut.Proof(0));
        }

        /// <summary>
        /// Blocks that another call may have had no room in do not count as those that had: one with as many calls as may fill the part kept for them, of either kind, and one whose own calls of
        /// the reserve leave it too little for the fee.
        /// </summary>
        [Theory]
        [InlineData("CallBack()", "a call fewer than fills it", true)]
        [InlineData("CallBack()", "full of CallBack()s", false)]
        [InlineData("CallBack()", "full of Recover()s", false)]
        [InlineData("Recover()", "full of CallBack()s", false)]
        [InlineData("Recover()", "a call fewer than fills it", true)]
        [InlineData("Recover()", "full of Recover()s", false)]
        [InlineData("CallBack()", "others of the reserve's own", true)]
        [InlineData("CallBack()", "others of the reserve's own, that take what it has", false)]
        [InlineData("CallBack()", "others of the reserve's own, beside the half VFX it must keep", false)]
        [InlineData("Recover()", "others of the reserve's own, beside the half VFX it must keep", true)]     // it goes before those, or whoever has the reserve's key would excuse every block by one of them
        [InlineData("CallBack()", "none, and the reserve has too little for one", false)]
        [InlineData("CallBack()", "none, and the reserve holds the least a block leaves it", true)]        // whoever has its key can bring it down to that
        [InlineData("Recover()", "none, and the reserve holds the least a block leaves it", true)]
        public async Task ABlockThatMayHaveHadNoRoomForTheCall_DoesNotCount(string call, string carried, bool counts)
        {
            var (r, stolen) = await AReserveThatPaid();
            var owners = call == "Recover()" ? Recovers(r, _seconds) : CallsBack(r, stolen, _seconds);
            var account = StateData.GetSpecificAccountStateTrei(r.Vault.Address)!;
            if (carried.EndsWith("too little for one")) account.Balance = 0.009M;
            if (carried.EndsWith("a block leaves it")) account.Balance = TransactionValidatorService.CallBackRest;
            if (carried.EndsWith("take what it has")) account.Balance = 0.5M + 2 * owners.Fee + 0.0099M;
            if (carried.EndsWith("it must keep")) account.Balance = 0.5M;
            StateData.GetAccountStateTrei().UpdateSafe(account);
            Transaction Another(Reserve of) => CallsBack(of, new Transaction { Hash = Guid.NewGuid().ToString("N") });
            var theirs = carried.StartsWith("none") ? new List<Transaction>()
                : carried.StartsWith("others of") ? Enumerable.Range(0, 2).Select(_ => Another(r)).ToList()
                : Enumerable.Range(0, carried.StartsWith("full") ? ReserveCallsLeftOut.Crowded : ReserveCallsLeftOut.Crowded - 1).Select(_ => NewReserve())
                    .Select(x => carried == "full of CallBack()s" ? Another(x) : Recovers(x)).ToList();
            var first = Globals.LastBlock.Height + 1;
            await WithPeers(async () =>
            {
                for (var h = first; h <= first + 3 + 30; h++)
                {
                    Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Transactions = new List<Transaction> { Waits(owners) } };
                    await ReserveCallsLeftOut.PassOnAsync();
                    Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                    VreeElection.NoteArrival(h, _seconds += 12);
                    ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = theirs });
                }
            });
            Assert.Equal((call, carried, counts), (call, carried, ReserveCallsLeftOut.Proof(0) != null));
        }

        /// <summary>What is kept has an end, and the reserve that asks for the most makes room: a flood of one does not push out what is counted for another.</summary>
        [Fact]
        public async Task TheCallsKept_HaveAnEnd_AndTheReserveWithTheMostMakesRoom()
        {
            var (r, stolen) = await AReserveThatPaid();
            var (call, flood) = (CallsBack(r, stolen, _seconds), NewReserve());
            await WithPeers(async () =>
            {
                var first = Globals.LastBlock.Height + 1;
                await Without(first + 10, _ => call);
                Assert.Equal((7, 7, 1), ReserveCallsLeftOut.MostForTests());
                var payments = Enumerable.Range(0, ReserveCallsLeftOut.MostKept + 500).Select(i => new Transaction
                {
                    FromAddress = flood.Vault.Address, TransactionType = TransactionType.RESERVE, Timestamp = _seconds, Hash = "flood" + i,
                    Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = $"{i:x64}" }),
                }).ToList();
                foreach (var tx in payments) ReserveCallsLeftOut.Arrived(tx, TransactionData.GetPool());
                Assert.Equal((7, 7, ReserveCallsLeftOut.MostKept), ReserveCallsLeftOut.MostForTests());
                await Without(first + 3 + 30, _ => call);
                Assert.Equal("30 of its blocks left out a reserve's CallBack()", ReserveCallsLeftOut.Proof(0));
            });
        }

        /// <summary>
        /// A call that lapsed and that nobody made anew keeps no place from a new one, however many reserves left one: at once when no block is counted for it, else an hour later. Until then its
        /// count stays, for the owner to go on with.
        /// </summary>
        [Theory]
        [InlineData("each lapsed before a block counted", true)]
        [InlineData("one with blocks counted lapsed over an hour ago", true)]
        [InlineData("one with blocks counted lapsed a minute ago", false)]
        public async Task CallsThatLapsed_MakeRoomForNewOnes(string kept, bool makesRoom)
        {
            var (r, stolen) = await AReserveThatPaid();
            await WithPeers(async () =>
            {
                var counted = kept.StartsWith("one");
                var call = CallsBack(r, stolen, _seconds);
                if (counted) await Without(Globals.LastBlock.Height + 11, _ => call);
                Assert.Equal(counted ? 7 : 0, ReserveCallsLeftOut.MostForTests().Blocks >= 7 ? 7 : 0);
                if (counted) _seconds = call.Timestamp + Globals.MaxTxAgeSeconds + (makesRoom ? 3_660 : 60);

                // As many as are kept, each of another reserve.
                var others = Enumerable.Range(0, ReserveCallsLeftOut.MostKept - (counted ? 1 : 0)).Select(i => new Transaction
                {
                    FromAddress = "xRBXother" + i, TransactionType = TransactionType.RESERVE, Timestamp = _seconds - (counted ? 0 : Globals.MaxTxAgeSeconds + 1), Hash = "other" + i,
                    Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = $"{i:x64}" }),
                }).ToList();
                StateData.GetAccountStateTrei().InsertBulk(others.Select(o => new AccountStateTrei { Key = o.FromAddress, Balance = 1M }));
                foreach (var tx in others) ReserveCallsLeftOut.Arrived(tx, TransactionData.GetPool());
                Assert.Equal(ReserveCallsLeftOut.MostKept, ReserveCallsLeftOut.MostForTests().Kept);

                var (late, payment) = (NewReserve(), new Transaction { Hash = Guid.NewGuid().ToString("N") });
                ReserveTransactions.SaveReserveTx(new ReserveTransactions { Hash = payment.Hash, FromAddress = late.Vault.Address, ToAddress = late.Payee.Address, Amount = 1M, TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending, ConfirmTimestamp = _seconds + 80_000 });
                var anew = Waits(CallsBack(late, payment, _seconds));                              // a Recover() has its place before any CallBack()
                await ReserveCallsLeftOut.PassOnAsync();
                Assert.Equal((kept, makesRoom), (kept, _passedOn.Contains(anew.Hash)));
                Assert.Equal(ReserveCallsLeftOut.MostKept, ReserveCallsLeftOut.MostForTests().Kept);
                Assert.Equal(!makesRoom, ReserveCallsLeftOut.MostForTests().Blocks > 0);

                var goesOn = makesRoom ? anew : CallsBack(r, stolen, _seconds);
                await Without(Globals.LastBlock.Height + (makesRoom ? 33 : 29), _ => goesOn);       // from the start it takes 33
                Assert.Equal("30 of its blocks left out a reserve's CallBack()", ReserveCallsLeftOut.Proof(0));
            });
        }

        /// <summary>
        /// Whoever has the reserve's key can ask for thousands of payments back. What came before them stays, and so does a Recover() that comes after: it is passed on at the next turn, and the
        /// blocks without it count.
        /// </summary>
        [Theory]
        [InlineData("a Recover() that comes after them")]
        [InlineData("a CallBack() that came before them")]
        public async Task ThousandsOfCallsOfTheSameReserve_DoNotPushOutTheOwners(string what)
        {
            var (r, stolen) = await AReserveThatPaid();
            await WithPeers(async () =>
            {
                var owners = what.Contains("Recover()") ? Recovers(r, _seconds) : CallsBack(r, stolen, _seconds);
                void Flood(string of)
                {
                    foreach (var i in Enumerable.Range(0, ReserveCallsLeftOut.MostKept + 100))
                        ReserveCallsLeftOut.Arrived(new Transaction { FromAddress = r.Vault.Address, TransactionType = TransactionType.RESERVE, Timestamp = _seconds, Hash = of + i, Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = of + $"{i:x32}" }) }, TransactionData.GetPool());
                }
                if (what.Contains("after them")) Flood("a");
                Waits(owners);
                if (what.Contains("before them")) Flood("a");
                await ReserveCallsLeftOut.PassOnAsync();
                Assert.Contains(owners.Hash, _passedOn);
                Flood("b");
                await Without(Globals.LastBlock.Height + 3 + 30, _ => owners);
                Assert.Equal(what.Contains("Recover()") ? "30 of its blocks left out a reserve's Recover()" : "30 of its blocks left out a reserve's CallBack()", ReserveCallsLeftOut.Proof(0));
            });
        }

        /// <summary>
        /// A committee that fills every block with a few calls of its own, so that each may have had no room for another, is held to it after an hour of them; the owner signs anew in between. With
        /// others of the same reserve among them a CallBack() waits its turn, as its key may have sent thousands: a Recover() goes before those. Nor does it help to fill the
        /// electors' pools too, so that the call is in few of the blocks they make themselves, down to every tenth; with fewer it takes longer.
        /// </summary>
        [Theory]
        [InlineData("CallBack()", "a Recover() in each", 1, 300)]
        [InlineData("CallBack()", "26 plain CallBack()s in each", 1, 300)]
        [InlineData("Recover()", "three Recover()s in each", 1, 300)]
        [InlineData("CallBack()", "a Recover() in each, and now and then one of the reserve's", 1, null)]
        [InlineData("Recover()", "three Recover()s in each, and now and then one of the reserve's", 1, 300)]
        [InlineData("CallBack()", "a Recover() in each", 10, 301)]
        [InlineData("Recover()", "three Recover()s in each", 10, 301)]
        [InlineData("Recover()", "three Recover()s in each", 13, 378)]
        public async Task ACommitteeThatFillsItsBlocksWithOtherCalls_IsHeldToItAfterAnHour(string call, string carries, int inOwnEvery, int? after)
        {
            var prior = Globals.BlockWriteLimitHeight;
            Globals.BlockWriteLimitHeight = 1;
            try
            {
                var (r, stolen) = await AReserveThatPaid();
                Transaction Other(Reserve of)
                {
                    var payment = new Transaction { Hash = Guid.NewGuid().ToString("N") };
                    ReserveTransactions.SaveReserveTx(new ReserveTransactions { Hash = payment.Hash, FromAddress = of.Vault.Address, ToAddress = of.Payee.Address, Amount = 1M, TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending });
                    return CallsBack(of, payment);
                }
                var own = NewReserve();
                var theirs = carries.StartsWith("a Recover()") ? new List<Transaction> { Recovers(own) }
                    : carries.StartsWith("26") ? Enumerable.Range(0, 26).Select(_ => Other(own)).ToList()
                    : Enumerable.Range(0, 3).Select(_ => Recovers(NewReserve())).ToList();
                var ofTheReserve = Other(r);
                var first = Globals.LastBlock.Height + 1;
                Transaction? owners = null;
                int? took = null;
                await WithPeers(Enumerable.Repeat(1L, 5).ToList(), async () =>
                {
                    for (var h = first; h < first + 450 && took == null; h++)
                    {
                        if ((h - first) % 20 == 0) Waits(owners = call == "Recover()" ? Recovers(r, _seconds) : CallsBack(r, stolen, _seconds));
                        await ReserveCallsLeftOut.PassOnAsync();
                        Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Transactions = (h - first - 3) % inOwnEvery == 0 ? new List<Transaction> { owners! } : new List<Transaction>() };
                        Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                        VreeElection.NoteArrival(h, _seconds += 12);
                        ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = carries.Contains("now and then") && (h - first) % 200 == 0 ? theirs.Append(ofTheReserve).ToList() : theirs });
                        if (ReserveCallsLeftOut.Proof(0) != null) took = (int)(h - first - 3) + 1;     // since the first that counts
                    }
                });
                Assert.Equal((after, after == null ? null : $"300 of its blocks left out a reserve's {call}"), (took, ReserveCallsLeftOut.Proof(0)));
                Assert.Null(ReserveCallsLeftOut.Proof(first + 100));                               // a committee in office since then
            }
            finally { Globals.BlockWriteLimitHeight = prior; }
        }

        /// <summary>
        /// A committee that fills its blocks and makes them in bursts, a second apart after a wait of nearly five minutes, stays within the time a slow one is judged by, and only the first of each burst is judged for
        /// what it left out. Those between two such count too: after three hundred there is a proof, within a third of the 21 hours.
        /// </summary>
        [Theory]
        [InlineData("Recover()", 295, 5)]
        [InlineData("Recover()", 280, 5)]
        [InlineData("CallBack()", 295, 5)]
        public async Task FullBlocksInBursts_AreCountedToo(string call, int wait, int burst)
        {
            await NetworkThatEndsTerms();
            _seconds = Math.Max(_seconds, TimeUtil.GetTime());
            (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
            ReserveCallsLeftOut.WasDrawn = _ => true;
            var (r, bad, h) = (NewReserve(), NewReserve(), Globals.LastBlock.Height);
            var payment = new Transaction { Hash = Guid.NewGuid().ToString("N") };
            var theirs = Enumerable.Range(0, ReserveCallsLeftOut.Crowded).Select(_ => CallsBack(bad, new Transaction { Hash = Guid.NewGuid().ToString("N") }, _seconds)).ToList();
            VreeElection.NoteArrival(h, _seconds);
            var (began, blocks, slowest) = (_seconds, 0, 0L);
            Transaction? owners = null;
            await WithPeers(Enumerable.Repeat(1L, 5).ToList(), async () =>
            {
                while (_seconds - began < 21 * 3_600 && ReserveCallsLeftOut.Proof(0) == null)
                {
                    Globals.NextValidatorBlock = new Block { Height = h + 1, PrevHash = Hex(h), Hash = "own" + (h + 1), Transactions = owners != null && _seconds < SameBlockDebitGuard.CallLapsesAt(owners) ? new List<Transaction> { owners } : new List<Transaction>() };
                    for (var end = _seconds + wait; _seconds < end; _seconds++)
                    {
                        if ((_seconds - began) % 300 == 0) owners = Waits(call == "Recover()" ? Recovers(r, _seconds) : CallsBack(r, payment, _seconds));
                        if (_seconds % 5 == 0) await ReserveCallsLeftOut.PassOnAsync();
                    }
                    for (var i = 0; i < burst; i++, blocks++)
                    {
                        h++;
                        if (i > 0) _seconds++;
                        Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                        VreeElection.NoteArrival(h, _seconds);
                        ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = theirs });
                        if (blocks > TermEnd.SlowBlocks) slowest = Math.Max(slowest, TermEnd.LastBlocksTook(h) ?? 0);
                    }
                }
            });
            _output.WriteLine($"{call}, {burst} blocks after a wait of {wait} s: a proof after {(_seconds - began) / 60} minutes");
            Assert.InRange(slowest, 1, TermEnd.SlowSeconds);
            Assert.Equal($"300 of its blocks left out a reserve's {call}", ReserveCallsLeftOut.Proof(0));
            Assert.Null(ReserveCallsLeftOut.Proof(h - 200));                                       // a committee in office for the last two hundred answers for those alone
            Assert.InRange(_seconds - began, 0, 7 * 3_600);
        }

        /// <summary>
        /// The hour is one in which producers had the call all the while. The sender of a call lets it lapse and signs anew much later, twice: the blocks meanwhile, in which none could be, count for nothing.
        /// </summary>
        [Fact]
        public async Task BlocksWhileNoneHadTheCall_AreNotInTheHour()
        {
            await NetworkThatEndsTerms();
            _seconds = Math.Max(_seconds, TimeUtil.GetTime());
            (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
            ReserveCallsLeftOut.WasDrawn = _ => true;
            var (r, first) = (NewReserve(), Globals.LastBlock.Height + 1);
            var crowd = Enumerable.Range(0, ReserveCallsLeftOut.Crowded).Select(_ => Recovers(NewReserve())).ToList();
            Transaction? call = null;
            await WithPeers(Enumerable.Repeat(1L, 5).ToList(), async () =>
            {
                for (var h = first; h < first + 260; h++)
                {
                    if ((h - first) % 120 == 0) Waits(call = Recovers(r, _seconds));                // good for fifty blocks
                    await ReserveCallsLeftOut.PassOnAsync();
                    Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Transactions = (h - first) % 120 is 5 or 15 ? new List<Transaction> { call! } : new List<Transaction>() };
                    Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                    VreeElection.NoteArrival(h, _seconds += 12);
                    ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = crowd });
                }
            });
            Assert.Equal((0, 3 * (1 + 10)), (ReserveCallsLeftOut.MostForTests().Blocks, ReserveCallsLeftOut.MostForTests().All));
        }

        /// <summary>Nor is it, when the block after such a time is taken back and another is taken in its place.</summary>
        [Fact]
        public async Task ABlockTakenAgainAfterNoneHadTheCall_CountsOnce()
        {
            await NetworkThatEndsTerms();
            _seconds = Math.Max(_seconds, TimeUtil.GetTime());
            (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
            ReserveCallsLeftOut.WasDrawn = _ => true;
            var (r, first) = (NewReserve(), Globals.LastBlock.Height + 1);
            var crowd = Enumerable.Range(0, ReserveCallsLeftOut.Crowded).Select(_ => Recovers(NewReserve())).ToList();
            Transaction? call = null;
            await WithPeers(Enumerable.Repeat(1L, 5).ToList(), async () =>
            {
                for (var h = first; h <= first + 255; h++)
                {
                    if (h - first is 0 or 250) Waits(call = Recovers(r, _seconds));
                    await ReserveCallsLeftOut.PassOnAsync();
                    Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Transactions = h - first is 5 or 255 ? new List<Transaction> { call! } : new List<Transaction>() };
                    Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                    VreeElection.NoteArrival(h, _seconds += 12);
                    ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = crowd });
                }
                Assert.Equal(2, ReserveCallsLeftOut.MostForTests().All);
                ReserveCallsLeftOut.SawBlock(new Block { Height = first + 255, PrevHash = Hex(first + 254), Hash = "b" + Hex(first + 255), Transactions = crowd });
                Assert.Equal(2, ReserveCallsLeftOut.MostForTests().All);
            });
        }

        /// <summary>
        /// A reserve holds less than a call may cost as one block is made: a producer that had a dearer call for the same than this node drops it, and this node's stays. So nothing counted before holds, and it is
        /// passed on as a new one, whether this node's own block for that height had it or not.
        /// </summary>
        [Theory]
        [InlineData("CallBack()", true)]
        [InlineData("CallBack()", false)]
        [InlineData("Recover()", true)]
        [InlineData("Recover()", false)]
        public async Task ACallOfAReserveThatCouldNotPayForABlock_IsCountedFromTheStart(string call, bool inOwn)
        {
            var (r, stolen) = await AReserveThatPaid();
            var (owners, first) = (call == "Recover()" ? Recovers(r, _seconds) : CallsBack(r, stolen, _seconds), Globals.LastBlock.Height + 1);
            void Holding(decimal balance)
            {
                var account = StateData.GetSpecificAccountStateTrei(r.Vault.Address)!;
                account.Balance = balance;
                StateData.GetAccountStateTrei().UpdateSafe(account);
            }
            await WithPeers(async () =>
            {
                await Without(first + 6, _ => owners);
                Assert.Equal((3, 3, 1), ReserveCallsLeftOut.MostForTests());
                await Without(first + 7, _ => owners, carried: _ => CallsBack(r, new Transaction { Hash = Hex(1) }, _seconds)); // another call of the reserve, which leaves it this
                Assert.Equal(4, ReserveCallsLeftOut.MostForTests().Blocks);
                Holding(0.0099M);
                var before = _passedOn.Count;
                await Without(first + 8, _ => inOwn ? owners : null);
                Assert.Equal(((0, 0, 1), before + 1), (ReserveCallsLeftOut.MostForTests(), _passedOn.Count));
                Holding(1M);                                                                       // as the next block leaves it
                await Without(first + 11, _ => owners);
                Assert.Equal(0, ReserveCallsLeftOut.MostForTests().All);
                await Without(first + 11 + 29, _ => owners);
                Assert.Null(ReserveCallsLeftOut.Proof(0));
                await Without(first + 11 + 30, _ => owners);
                Assert.Equal($"30 of its blocks left out a reserve's {call}", ReserveCallsLeftOut.Proof(0));
            });
        }

        /// <summary>
        /// A call that had left the pools, as its reserve could not pay for it for a block, and comes back is a new one: producers have it from when it is passed on again. Else its sender could give it back to
        /// the electors alone, time and again, just before a block is made without it.
        /// </summary>
        [Fact]
        public async Task ACallThatLeftThePoolAndComesBack_CountsFromWhenItIsPassedOnAgain()
        {
            var (r, stolen) = await AReserveThatPaid();
            var (call, first) = (CallsBack(r, stolen, _seconds), Globals.LastBlock.Height + 1);
            await WithPeers(async () =>
            {
                await Without(first + 10, _ => call);
                Assert.Equal(7, ReserveCallsLeftOut.MostForTests().Blocks);
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == call.Hash);
                _came.Remove(call.Hash);
                _passedOn.Clear();
                await Without(first + 14, _ => call);                                              // it comes back for the first of four, and is passed on after it
                Assert.Equal((7, 1), (ReserveCallsLeftOut.MostForTests().Blocks, _passedOn.Count));
                await Without(first + 15, _ => call);
                Assert.Equal(8, ReserveCallsLeftOut.MostForTests().Blocks);
            });
        }

        /// <summary>
        /// Thousands of calls of one sender's reserves wait, each to an account of many tokens so that few fit in a block, in a pool full of other dear calls. The producers have them in one order and this elector
        /// has first what they have last. All are carried in their turns, and at no time is much held against the committee, though its blocks are full of others and one call waits for hundreds of them.
        /// </summary>
        [Fact]
        public async Task ThousandsOfCallsThatWaitTheirTurn_AreNotHeldAgainstAnHonestCommittee()
        {
            var prior = Globals.BlockWriteLimitHeight;
            Globals.BlockWriteLimitHeight = 1;
            try
            {
                await NetworkThatEndsTerms();
                _seconds = Math.Max(_seconds, TimeUtil.GetTime());
                (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
                ReserveCallsLeftOut.WasDrawn = _ => true;
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
                {
                    Key = "full", Balance = 1M, TokenAccounts = Enumerable.Range(0, 1_000).Select(i => TokenAccount.CreateTokenAccount($"{i:x32}:1700000000", new string('n', 700), "T", 1M, 2, 1)).ToList(),
                });
                var (reserves, rows, theirs) = (Enumerable.Range(0, 40).Select(_ => NewReserve()).ToList(), new List<ReserveTransactions>(), new List<Transaction>());
                for (var n = 0; n < 50; n++)
                    foreach (var r in reserves)
                    {
                        rows.Add(new ReserveTransactions { Hash = $"{rows.Count:x64}", FromAddress = r.Vault.Address, ToAddress = "full", TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending, Height = 1 });
                        theirs.Add(new Transaction { Hash = "c" + rows.Count, FromAddress = r.Vault.Address, ToAddress = "Reserve_Base", TransactionType = TransactionType.RESERVE, Timestamp = _seconds, Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = rows[^1].Hash }) });
                    }
                ReserveTransactions.GetReserveTransactionsDb()!.InsertBulk(rows);
                var flood = Enumerable.Range(0, 200).Select(i => new Transaction { Hash = "f" + i, FromAddress = "flood" + i, ToAddress = "full", TransactionType = TransactionType.TX })
                    .Append(new Transaction { Hash = "report", FromAddress = "Bitcoin", TransactionType = TransactionType.VBTC_V2_BTC_REPORT, Data = JsonConvert.SerializeObject(new { Headers = new string[3_000] }) }).ToList();
                var mine = theirs.Skip(theirs.Count - reserves.Count).ToList();                    // each reserve's last: this elector has no other
                foreach (var tx in mine) { TransactionData.GetPool().InsertSafe(tx); ReserveCallsLeftOut.Arrived(tx, TransactionData.GetPool()); }
                var (h, most, all, blocks) = (Globals.LastBlock.Height, 0, 0, 0);
                await WithPeers(Enumerable.Repeat(1L, 5).ToList(), async () =>
                {
                    for (; theirs.Count > 0 && blocks < 600; blocks++)
                    {
                        h++;
                        foreach (var _ in Enumerable.Range(0, 3)) await ReserveCallsLeftOut.PassOnAsync();
                        Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Transactions = mine.ToList() };
                        Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                        VreeElection.NoteArrival(h, _seconds += 12);
                        var chains = BlockWriteLimit.Within(theirs.Concat(flood).ToList(), h);
                        ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = chains });
                        theirs.RemoveAll(chains.Contains);
                        mine.RemoveAll(chains.Contains);
                        var counted = ReserveCallsLeftOut.MostForTests();
                        (most, all) = (Math.Max(most, counted.Blocks), Math.Max(all, counted.All));
                    }
                });
                _output.WriteLine($"{blocks} blocks, at most {most} with room and {all} in all counted for one call");
                Assert.InRange(blocks, 60, 599);
                Assert.Equal(0, most);
                Assert.InRange(all, 5, 50);
            }
            finally { Globals.BlockWriteLimitHeight = prior; }
        }

        /// <summary>
        /// A committee that makes its blocks in bursts, with a wait before each, so that calls good for ten minutes are seldom in the block a validator makes itself.
        /// An owner that signs anew every five minutes, or calls the payment back, has the proof within a third of the 21 hours, whenever it begins.
        /// </summary>
        [Theory]
        [InlineData("Recover()", 600, 12, 1)]
        [InlineData("Recover()", 300, 295, 5)]
        [InlineData("Recover()", 300, 590, 9)]
        [InlineData("CallBack()", 3_600, 12, 1)]
        [InlineData("CallBack()", 3_600, 295, 5)]
        [InlineData("CallBack()", 3_600, 590, 9)]
        public async Task BlocksInBursts_AreCountedToo(string call, int again, int wait, int burst)
        {
            await NetworkThatEndsTerms();
            _seconds = Math.Max(_seconds, TimeUtil.GetTime());
            var h = Globals.LastBlock.Height;
            var took = new List<string>();
            for (var phase = 0; phase < 6; phase++)
            {
                ReserveCallsLeftOut.ResetForTests();
                (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
                ReserveCallsLeftOut.WasDrawn = _ => true;
                var r = NewReserve();
                var payment = new Transaction { Hash = Guid.NewGuid().ToString("N") };
                while (h % burst != 0) h++;                                                        // a new history, as far as the count goes
                VreeElection.NoteArrival(h, _seconds);
                var (began, from) = (_seconds, _seconds + 1 + phase * wait / 6);
                Transaction? owners = null;
                await WithPeers(Enumerable.Repeat(1L, 5).ToList(), async () =>
                {
                    while (_seconds - began < 21 * 3_600 && ReserveCallsLeftOut.Proof(0) == null)
                    {
                        // As the node has the one block it makes its own next; what the owner signs meanwhile comes in the wait, and is passed on in it.
                        Globals.NextValidatorBlock = new Block { Height = h + 1, PrevHash = Hex(h), Hash = "own" + (h + 1), Transactions = owners != null && _seconds < SameBlockDebitGuard.CallLapsesAt(owners) ? new List<Transaction> { owners } : new List<Transaction>() };
                        for (var end = _seconds + wait; _seconds < end; _seconds++)
                        {
                            if (_seconds >= from && (_seconds - from) % again == 0) owners = Waits(call == "Recover()" ? Recovers(r, _seconds) : CallsBack(r, payment, _seconds));
                            if (_seconds % 5 == 0) await ReserveCallsLeftOut.PassOnAsync();
                        }
                        for (var i = 0; i < burst; i++)
                        {
                            h++;
                            Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                            VreeElection.NoteArrival(h, _seconds);
                            ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = new List<Transaction>() });
                        }
                    }
                });
                took.Add(ReserveCallsLeftOut.Proof(0) == null ? "never" : $"{(_seconds - began) / 60}");
            }
            _output.WriteLine($"{call} every {again} s, {burst} blocks after a wait of {wait} s: minutes until there is a proof {string.Join(", ", took)}");
            Assert.All(took, minutes => Assert.InRange(int.TryParse(minutes, out var m) ? m : int.MaxValue, 0, 7 * 60));
        }

        /// <summary>
        /// A sender who wants an honest committee replaced. The producer drawn for a block has in it what waits in its own pool, and the committee carries that. The
        /// sender gives each call to this elector at once and to the producers as late as can be: they have it from the moment this node passed it on,
        /// but for two thirds of them, who refuse it or never hear of it, twice as many as there can be. The sender signs anew at every block, lets calls lapse, and asks for many things at once.
        /// </summary>
        [Theory]
        [InlineData("the same call")]
        [InlineData("a new one every block")]
        [InlineData("each about to lapse")]
        [InlineData("many reserves")]
        public async Task OneSender_DoesNotGetAnHonestCommitteeReplaced(string how)
        {
            await NetworkThatEndsTerms();
            _seconds = Math.Max(_seconds, TimeUtil.GetTime());
            (ReserveCallsLeftOut.Now, ReserveCallsLeftOut.Send) = (() => _seconds, _ => Task.FromResult(true));
            ReserveCallsLeftOut.WasDrawn = _ => true;
            var random = new Random(1_189);
            var reserves = Enumerable.Range(0, how == "many reserves" ? 12 : 1).Select(_ => NewReserve()).ToList();
            var waiting = new Dictionary<string, (Transaction Tx, long Since)>();                  // by reserve
            var (most, carriedInAll) = (0, 0);
            VreeElection.NoteArrival(1, _seconds);
            await WithPeers(Enumerable.Repeat(1L, 5).ToList(), async () =>
            {
                for (var h = 2L; h <= 1_500; h++)
                {
                    foreach (var r in reserves)
                    {
                        var has = waiting.TryGetValue(r.Vault.Address, out var w);
                        if (!has || how == "a new one every block" || (how == "each about to lapse" && _seconds >= w.Tx.Timestamp + 600) || _seconds > w.Tx.Timestamp + 560)
                        {
                            var tx = Recovers(r, how == "each about to lapse" ? _seconds - 590 : _seconds);
                            waiting[r.Vault.Address] = (Waits(tx), !has || _seconds >= w.Tx.Timestamp + 600 ? _seconds + 12 : w.Since);
                        }
                    }
                    await ReserveCallsLeftOut.PassOnAsync();
                    Globals.NextValidatorBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = "own" + h, Transactions = waiting.Values.Select(w => w.Tx).ToList() };
                    Globals.LastBlock = new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h) };
                    var asOf = _seconds;
                    VreeElection.NoteArrival(h, _seconds += 12);
                    var refuses = random.Next(3) > 0;
                    var carried = refuses ? new List<Transaction>() : waiting.Values.Where(w => w.Since <= asOf && asOf < w.Tx.Timestamp + 600).Select(w => w.Tx).ToList();
                    ReserveCallsLeftOut.SawBlock(new Block { Height = h, PrevHash = Hex(h - 1), Hash = Hex(h), Transactions = carried });
                    foreach (var tx in carried) waiting.Remove(tx.FromAddress);
                    carriedInAll += carried.Count;
                    most = Math.Max(most, ReserveCallsLeftOut.MostForTests().Blocks);
                    await ReserveCallsLeftOut.PassOnAsync();
                }
            });
            _output.WriteLine($"{how}: at most {most} blocks of one call counted, {carriedInAll} calls carried");
            Assert.InRange(most, how == "each about to lapse" ? 0 : 5, how == "each about to lapse" ? 0 : ReserveCallsLeftOut.Needed - 5);
        }

        // ── Nodes that see nothing of it ───────────────────────────────────────────────────────────────

        /// <summary>
        /// A wallet makes no blocks, and nothing it sees is wrong with the committee. It asks for an order every two minutes all the same, and takes the one that it
        /// missed: past the end by then, it goes back to there.
        /// </summary>
        [Fact]
        public async Task AWalletThatMissedTheOrder_AsksInQuietTimes_AndLeavesTheOldCommittee()
        {
            await NetworkThatEndsTerms();
            (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75), _ => _seats, Honest, due: due);
            var asked = new List<string>();
            string? held = null;
            await WithSeats(async _ =>
            {
                await TermEndService.TickAsync();                                                  // the first time as it starts
                asked.Clear();
            }, (_, _, _) => "0");
            var from = _seconds;
            for (var turn = 0; turn < 24; turn++)
            {
                _seconds += 5;
                asked.AddRange(await WithSeats(async _ => await TermEndService.TickAsync(), (_, _, _) => "0"));
                Assert.Equal((_seconds - from, _seconds - from >= TermEndService.QuietPullSeconds ? TermEndService.PullFrom : 0), (_seconds - from, asked.Count(a => a.Contains(" GetTermEnd/"))));
            }
            await RunCommittee(785, _ => _seats, Honest, Snapshots, due: due);
            Assert.Null(Finality.CommitteeStopsFinality(785));
            held = JsonConvert.SerializeObject(Order(750, Outside.Take(4)));
            _seconds += TermEndService.QuietPullSeconds;
            await WithSeats(async _ => await TermEndService.TickAsync(), (_, path, _) => path.StartsWith("GetTermEnd/") ? held : "0");
            Assert.NotNull(TermEnd.Standing());
            await WithSeats(async _ => await TermEndService.TickAsync(), (_, _, _) => "0");
            Assert.Equal((781, true), (Globals.LastBlock.Height, TermEnd.Waiting));
        }
    }
}
