using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The holders of a vault's key and the roll call (Globals.KeyHoldersBySeatHeight). The keys are looked at by block application
    /// itself, every 100 blocks. A validator leaves the registry 1,000 blocks after its last heartbeat, and a seat is suspended
    /// after 1,800 of silence at the earliest.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>A network whose blocks look at the vault keys, with the holders counted by their seats from <paramref name="bySeatFrom"/>.</summary>
        private async Task WithKeys(int seats, long bySeatFrom, Func<Task> test, long epochBlocks = 10)
        {
            var prior = (Globals.KeyHoldersBySeatHeight, Globals.SweepAndStepAgreeHeight, Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.CheckBlockHealthHeight, Globals.RetiredKeyHealthHeight);
            try
            {
                (Globals.KeyHoldersBySeatHeight, Globals.SweepAndStepAgreeHeight, Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.CheckBlockHealthHeight, Globals.RetiredKeyHealthHeight)
                    = (bySeatFrom, 1, 1_200, 1_200, 1, 1);
                await Network(seats, Start, epochBlocks);
                BtcAttestStore.SaveMeta(new AttestationMetaRow());                                // the Bitcoin view has started
                Globals.BitcoinAttestationRecordHeight = Start;
                await test();
            }
            finally
            {
                (Globals.KeyHoldersBySeatHeight, Globals.SweepAndStepAgreeHeight, Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.CheckBlockHealthHeight, Globals.RetiredKeyHealthHeight) = prior;
            }
        }

        private static void Key(string script, IEnumerable<Seat> holders, int threshold, bool isS3C = false, long retiredAt = 0)
        {
            var held = holders.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = script + ":1", MinterAddress = "xMinter", OwnerAddress = "xMinter",
                ContractData = VbtcTestContracts.VaultContractData(script + ":1", "xMinter", "bc1q" + script, isS3C: isS3C, snapshot: held),
            });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = script + ":1", DepositAddress = "bc1q" + script, KeyUID = script + ":1",
                Holders = held, MinSigners = threshold, CreatedAtVfxHeight = 1, RetiredAtVfxHeight = retiredAt,
            });
        }

        private static VaultDepositScriptRow KeyRow(string script) => BtcAttestStore.ScriptRow(script)!;
        private static bool CanSign(string script, long height) => BtcVaultKeys.CannotSignRefusal(script + ":1", height) == null;
        private static List<string> SilentAt(long changePoint) => ValidatorSeats.SetAt(changePoint)!.SilentMembers!;

        /// <summary>
        /// Blocks carry the heartbeats of a group under a third of the seats alone, each naming every other seat, for four terms, and of
        /// the votes just enough to finalize once a term and to justify every fifth checkpoint, or none at all. Every holder of a public key still counts: its vault can sign, its key is not due and a replaced key's coins still
        /// back the vault. Without the rule the vaults read as unable to sign and their keys as due, also with sixty seats, where
        /// the rooms rule judges the keys too. An S3C key's holders count by their heartbeats either way.
        /// </summary>
        [Theory]
        [InlineData(10, 3, true, true)]
        [InlineData(60, 19, true, true)]
        [InlineData(10, 3, false, true)]
        [InlineData(60, 19, false, true)]
        [InlineData(10, 3, true, false)]
        [InlineData(60, 19, true, false)]
        public Task LeavingHeartbeatsOutOfBlocks_TakesNoHolderOffAPublicKey(int seats, int group, bool votes, bool rule) => WithKeys(seats, rule ? Start : long.MaxValue, async () =>
        {
            var (bad, others) = (_seats.Take(group).ToList(), _seats.Skip(group).ToList());
            var held = seats == 60 ? _seats.Take(55).ToList() : _seats;
            var threshold = FrostDkgAttestation.PairThreshold(held.Count);
            Key("aa", held, threshold);
            Key("bb", held, threshold, retiredAt: 1);
            Key("cc", held, threshold, isS3C: true);
            var carried = votes ? bad.Concat(others).Take(Finality.Need(seats)).ToList() : bad;
            long source = 60;
            for (var cp = 1_200L; cp <= 3_000; cp += Term)
            {
                var first = FinalityVote.EpochOf(cp - Term) + 1;
                for (var t = first; Opens(t) < cp - 20; t = t == first ? t + 1 : t + 5)
                {
                    if (votes) await Carry(source, t, carried);
                    else await Through(Opens(t));
                    source = t;
                    await Apply(Globals.LastBlock.Height + 1, bad.Select(s => Life(s, rollCall: Naming(others, cp))).ToArray());
                }
                await Through(cp);
                if (rule) Assert.Equal((held.Count, 0L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
                if (rule) Assert.Empty(SilentAt(cp));
            }
            Assert.Equal(seats, Seated(_seats));                                                  // the roll call keeps them all in P
            Assert.Equal(rule, CanSign("aa", 3_001));
            Assert.Equal(rule ? held.Count : group, KeyRow("aa").HealthyHolders);
            Assert.Equal(rule, KeyRow("aa").RekeyDueSinceVfxHeight == 0);
            Assert.Equal(rule, KeyRow("bb").StrandedSinceVfxHeight == 0);
            Assert.Equal(group, KeyRow("cc").HealthyHolders);
            if (seats == 60) Assert.Equal(rule ? 0 : held.Except(carried).Count(), BtcVaultKeys.SeatRooms.For(3_001, null)!.Gone(held.Select(s => s.Address)));
        });

        /// <summary>
        /// The same with the nodes' own heartbeats: six of ten seats' messages are carried, and the other four's neither votes nor
        /// heartbeats. The six heard them vote, so they name nobody, and the key keeps its ten holders.
        /// </summary>
        [Fact]
        public Task ASeatTheOthersHear_StaysOnItsKeys_ThoughBlocksCarryNothingOfIt() => WithKeys(10, Start, async () =>
        {
            Key("aa", _seats, 9);
            await RunTerm(_seats.Take(6).ToList(), _seats.Skip(6).ToList(), Voting.Regular, 61, 2_500, carryOthersVotes: false, carryOthersHeartbeats: false);
            Assert.All(_seats.Skip(6), s => Assert.Equal(601, ValidatorSeats.Row(s.Address)!.LastSignOfLifeHeight));
            Assert.All(new[] { 1_200L, 1_800L, 2_400L }, cp => Assert.Empty(SilentAt(cp)));
            Assert.Equal((10, 0L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
            Assert.True(CanSign("aa", 2_500));
        });

        /// <summary>
        /// Two of ten seats cast no vote and no block carries a heartbeat of theirs. A payment of one waited in the nodes' mempools for a
        /// while: its node sends no heartbeat as long as one does. That one keeps its place on its keys, though the payment is gone from the
        /// mempool when the others speak, and the other is taken off them: also when a vote of it was still heard as the payment waited,
        /// and is too old by then. Where the change point can suspend the two, both are named.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public Task ASeatWhoseTransactionWaits_StaysOnItsKeys_AndIsNamedWhereItCanBeSuspended(bool suspendable, bool heardVoting) => WithKeys(10, Start, async () =>
        {
            if (suspendable) Globals.SeatSuspendBlocks = 1_100;
            var (here, sends, gone) = (_seats.Take(8).ToList(), _seats[8], _seats[9]);
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(10));
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 1_560);
            var pool = TransactionData.GetPool();
            var payment = Signed(sends, TransactionType.TX, "");
            if (heardVoting && Vote(sends, Finality.LastJustified()!.Epoch - 2, Finality.LastJustified()!.Epoch - 1) is var vote)
                Assert.Null(FinalityVotePool.Receive(vote.Vote.Text, vote.Signature));             // no block carries it
            var row = pool.Insert(payment);
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 1_600);
            Assert.True(pool.Delete(row));
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 1_790);
            Globals.ValidatorAddress = here[0].Address;
            Assert.Equal((suspendable ? new[] { sends, gone } : new[] { gone }).Select(s => s.Address).ToHashSet(), Said(SeatRollCallService.StatementFor(1_790)!.Silent));
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 1_901);
            Assert.Equal(suspendable ? SeatState.Suspended : SeatState.Seat, StateOf(sends));
            if (suspendable) return;
            Assert.Equal(new[] { gone.Address }, SilentAt(1_800));
            Assert.Equal(9, KeyRow("aa").HealthyHolders);
        });

        /// <summary>
        /// Three of ten seats are really away, and the nodes' own heartbeats say so. At the first change point 1,000 blocks after their
        /// last sign of life they stop counting: the key all ten hold is due, and the vault whose key they hold with two others
        /// cannot sign, while they are still seats and nothing happened to them. Before the rule that came once they left the
        /// registry. A heartbeat brings one back and a carried vote another. A holder that is no seat counts by its heartbeats
        /// throughout.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task HoldersThatAreReallyAway_CountAsGone_AndAreBackWithASignOfLife(bool rule) => WithKeys(10, rule ? Start : long.MaxValue, async () =>
        {
            var (here, away) = (_seats.Take(7).ToList(), _seats.Skip(7).ToList());
            var noSeat = NewSeat();
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = noSeat.Address, BondedAtHeight = 600, FundedSinceHeight = 600 });
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(10));
            Key("bb", here.Append(noSeat), FrostDkgAttestation.PairThreshold(8));
            Key("dd", _seats.Skip(5), FrostDkgAttestation.PairThreshold(5));
            Task Run(long before) => RunTerm(here, new List<Seat>(), Voting.Regular, 61, before);

            await Run(1_480);
            await Apply(1_480, Life(noSeat));
            await Run(1_701);
            Assert.Equal(rule ? 10 : 7, KeyRow("aa").HealthyHolders);                              // gone from the registry since 1,602
            await Run(1_901);
            Assert.All(away, s => Assert.Equal(SeatState.Seat, StateOf(s)));
            if (rule) Assert.Equal(away.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), SilentAt(1_800));
            else Assert.Null(ValidatorSeats.SetAt(1_800)!.SilentMembers);
            Assert.Equal((7, 2), (KeyRow("aa").HealthyHolders, KeyRow("dd").HealthyHolders));
            Assert.Equal(rule ? 1_900 : 1_700, KeyRow("aa").RekeyDueSinceVfxHeight);
            Assert.True(CanSign("aa", 1_901));
            Assert.False(CanSign("dd", 1_901));
            Assert.Equal(8, KeyRow("bb").HealthyHolders);
            Assert.Equal(0, KeyRow("bb").RekeyDueSinceVfxHeight);

            await Run(1_940);
            await Apply(1_940, Life(away[0]));
            await Run(2_001);
            Assert.Equal(8, KeyRow("aa").HealthyHolders);
            Assert.True(CanSign("dd", 2_001));
            if (!rule) return;                                                                     // a vote alone never brought one back
            var target = FinalityVoteService.TargetEpochAt(2_002);
            await Run(2_003);
            await Apply(2_003, VotesTx(new[] { Vote(away[1], Finality.LastJustified()!.Epoch, target) }, 2_003));
            await Run(2_101);
            Assert.Equal((9, 4), (KeyRow("aa").HealthyHolders, KeyRow("dd").HealthyHolders));
        });

        /// <summary>
        /// Half of the seats or more are really away, so no more than half can name them. Blocks show as few alive, and then the word of
        /// more than a third is enough, also of nodes that hear no more than half. A key all ten hold, at the threshold a new key
        /// gets, reads as unable to sign and as due from the first change point 1,000 blocks after their last sign of life, and as
        /// able again once they are back. With seven away the three left are no more than a third, and name nobody.
        /// </summary>
        [Theory]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(7)]
        public Task WithHalfOfTheSeatsAway_MoreThanAThirdTakeThemOffTheirKeys(int gone) => WithKeys(10, Start, async () =>
        {
            var (here, away) = (_seats.Take(10 - gone).ToList(), _seats.Skip(10 - gone).ToList());
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(10));
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 1_901);
            Assert.Equal(10, Seated(_seats));                                                      // nobody is suspended for it
            if (gone == 7)
            {
                Assert.Empty(SilentAt(1_800));
                Assert.True(CanSign("aa", 1_901));
                return;
            }
            Assert.Equal(away.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), SilentAt(1_800));
            Assert.Equal((10 - gone, 1_900L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
            Assert.False(CanSign("aa", 1_901));
            await Apply(1_901, away.Select(s => Life(s)).ToArray());
            await Through(2_000);
            Assert.Equal((10, 0L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
            Assert.True(CanSign("aa", 2_001));
        });

        /// <summary>
        /// Six of ten seats are gone for good. One of the four left was suspended when finality stopped and is back in P since: it has
        /// no vote until another checkpoint is final, and none will be. The three that vote hear no more than a third by their
        /// votes, but the fourth is here by its heartbeats, and the four are enough: the gone are found silent, and the key they
        /// held with them reads as unable to sign and as due, as it does when all four vote.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task HoldersGoneForGood_AreFound_ThoughOneOfThoseHereCannotVoteYet(bool oneCannotVote) => WithKeys(10, Start, async () =>
        {
            var (here, gone) = (_seats.Take(4).ToList(), _seats.Skip(4).ToList());
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(10));
            if (oneCannotVote)
            {
                var row = ValidatorSeats.Row(here[3].Address)!;
                (row.State, row.SuspendedAtHeight) = (SeatState.Suspended, Start);
                SeatRows.Update(row);
                var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
                var set = ValidatorSeats.SetAt(Start)!;
                set.Members.Remove(here[3].Address);
                sets.Update(set);
                ResetCaches();
            }
            var voting = here.Take(oneCannotVote ? 3 : 4).ToList();
            await RunTerm(voting, here.Except(voting).ToList(), Voting.Stopped, 61, 1_901);
            Assert.Equal(!oneCannotVote, Finality.VotersFor(Finality.LastJustified()!.Epoch, FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height)).Contains(here[3].Address));
            Assert.Equal((SeatState.Seat, 10), (StateOf(here[3]), ValidatorSeats.SetAt(1_800)!.Reference));
            Assert.Equal(gone.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), SilentAt(1_800));
            Assert.Equal((4, 1_900L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
            Assert.False(CanSign("aa", 1_901));
        });

        /// <summary>
        /// A node that hears no more than half of the reference is cut off, and names nobody, while blocks show more than half alive.
        /// When blocks show no more either, it names those it does not hear, but none that the change point could suspend: their
        /// names count for a suspension as before the rule. Those found silent earlier stay off their keys all the same.
        /// </summary>
        [Theory]
        [InlineData(2, false)]
        [InlineData(0, true)]
        public Task ANodeThatHearsNoMoreThanHalf_SpeaksOnlyWhenBlocksShowNoMore(int onlyHeartbeats, bool speaks) => WithKeys(10, Start, async () =>
        {
            var (voting, silentOnes) = (_seats.Take(5).ToList(), _seats.Skip(5 + onlyHeartbeats).ToList());
            string? SaysAt(long height)
            {
                Globals.ValidatorAddress = _seats[0].Address;
                return SeatRollCallService.StatementFor(height)?.Silent;
            }
            Task Run(long before) => RunTerm(voting, _seats.Skip(5).Take(onlyHeartbeats).ToList(), Voting.Stopped, 61, before);
            await Run(1_790);
            if (!speaks)
            {
                Assert.Null(SaysAt(1_790));
                return;
            }
            Assert.Equal(silentOnes.Select(s => s.Address).ToHashSet(), Said(SaysAt(1_790)));
            await Run(2_990);                                                                      // the next change point could suspend them
            Assert.All(silentOnes, s => Assert.True(ValidatorSeats.QuietAt(ValidatorSeats.Row(s.Address)!, 3_000)));
            Assert.Null(SaysAt(2_990));
            await Run(3_002);
            Assert.Equal(10, Seated(_seats));
            Assert.Equal(silentOnes.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), SilentAt(3_000));
        });

        /// <summary>
        /// A suspended seat showed life once and went away again before the change point that takes it back into P. Nobody can name it
        /// there, as it was not in the set before. With its last sign of life more than 1,000 blocks back it does not count for
        /// its keys on its return either, until a block carries one; with a later one it counts as any seat does. Change points
        /// are 2,400 blocks apart here and a seat is suspended after three times that, as on mainnet.
        /// </summary>
        [Theory]
        [InlineData(601, false)]
        [InlineData(2_400, true)]
        public Task ASeatThatComesBackIntoP_CountsForItsKeys_OnlyWithALateSignOfLife(long lastLife, bool counts) => WithKeys(10, Start, async () =>
        {
            (Globals.SeatChangePointBlocks, Globals.SeatSuspendBlocks) = (2_400, 7_200);
            var (here, back) = (_seats.Take(9).ToList(), _seats[9]);
            Key("aa", _seats, 10);
            var row = ValidatorSeats.Row(back.Address)!;
            (row.State, row.SuspendedAtHeight) = (SeatState.Suspended, Start);
            SeatRows.Update(row);
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            var set = ValidatorSeats.SetAt(Start)!;
            set.Members.Remove(back.Address);
            sets.Update(set);

            foreach (var h in new[] { 1_500L, 2_400L })
            {
                await Through(h - 1);
                await Apply(h, (h == lastLife ? _seats : here).Select(s => Life(s)).ToArray());
            }
            await Through(2_999);
            Assert.Equal((SeatState.Suspended, lastLife), (StateOf(back), ValidatorSeats.Row(back.Address)!.LastSignOfLifeHeight));
            Assert.Equal(counts ? 10 : 9, KeyRow("aa").HealthyHolders);                            // by its heartbeat, as before the height
            await Through(3_101);
            Assert.Equal(SeatState.Seat, StateOf(back));
            Assert.Contains(back.Address, ValidatorSeats.SetAt(3_000)!.Members);
            Assert.Equal(counts ? Array.Empty<string>() : new[] { back.Address }, SilentAt(3_000));
            Assert.Equal(counts ? 10 : 9, KeyRow("aa").HealthyHolders);
            Assert.Equal(counts, CanSign("aa", 3_102));
            await Apply(3_102, Life(back));
            await Through(3_201);
            Assert.Equal(10, KeyRow("aa").HealthyHolders);
            Assert.True(CanSign("aa", 3_202));
        });

        /// <summary>
        /// Three seats that are away were found silent at 1,800. Then blocks leave every heartbeat, and with them the roll calls, out of the
        /// window before the next change point, while the votes go on: nobody names the three there, and they still do not
        /// count, for a term and the ones after it. The key stays due, and the coins under a replaced key that cannot move
        /// stay marked. A sign of life brings one back at once.
        /// </summary>
        [Fact]
        public Task ASeatFoundSilent_StaysOffItsKeys_WhenBlocksLeaveTheNextRollCallOut() => WithKeys(10, Start, async () =>
        {
            var (here, away) = (_seats.Take(7).ToList(), _seats.Skip(7).ToList());
            var silent = away.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(10));
            Key("bb", _seats.Skip(5), FrostDkgAttestation.PairThreshold(5), retiredAt: 1);
            await RunTerm(here, new List<Seat>(), Voting.Regular, 61, 2_100);
            Assert.Equal(silent, SilentAt(1_800));
            await RunTerm(new List<Seat>(), here, Voting.Regular, 61, 2_901, carryOthersHeartbeats: false);
            Assert.All(here, s => Assert.NotEqual(2_400, ValidatorSeats.Row(s.Address)!.RollCallFor));
            Assert.Equal(silent, SilentAt(2_400));
            Assert.Equal((7, 1_900L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
            Assert.Equal((2, 1_900L), (KeyRow("bb").HealthyHolders, KeyRow("bb").StrandedSinceVfxHeight));
            await RunTerm(new List<Seat>(), here, Voting.Regular, 61, 2_950, carryOthersHeartbeats: false);
            await Apply(2_950, Life(away[0]));
            await RunTerm(new List<Seat>(), here, Voting.Regular, 61, 3_101, carryOthersHeartbeats: false);
            Assert.Equal(silent.Where(a => a != away[0].Address), SilentAt(3_000));
            Assert.Equal((8, 3), (KeyRow("aa").HealthyHolders, KeyRow("bb").HealthyHolders));
            Assert.Equal(0, KeyRow("bb").StrandedSinceVfxHeight);
        });

        /// <summary>
        /// More than half of the reference has to name a seat, and blocks must have carried no sign of life of it in the last 1,000:
        /// named by five of ten it counts, and so does one named by six whose heartbeat a block carried lately. A block is judged,
        /// as it is validated, on the count its own start stores, the change point's block and one that carries a return included.
        /// </summary>
        [Theory]
        [InlineData(6, true)]
        [InlineData(5, false)]
        public Task ASeatIsOffItsKeys_OnlyOnceMoreThanHalfNamedIt(int naming, bool gone) => WithKeys(10, Start, async () =>
        {
            var (here, away, seen) = (_seats.Take(8).ToList(), _seats[8], _seats[9]);
            Key("aa", _seats, 10);
            async Task Judged(long through, Func<long, Transaction[]> carried)
            {
                for (var h = Globals.LastBlock.Height + 1; h <= through; h++)
                {
                    var (counted, canSign) = (BtcVaultKeys.HealthyHoldersAt(KeyRow("aa"), h), CanSign("aa", h));
                    await Apply(h, carried(h));
                    if (BtcVaultKeys.IsHealthCheckBlock(h)) Assert.Equal(counted, KeyRow("aa").HealthyHolders);
                    Assert.Equal(canSign, BtcVaultKeys.CannotSignRefusal("aa:1") == null);
                }
            }
            await Judged(1_950, h => h switch
            {
                1_000 => new[] { Life(seen) },
                1_100 or 1_700 => here.Select((s, i) => Life(s, rollCall: i < naming ? Naming(new[] { away, seen }, h + 100) : null)).ToArray(),
                1_800 => new[] { Life(seen) },
                _ => Array.Empty<Transaction>(),
            });
            Assert.Empty(SilentAt(1_200));                                                        // 599 blocks after their last sign of life
            Assert.Equal(gone ? new[] { away.Address } : Array.Empty<string>(), SilentAt(1_800));
            Assert.Equal(gone ? 9 : 10, KeyRow("aa").HealthyHolders);
            Assert.Equal(!gone, CanSign("aa", 1_951));
            await Judged(2_100, h => h == 2_000 ? new[] { Life(away) } : Array.Empty<Transaction>());
            Assert.Equal(10, KeyRow("aa").HealthyHolders);
        });

        /// <summary>
        /// A network on mainnet's clock: the roll call speaks for the 1,000 blocks before a change point, as many as a seat may be
        /// quiet before it is off its keys, and a checkpoint comes every 50. Change points are 2,400 blocks apart, the first after
        /// the start at 3,000, and a seat is suspended after three times that.
        /// </summary>
        private Task OnMainnetsClock(int seats, Func<Task> test) => WithKeys(seats, Start, async () =>
        {
            (Globals.SeatChangePointBlocks, Globals.SeatSuspendBlocks) = (2_400, 7_200);
            await test();
            Assert.Equal(seats, Seated(_seats));                                                  // nobody is suspended for it
        }, epochBlocks: 50);

        /// <summary>A heartbeat as the seat's own node writes it for the block at <paramref name="height"/>.</summary>
        private static Transaction OwnHeartbeat(Seat s, long height)
        {
            Globals.ValidatorAddress = s.Address;
            return Signed(s, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, VBTCValidatorHeartbeatService.HeartbeatData(new { ValidatorAddress = s.Address, IPAddress = "8.8.8.8", FrostPublicKey = s.Pub, IsS3C = false }, height));
        }

        /// <summary>
        /// Four of sixteen seats have the block committee. Blocks carry their heartbeats alone, each naming every other seat, so they
        /// show no more than half of the seats alive. Two of the other twelve are cut off one after the other, for some 900 and
        /// 700 blocks, and hear themselves alone, or the four too: no more than a third, so they name nobody. Blocks carry the
        /// heartbeat each one's node writes meanwhile, and nothing it says once it is back. Every holder of the key still counts.
        /// The two named the other ten, and with the four that was more than a third.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task SeatsCutOffOneAfterTheOther_TakeNobodyOffTheirKeys(bool theFourReachThem) => OnMainnetsClock(16, async () =>
        {
            var (four, others) = (_seats.Take(4).ToList(), _seats.Skip(4).ToList());
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(16));
            async Task CutOff(Seat node, long from, long to, long heartbeatAt)
            {
                await Through(from - 1);
                FinalityVotePool.ResetForTests();                                                  // from here this is the node cut off
                SeatRollCallService.ResetForTests();
                for (var h = from; h <= to; h++)
                {
                    var tip = h - 1;
                    await FinalityVoteService.StepAsync();
                    if (FinalityVoteService.TargetEpochAt(tip) is var target && tip == Opens(target))
                        foreach (var v in (theFourReachThem ? four.Append(node) : new[] { node }).Select(s => Vote(s, Finality.LastJustified()!.Epoch, target)))
                            Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
                    var txs = h % 500 == 200 ? four.Select(s => Life(s, rollCall: h > 2_000 ? Naming(others, 3_000) : null)).ToList() : new List<Transaction>();
                    if (h == heartbeatAt) txs.Add(OwnHeartbeat(node, h));
                    await Apply(h, txs.ToArray());
                }
                Assert.Equal(heartbeatAt, ValidatorSeats.Row(node.Address)!.LastSignOfLifeHeight);
            }
            await CutOff(others[0], 1_363, 2_300, heartbeatAt: 2_092);
            await CutOff(others[1], 2_301, 2_995, heartbeatAt: 2_985);
            await Through(3_101);
            Assert.All(four, s => Assert.Equal(3_000, ValidatorSeats.Row(s.Address)!.RollCallFor));
            Assert.Empty(SilentAt(3_000));
            Assert.Equal((16, 0L), (KeyRow("aa").HealthyHolders, KeyRow("aa").RekeyDueSinceVfxHeight));
            Assert.True(CanSign("aa", 3_102));
            Assert.All(others.Take(2), s => Assert.Null(ValidatorSeats.Row(s.Address)!.RollCallSilent));
        });

        /// <summary>
        /// Two of sixteen seats cannot vote yet, so the others hear them by their heartbeats alone, and blocks carried one of each
        /// before the window. One is away since. The other's node writes its next one an interval later, and it waits in the
        /// mempools. A committee with three dishonest seats leaves that one out and carries of the others' heartbeats only those that
        /// name this seat: there is none, as nobody names a seat whose next heartbeat is not overdue, and it still counts for its
        /// keys. With an honest committee the one that is away is found silent, and it alone.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ASeatThatCannotVoteYet_IsNotNamedBetweenTwoOfItsHeartbeats(bool dishonest) => OnMainnetsClock(16, async () =>
        {
            const long last = 1_840;
            var (three, others, here, away) = (_seats.Take(3).ToList(), _seats.Skip(3).Take(11).ToList(), _seats[14], _seats[15]);
            Key("aa", _seats, FrostDkgAttestation.PairThreshold(16));
            var next = Enumerable.Range(0, 1_000).Select(i => last + i).First(tip =>
                VBTCValidatorHeartbeatService.WhyNow(tip, new Bitcoin.Models.VBTCValidator { ValidatorAddress = here.Address, IsActive = true, LastHeartbeatBlock = last }) != null) + 30;   // it looks every five minutes
            SeatRollCallService.WaitingLife = () => Globals.LastBlock.Height >= next && (dishonest || Globals.LastBlock.Height < next + 5) ? new[] { here.Address } : Array.Empty<string>();
            bool Names(Transaction heartbeat, long h, Seat seat) => Said(SeatRollCall.Read(heartbeat.FromAddress, heartbeat.Data, h)?.Silent).Contains(seat.Address);
            for (var h = Globals.LastBlock.Height + 1; h <= 3_000; h++)
            {
                var txs = new List<Transaction>();
                var tip = h - 1;
                await FinalityVoteService.StepAsync();
                if (FinalityVoteService.TargetEpochAt(tip) is var target && target > Finality.LastJustified()!.Epoch && tip == Opens(target))
                {
                    var votes = three.Concat(others).Select(s => Vote(s, Finality.LastJustified()!.Epoch, target)).ToList();
                    foreach (var v in votes) FinalityVotePool.Receive(v.Vote.Text, v.Signature);
                    txs.Add(VotesTx(votes, h));
                }
                if (h == last) txs.AddRange(new[] { Life(here), Life(away) });
                if (!dishonest && h == next + 5) txs.Add(Life(here));
                if (h > last && h % 50 == 0 && h < 3_000)
                {
                    if (dishonest) txs.AddRange(three.Select(s => Life(s, rollCall: Naming(new[] { here, away }, 3_000))));
                    var written = others.Select(s => OwnHeartbeat(s, h)).ToList();
                    Assert.All(written, t => Assert.False(Names(t, h, here), $"named at {h}"));
                    Assert.All(written, t => Assert.Equal(h > last + SeatRollCallService.SilentForKeysBlocks, Names(t, h, away)));
                    if (!dishonest) txs.AddRange(written);
                }
                await Apply(h, txs.ToArray());
            }
            await Through(3_101);
            Assert.Equal(dishonest ? Array.Empty<string>() : new[] { away.Address }, SilentAt(3_000));
            Assert.Equal(dishonest ? 16 : 15, KeyRow("aa").HealthyHolders);
        });

        /// <summary>
        /// A seat that asked to leave is in the registry no more, by its own exit, and counts for no key it holds, neither a current one
        /// nor a replaced one whose coins still wait, though it is a seat to its exit point and the others hear it. So it was before the height.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ASeatThatAskedToLeave_CountsForNoKeyItHolds(bool rule) => WithKeys(10, rule ? Start : long.MaxValue, async () =>
        {
            var prior = Globals.MigrateFirstHeight;
            Globals.MigrateFirstHeight = Start;
            try
            {
                var (staying, leaves) = (_seats.Take(9).ToList(), _seats[9]);
                Key("aa", _seats, 9);
                Key("bb", _seats, 9, retiredAt: 1);
                await RunTerm(_seats, new List<Seat>(), Voting.Regular, 61, 800);
                Assert.Equal(10, BtcVaultKeys.HealthyHoldersAt(KeyRow("bb"), 800));
                await Apply(800, Signed(leaves, TransactionType.VBTC_V2_VALIDATOR_EXIT, JObject.FromObject(new { ValidatorAddress = leaves.Address }).ToString()));
                ValidatorSeats.RequestLeave(leaves.Address, 800, toS3C: false);                    // as the bonds do, which are off here
                await RunTerm(staying, new List<Seat>(), Voting.Regular, 61, 1_301);
                Assert.Equal(SeatState.Seat, StateOf(leaves));
                Assert.Equal(rule ? new List<string>() : null, ValidatorSeats.SetAt(1_200)!.SilentMembers);
                Assert.Equal((9, 9), (KeyRow("aa").HealthyHolders, KeyRow("bb").HealthyHolders));
            }
            finally { Globals.MigrateFirstHeight = prior; }
        });

        /// <summary>
        /// A node names a seat it did not hear from once the change point could take it off its keys, 1,000 blocks after its last sign
        /// of life; below the height only once it could be suspended. The set taken there keeps whom they named from the height on.
        /// </summary>
        [Theory]
        [InlineData(1_200, true)]
        [InlineData(1_800, true)]
        [InlineData(1_801, false)]
        public Task ANodeNamesASilentSeat_ForItsKeys_FromTheHeight(long from, bool names) => WithKeys(10, from, async () =>
        {
            await RunTerm(_seats.Take(8).ToList(), new List<Seat>(), Voting.Regular, 61, 1_790);
            Globals.ValidatorAddress = _seats[0].Address;
            var said = SeatRollCallService.StatementFor(1_790);
            if (names) Assert.Equal(_seats.Skip(8).Select(s => s.Address).ToHashSet(), Said(said!.Silent));
            else Assert.Null(said);
            await RunTerm(_seats.Take(8).ToList(), new List<Seat>(), Voting.Regular, 61, 1_801);
            foreach (var doc in DbContext.DB_BtcAttest.GetCollection(ValidatorSeats.SetsCollection).FindAll())
                Assert.Equal(doc["_id"].AsInt64 >= from, doc.ContainsKey(nameof(SeatSetRow.SilentMembers)));
            Assert.Equal(10, Seated(_seats));
        });
    }
}
