using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The slashing gate's readout lists, as of the tip and whatever SlashBurnHeight is, every committee member, elector and
    /// hard-coded seed that ValidatorBond.DepartedAmong would drop at the gate (slashed, exited, or holding no bond), with
    /// why; empty and fully read is the go. A seed reset seats exactly the hard-coded seeds, so from the gate one unbonded or
    /// exited seed makes every reset invalid: the case the readout exists to catch before the height is set.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SlashBurnGateReadoutTests : IDisposable
    {
        private const long Tip = 5_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorIsTestNet;
        private readonly bool _priorIsCustomTestNet;
        private readonly Block _priorLastBlock;
        private readonly long _priorBurn;
        private readonly Func<long, IEnumerable<string>> _priorCommittee = SlashBurnGateReadout.CommitteeAt;
        private readonly Func<Block, (IEnumerable<string>? Emergency, IEnumerable<string>? Rotation)> _priorElectors = SlashBurnGateReadout.ElectorsAt;
        private readonly Func<IEnumerable<string>> _priorSeeds = SlashBurnGateReadout.HardCodedSeeds;
        private readonly List<string> _seeds;

        public SlashBurnGateReadoutTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"slash_gate_readout_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorIsTestNet = Globals.IsTestNet;
            _priorIsCustomTestNet = Globals.IsCustomTestNet;
            _priorLastBlock = Globals.LastBlock;
            _priorBurn = Globals.SlashBurnHeight;
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.SlashBurnHeight = long.MaxValue;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Tip, Hash = "tip" };
            _seeds = SeedNodeService.GetBootstrapSeedPeers().Select(p => p.ValidatorAddress).Where(a => !string.IsNullOrEmpty(a)).Select(a => a!)
                .OrderBy(a => a, StringComparer.Ordinal).ToList();
        }

        public void Dispose()
        {
            SlashBurnGateReadout.CommitteeAt = _priorCommittee;
            SlashBurnGateReadout.ElectorsAt = _priorElectors;
            SlashBurnGateReadout.HardCodedSeeds = _priorSeeds;
            try { DbContext.CloseDB(); } catch { }
            Globals.SlashBurnHeight = _priorBurn;
            Globals.LastBlock = _priorLastBlock;
            Globals.IsTestNet = _priorIsTestNet;
            Globals.IsCustomTestNet = _priorIsCustomTestNet;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void BondOf(string address, long? slashedAt = null, long exitHeight = 0, bool released = false, long bondedAt = 1) =>
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                .Upsert(new ValidatorBondRow { Address = address, BondedAtHeight = bondedAt, SlashedAtHeight = slashedAt, ExitHeight = exitHeight, Released = released });

        private static void Unbond(string address) => DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Delete(address);

        private static readonly string[] Committee = { "RCommitteeA", "RCommitteeB", "RCommitteeC", "RCommitteeD", "RCommitteeE" };
        private static readonly string[] Emergency = { "RElector1", "RElector2", "RElector3" };
        private static readonly string[] Rotation = { "RElector3", "RElector4" };

        private void Seams()
        {
            SlashBurnGateReadout.CommitteeAt = _ => Committee;
            SlashBurnGateReadout.ElectorsAt = _ => (Emergency, Rotation);
        }

        [Fact]
        public void EveryoneBonded_IsClear_WhetherOrNotTheGateIsSet()
        {
            Seams();
            foreach (var a in Committee.Concat(Emergency).Concat(Rotation).Concat(_seeds)) BondOf(a);
            var report = SlashBurnGateReadout.Compute();
            Assert.True(report.Clear, SlashBurnGateReadout.Line(report));
            Assert.Equal((Tip, Tip + 1, false), (report.TipHeight, report.JudgedAtHeight, report.GateSet));
            Assert.Equal((5, 5, _seeds.Count), (report.CommitteeMembers, report.Electors, report.Seeds));
            Assert.Contains("none would be dropped", SlashBurnGateReadout.Line(report));

            Globals.SlashBurnHeight = Tip - 100;
            Assert.True(SlashBurnGateReadout.Compute().Clear);
        }

        /// <summary>
        /// Every way of departing is listed, with each role the address holds and why; ungated, it reports what DepartedAmong
        /// drops once the gate is reached, and exactly that. A member whose exit is recorded by the next block still holds its roles.
        /// </summary>
        [Fact]
        public void TheReadout_ListsEveryDepartedRoleHolderWithWhy_ExactlyAsDepartedAmongWouldDropThem()
        {
            Assert.NotEmpty(_seeds);
            Seams();
            var everyone = Committee.Concat(Emergency).Concat(Rotation).Concat(_seeds).Distinct().ToList();
            foreach (var a in everyone) BondOf(a);
            BondOf(Committee[0], slashedAt: Tip - 10);
            BondOf(Committee[1], exitHeight: Tip);                // recorded by the tip's block
            BondOf(Committee[2], exitHeight: Tip + 1);            // its exit is the next block's: still a member
            Unbond(Emergency[0]);                                  // no bond row
            BondOf(Rotation[0], released: true);                   // RElector3: both electorates, released
            BondOf(Rotation[1], bondedAt: Tip + 1);                // RElector4: registered by the next block only
            Unbond(_seeds[0]);                                     // a hard-coded seed without a bond

            var report = SlashBurnGateReadout.Compute();
            Assert.False(report.Clear);
            var byAddress = report.Departed.ToDictionary(d => d.Address, StringComparer.Ordinal);
            Assert.Equal(new[] { Committee[0], Committee[1], Emergency[0], Rotation[0], Rotation[1], _seeds[0] }.OrderBy(a => a, StringComparer.Ordinal),
                byAddress.Keys.OrderBy(a => a, StringComparer.Ordinal));
            Assert.Equal($"slashed at block {Tip - 10}", byAddress[Committee[0]].Reason);
            Assert.Equal($"exit recorded at block {Tip}", byAddress[Committee[1]].Reason);
            Assert.Equal("no validator bond", byAddress[Emergency[0]].Reason);
            Assert.Equal("bond released: it held no stake", byAddress[Rotation[0]].Reason);
            Assert.Equal($"no bond held a stake at block {Tip}", byAddress[Rotation[1]].Reason);
            Assert.Equal("no validator bond", byAddress[_seeds[0]].Reason);
            Assert.Equal(new[] { SlashBurnGateReadout.CommitteeRole }, byAddress[Committee[0]].Roles);
            Assert.Equal(new[] { SlashBurnGateReadout.EmergencyElectorRole, SlashBurnGateReadout.RotationElectorRole }, byAddress[Rotation[0]].Roles);
            Assert.Equal(new[] { SlashBurnGateReadout.SeedRole }, byAddress[_seeds[0]].Roles);
            var line = SlashBurnGateReadout.Line(report);
            Assert.Contains("6 would be dropped", line);
            Assert.Contains($"{_seeds[0]} [{SlashBurnGateReadout.SeedRole}] no validator bond", line);

            // Ungated it reads what the gate will drop; below the gate DepartedAmong drops nothing, from it exactly these.
            Assert.Empty(ValidatorBond.DepartedAmong(everyone, Tip + 1));
            Globals.SlashBurnHeight = Tip + 1;
            Assert.Equal(byAddress.Keys.OrderBy(a => a, StringComparer.Ordinal), ValidatorBond.DepartedAmong(everyone, Tip + 1).OrderBy(a => a, StringComparer.Ordinal));
            Assert.Equal(byAddress.Keys.OrderBy(a => a, StringComparer.Ordinal), SlashBurnGateReadout.Compute().Departed.Select(d => d.Address).OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>A set that cannot be read is named, and the readout is not clear: an incomplete readout is no go.</summary>
        [Fact]
        public void ASetThatCannotBeRead_IsNamed_AndTheReadoutIsNotClear()
        {
            Seams();
            foreach (var a in Committee.Concat(_seeds)) BondOf(a);
            SlashBurnGateReadout.ElectorsAt = _ => throw new InvalidOperationException("no epoch");
            var report = SlashBurnGateReadout.Compute();
            Assert.Empty(report.Departed);
            Assert.False(report.Clear);
            Assert.Contains("the electors: InvalidOperationException: no epoch", Assert.Single(report.Unread));
            Assert.Contains("not read: the electors", SlashBurnGateReadout.Line(report));
        }

        /// <summary>The route answers with the line and the readout, gate set or not; the defaults read this network's seeds.</summary>
        [Fact]
        public async Task TheRoute_AnswersTheReadout()
        {
            Assert.NotEmpty(_seeds);
            foreach (var a in _seeds.Skip(1)) BondOf(a);
            var json = JObject.Parse(await new VBTCController().GetSlashGateReadout());
            Assert.True(json["Success"]!.Value<bool>(), json.ToString());
            var readout = json["Readout"]!;
            Assert.Equal(Tip, readout["TipHeight"]!.Value<long>());
            Assert.False(readout["Clear"]!.Value<bool>());
            Assert.Equal(_seeds.Count, readout["Seeds"]!.Value<int>());
            var departed = readout["Departed"]!.ToObject<List<SlashBurnGateReadout.Departed>>()!;
            Assert.Contains(departed, d => d.Address == _seeds[0] && d.Roles.Contains(SlashBurnGateReadout.SeedRole) && d.Reason == "no validator bond");
            Assert.StartsWith($"SLASH-GATE readout at tip {Tip} (SlashBurnHeight unset)", json["Message"]!.Value<string>());
        }

        /// <summary>
        /// From the gate a seed reset that seats a seed holding no bond (no row, a released one) or one whose exit was recorded
        /// is refused, whatever its signatures: the reset must seat exactly the hard-coded seeds, so no valid reset exists
        /// until that seed bonds. Below the gate, and once the seed holds a bond, the seating is not what refuses it.
        /// </summary>
        [Theory]
        [InlineData("no bond row")]
        [InlineData("released")]
        [InlineData("exited")]
        public void ASeedReset_SeatingAnUnbondedOrExitedSeed_IsRefused(string how)
        {
            Assert.True(_seeds.Count >= 2);
            var seeds = SeedNodeService.GetBootstrapSeedPeers().Where(p => !string.IsNullOrEmpty(p.ValidatorAddress))
                .Select(p => new CasterInfo { Address = p.ValidatorAddress!, PeerIP = (p.PeerIP ?? "").Replace("::ffff:", ""), PublicKey = p.ValidatorPublicKey ?? "" })
                .OrderBy(c => c.Address, StringComparer.Ordinal).ToList();
            var prev = new CasterMembershipRecord
            {
                RecordSeq = 7, EffectiveFromHeight = Tip - 500, RecordHash = new string('a', 64), ChangeType = "Promotion",
                Casters = Committee.Take(3).Select(a => new CasterInfo { Address = a, PeerIP = "10.0.0.1", PublicKey = "04" }).ToList(),
            };
            var reset = new CasterMembershipRecord
            {
                RecordSeq = 8, EffectiveFromHeight = Tip + 1, PrevRecordHash = prev.RecordHash, ChangeType = CasterMembershipStore.BootstrapResetChangeType,
                Casters = seeds, Signatures = seeds.Take(2).Select(s => new RecordSignature { SignerAddress = s.Address, Signature = "00" }).ToList(),
            };
            reset.RecordHash = CasterMembershipStore.ComputeRecordHash(reset);
            foreach (var s in _seeds) BondOf(s);
            var seed = _seeds[^1];
            switch (how)
            {
                case "no bond row": Unbond(seed); break;
                case "released": BondOf(seed, released: true); break;
                default: BondOf(seed, exitHeight: Tip - 1); break;
            }

            Globals.SlashBurnHeight = Tip - 100;
            Assert.False(CasterMembershipStore.ValidateSuccessor(prev, reset, out var refused, atHeight: Tip));
            Assert.Contains(how == "exited" ? $"seats {seed}, exited before block {Tip + 1}" : $"seats {seed}, which held no validator bond before block {Tip + 1}", refused);
            Assert.NotNull(CasterMembershipStore.SeatsDepartedRefusal(prev, reset, Tip + 1));
            Assert.Contains(SlashBurnGateReadout.Compute().Departed, d => d.Address == seed && d.Roles.Contains(SlashBurnGateReadout.SeedRole));

            // Below the gate, or once the seed is bonded again, the seating refuses nothing (the signatures here are junk).
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Null(CasterMembershipStore.SeatsDepartedRefusal(prev, reset, Tip + 1));
            Globals.SlashBurnHeight = Tip - 100;
            BondOf(seed);
            Assert.Null(CasterMembershipStore.SeatsDepartedRefusal(prev, reset, Tip + 1));
            Assert.False(CasterMembershipStore.ValidateSuccessor(prev, reset, out var other, atHeight: Tip));
            Assert.DoesNotContain("seats", other);
        }
    }
}
