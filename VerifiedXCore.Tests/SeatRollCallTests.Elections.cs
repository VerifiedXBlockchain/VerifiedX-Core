using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What a node keeps of an election's electorate, computed from a row for every seat, and what makes it compute one again.</summary>
    public partial class SeatRollCallTests
    {
        private static int BondRows(Cost cost) => cost.Rows.Where(r => r.Collection == ValidatorBond.Collection).Sum(r => r.Records);

        private static async Task WithSlashing(Func<Task> test)
        {
            var prior = (Globals.SlashBurnHeight, Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash);
            Globals.SlashBurnHeight = 1;
            try { await test(); }
            finally
            {
                (Globals.SlashBurnHeight, Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = prior;
                StateData.ApplyStepForTests = null;
                MembershipChain.ResetForTests();
            }
        }

        /// <summary>An election record nobody signed, taking effect at a height, for the block before it.</summary>
        private static CasterMembershipRecord MadeUpElection(long effective, string epochHash, int n)
        {
            var head = CasterMembershipStore.GetCurrent()!;
            var record = new CasterMembershipRecord
            {
                RecordSeq = head.RecordSeq + 1, EffectiveFromHeight = effective, PrevRecordHash = head.RecordHash, ChangeType = VreeElection.EmergencyElectionChangeType,
                ChangedAddress = "", Casters = new List<CasterInfo>(), EpochHash = epochHash, Rung = 0, SchemeVersion = VreeElection.SchemeFor(effective), LapseHeight = effective + 1,
                Replaced = new List<string>(), Signatures = Enumerable.Range(0, 4).Select(i => new RecordSignature { SignerAddress = $"x{n}-{i}", Signature = "y" }).ToList(),
            };
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            return record;
        }

        /// <summary>
        /// Records that nobody signed are announced at a stalled tip: for the next block, with the tip's hash in other letter cases, and for
        /// more past blocks than four, one after the other. The electorate of each is computed once, and asked for again no seat's
        /// bond is read; nor for the electorate and the signature the node is asked for in between.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(40)]
        public Task ElectionRecordsAnnouncedInTurn_ReadNoSeatAgain(int seats) => WithSlashing(async () =>
        {
            await StalledSince62(Heard.EveryVote, seats);
            MembershipCarriedBy(1);
            Assert.True(CasterMembershipStore.RestoreRecordsFrom(CasterMembershipStore.GetCurrent()!, new List<CasterMembershipRecord>())); // the record the chain ends at
            var count = Counting();
            var tip = Globals.LastBlock;
            Elect();
            async Task<int> Announced(string what, long effective, string hash, int n)
            {
                object? said = null;
                var cost = await count($"{seats} seats, {what}", () => { said = Assert.IsType<ConflictObjectResult>(Api().AnnounceMembershipRecord(MadeUpElection(effective, hash, n)).Result).Value; return Task.CompletedTask; });
                _output.WriteLine($"   {BondRows(cost)} bonds: {said}");
                return BondRows(cost);
            }
            async Task Asked()
            {
                Assert.True(BondRows(await count("signature", () => { Api().GetElectionSignature(tip.Height, 0); return Task.CompletedTask; })) <= 2 * Office.Count); // it looks at the committee it signs
                Assert.Equal(0, BondRows(await count("electorate", () => { Api().GetElectorate(); return Task.CompletedTask; })));
            }
            Api().GetElectionSignature(tip.Height, 0);
            Api().GetElectorate();
            await Asked();
            string Cased(int n) { var letter = 0; return new string(tip.Hash.Select(c => char.IsLetter(c) && ((n >> letter++) & 1) == 1 ? char.ToUpperInvariant(c) : c).ToArray()); }
            for (var n = 0; n < 6; n++) Assert.Equal(0, await Announced($"spelling {n}", tip.Height + 1, Cased(n), n));

            var past = Enumerable.Range(0, MembershipChain.CarryWindowBlocks - 1).Select(i => tip.Height - i).ToList();
            foreach (var h in past) Assert.True(await Announced($"past height {h}", h, Hex(h - 1), 10) >= seats - Office.Count);
            foreach (var h in past) Assert.Equal(0, await Announced($"past height {h} again", h, Hex(h - 1), 20));
            await Asked();
        });

        /// <summary>The electorate is the same for another spelling of the block's hash, and the record built from it names the hash as it was given.</summary>
        [Fact]
        public Task AnElectionAskedForWithAnotherSpelling_BuildsItsRecordWithIt() => WithSlashing(async () =>
        {
            await StalledSince62(Heard.EveryVote);
            var tip = Globals.LastBlock;
            var (lower, upper) = (VreeElection.EpochForStall(tip.Height, tip.Hash)!, VreeElection.EpochForStall(tip.Height, tip.Hash.ToUpperInvariant())!);
            Assert.Same(lower.Electors, upper.Electors);
            Assert.Equal((tip.Hash, tip.Hash.ToUpperInvariant()), (lower.EpochHash, upper.EpochHash));
            var head = CasterMembershipStore.GetCurrent()!;
            var (one, other) = (lower.Build(head, 0, tip.Height + 1), upper.Build(head, 0, tip.Height + 1));
            Assert.Equal(upper.EpochHash, other.EpochHash);
            Assert.Equal(one.Casters.Select(c => c.Address), other.Casters.Select(c => c.Address));
            Assert.Equal(CasterMembershipStore.ComputeRecordHash(other), other.RecordHash);
        });

        /// <summary>Many ask for the election at once when none is kept: one of them computes it, and the others are given its answer.</summary>
        [Fact]
        public Task ManyThatAskForAnElectionAtOnce_HaveItComputedOnce() => WithSlashing(async () =>
        {
            await StalledSince62(Heard.EveryVote, 40);
            var count = Counting();
            var tip = Globals.LastBlock;
            VreeElection.ClearCachesForTests();
            var one = await count("one", () => Task.FromResult(VreeElection.EpochForStall(tip.Height, tip.Hash)));
            VreeElection.ClearCachesForTests();
            using var start = new System.Threading.Barrier(8);
            var many = await count("eight", () => Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                Assert.Equal(35, VreeElection.EpochForStall(tip.Height, tip.Hash)!.Electors.Count);
            }, TaskCreationOptions.LongRunning))));
            Assert.Equal(35, BondRows(one));
            Assert.Equal(35, BondRows(many));
        });

        /// <summary>What an election's seed takes from its anchor block, the hash or the VRF mix, is read without the rest of the block.</summary>
        [Fact]
        public async Task AnElectionsSeed_IsReadWithoutItsBlock()
        {
            await StalledSince62(Heard.EveryVote);
            var tip = Globals.LastBlock;
            Elect();
            Api().GetElectionSignature(tip.Height, 0);
            var count = Counting();
            var again = await count("signature again", () => { Assert.NotEmpty(Answered<VreeSignatureAnswer>(Api().GetElectionSignature(tip.Height, 0)).Signature); return Task.CompletedTask; });
            Assert.NotEmpty(again.Blocks);
            Assert.DoesNotContain(again.Blocks, b => b.Fields == "$");

            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 5_000, Hash = Hex(5_000), VrfMix = "mix", Transactions = new List<Transaction>() });
            var fields = await count("hash and mix", () =>
            {
                Assert.Equal((Hex(5_000), "mix"), (VrfSeed.BlockHashAt(5_000), VrfSeed.MixAt(5_000)));
                Assert.Equal((null, null), (VrfSeed.BlockHashAt(5_001), VrfSeed.MixAt(5_001)));
                Assert.Null(VrfSeed.MixAt(tip.Height));                                            // a block without one
                return Task.CompletedTask;
            });
            Assert.DoesNotContain(fields.Blocks, b => b.Fields == "$");
        }

        /// <summary>
        /// A caster's reach set at a tip whose block slashes one seat. The tip is rolled back, and another block at its height slashes another
        /// seat: the set kept for the first is not given for the second, though it is asked for by the height alone.
        /// </summary>
        [Fact]
        public Task AReachSet_IsNotTheOneOfAnotherBlockAtItsHeight() => WithSlashing(async () =>
        {
            await NetworkWithCommittee(12);
            await Through(700);
            await TakeSnapshot();
            var office = Office.Select(s => s.Address).ToHashSet(StringComparer.Ordinal);
            var slashed = _seats[^1].Address;
            StateData.ApplyStepForTests = h =>
            {
                if (h != 701) return;
                var bond = ValidatorBond.Row(slashed)!;
                bond.SlashedAtHeight = h;
                Assert.True(DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Update(bond));
            };
            await Apply(701);
            Assert.DoesNotContain(slashed, VreeElection.ReachSetFor(701, Hex(701), office)!.Electors.Keys);
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            slashed = _seats[^2].Address;
            await Apply(701);
            var now = VreeElection.ReachSetFor(701, Hex(701), office)!.Electors.Keys;
            Assert.Contains(_seats[^1].Address, now);
            Assert.DoesNotContain(slashed, now);
        });

        /// <summary>
        /// While a validator judges whether the committee keeps votes back, a record that puts another in office is adopted, and then taken back
        /// with the block that carried it. What was read from that record is not the answer for the committee in office.
        /// </summary>
        [Fact]
        public async Task ARecordAdoptedDuringTheJudging_AndTakenBack_LeavesNoAnswer()
        {
            await StalledSince62(Heard.EveryVote);
            await Apply(Globals.LastBlock.Height + 1);
            var tip = Globals.LastBlock.Height;
            var before = CasterMembershipStore.RecordsFrom(1);
            var reads = BridgeStoreReads.OpenAttestation();
            await reads.DuringAsync(() =>
            {
                reads.BeforeQuery = _ => { reads.BeforeQuery = null; PutInOffice(_seats.Skip(5), 1, tip, VreeElection.EmergencyElectionChangeType); };
                Assert.Null(Finality.CommitteeCensorsVotes(tip));
                return Task.CompletedTask;
            });
            Assert.True(CasterMembershipStore.RestoreRecordsFrom(CasterMembershipStore.GetCurrent()!, before));
            Assert.StartsWith("no checkpoint justified since epoch 62", Finality.CommitteeCensorsVotes(tip));
        }
    }
}
