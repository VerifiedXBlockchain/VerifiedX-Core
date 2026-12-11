using LiteDB;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The check to run before Globals.SlashBurnHeight is set, and again before the gate is reached: every committee member,
    /// every elector of the election an emergency at the tip or the open term's rotation would hold, and every hard-coded
    /// seed of this network that <see cref="ValidatorBond.DepartedAmong"/> would drop, as of the tip, with why (slashed,
    /// exit recorded, or no bond holding a stake). From the gate such a member counts for nothing, such an elector signs for
    /// no election, and a seed reset that seats such a seed is refused (CasterMembershipStore.SeatsDepartedRefusal), which a
    /// stalled chain cannot repair. An empty list is the go. Read-only, and read whatever the gate is: it only reports.
    /// </summary>
    public static class SlashBurnGateReadout
    {
        public const string CommitteeRole = "committee";
        public const string EmergencyElectorRole = "elector (an emergency election at the tip)";
        public const string RotationElectorRole = "elector (the open term's rotation)";
        public const string SeedRole = "hard-coded seed";

        public sealed class Departed
        {
            public string Address { get; init; } = "";
            public List<string> Roles { get; init; } = new();
            public string Reason { get; init; } = "";
        }

        public sealed class Report
        {
            /// <summary>The tip the rows are read on; the addresses are judged as a block after it would judge them.</summary>
            public long TipHeight { get; init; }
            public long JudgedAtHeight { get; init; }
            /// <summary>Globals.SlashBurnHeight; long.MaxValue while unset.</summary>
            public long SlashBurnHeight { get; init; }
            public bool GateSet => SlashBurnHeight != long.MaxValue;
            public int CommitteeMembers { get; init; }
            public int Electors { get; init; }
            public int Seeds { get; init; }
            /// <summary>Every address at least one of those roles names that would be dropped, with its roles and why.</summary>
            public List<Departed> Departed { get; init; } = new();
            /// <summary>Anything that could not be read: the readout is incomplete while this has entries.</summary>
            public List<string> Unread { get; init; } = new();
            /// <summary>Whether nothing would be dropped and everything was read: the runbook's go for setting the gate.</summary>
            public bool Clear => Departed.Count == 0 && Unread.Count == 0;
        }

        /// <summary>Test seams: the sets read at the tip.</summary>
        internal static Func<long, IEnumerable<string>> CommitteeAt = DefaultCommitteeAt;
        internal static Func<Models.Block, (IEnumerable<string>? Emergency, IEnumerable<string>? Rotation)> ElectorsAt = DefaultElectorsAt;
        internal static Func<IEnumerable<string>> HardCodedSeeds = DefaultSeeds;

        /// <summary>The readout as of this node's tip (<see cref="Report"/>).</summary>
        public static Report Compute(LiteDatabase? db = null)
        {
            var tip = Globals.LastBlock;
            var tipHeight = tip?.Height ?? -1;
            var judgedAt = tipHeight + 1;
            var roles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var unread = new List<string>();
            int committee = 0, electors = 0, seeds = 0;

            void Add(IEnumerable<string>? addresses, string role, ref int count)
            {
                foreach (var a in (addresses ?? Enumerable.Empty<string>()).Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal))
                {
                    if (!roles.TryGetValue(a, out var list)) roles[a] = list = new List<string>();
                    if (!list.Contains(role)) { list.Add(role); count++; }
                }
            }

            try { Add(CommitteeAt(judgedAt), CommitteeRole, ref committee); }
            catch (Exception ex) { unread.Add($"the committee: {ex.GetType().Name}: {ex.Message}"); }

            if (tip != null)
            {
                try
                {
                    var (emergency, rotation) = ElectorsAt(tip);
                    Add(emergency, EmergencyElectorRole, ref electors);
                    Add(rotation, RotationElectorRole, ref electors);
                }
                catch (Exception ex) { unread.Add($"the electors: {ex.GetType().Name}: {ex.Message}"); }
            }

            try { Add(HardCodedSeeds(), SeedRole, ref seeds); }
            catch (Exception ex) { unread.Add($"the hard-coded seeds: {ex.GetType().Name}: {ex.Message}"); }

            var departed = new List<Departed>();
            foreach (var (address, held) in roles.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                string? reason;
                try { reason = ValidatorBond.DepartureReason(ValidatorBond.Row(address, db), judgedAt, db); }
                catch (Exception ex) { unread.Add($"the bond of {address}: {ex.GetType().Name}: {ex.Message}"); continue; }
                if (reason != null) departed.Add(new Departed { Address = address, Roles = held, Reason = reason });
            }

            return new Report
            {
                TipHeight = tipHeight, JudgedAtHeight = judgedAt, SlashBurnHeight = Globals.SlashBurnHeight,
                CommitteeMembers = committee, Electors = electors, Seeds = seeds, Departed = departed, Unread = unread,
            };
        }

        /// <summary>One line for the node's log.</summary>
        public static string Line(Report r)
        {
            var gate = r.GateSet ? $"SlashBurnHeight {r.SlashBurnHeight}" : "SlashBurnHeight unset";
            var head = $"SLASH-GATE readout at tip {r.TipHeight} ({gate}): {r.CommitteeMembers} committee, {r.Electors} electors, {r.Seeds} seeds read";
            if (r.Clear) return head + "; none would be dropped.";
            var parts = r.Departed.Select(d => $"{d.Address} [{string.Join(", ", d.Roles)}] {d.Reason}").ToList();
            var text = parts.Count == 0 ? head : $"{head}; {parts.Count} would be dropped: {string.Join("; ", parts)}";
            return r.Unread.Count == 0 ? text + "." : $"{text}; not read: {string.Join("; ", r.Unread)}.";
        }

        /// <summary>The readout in the node's log at startup. A failure to compute it is logged, never thrown.</summary>
        public static void LogAtStartup()
        {
            try { LogUtility.Log(Line(Compute()), "SlashBurnGateReadout.LogAtStartup()"); }
            catch (Exception ex) { LogUtility.Log($"SLASH-GATE readout failed: {ex.GetType().Name}: {ex.Message}", "SlashBurnGateReadout.LogAtStartup()"); }
        }

        /// <summary>The certificate's committee for the next block, with the bridge's (the same record, or this network's seeds without one).</summary>
        private static IEnumerable<string> DefaultCommitteeAt(long height) =>
            ConsensusCertificateVerifier.AttestorsForHeight(height)
                .Union(VerifiedXCore.Bitcoin.Services.BridgeCasterConsensus.GetCommitteeForHeight(height), StringComparer.Ordinal);

        /// <summary>
        /// The electors of the emergency election a stall at the tip would hold, and of the rotation ending the open elected
        /// term once its lapse is reached (null before it, or without a term).
        /// </summary>
        private static (IEnumerable<string>? Emergency, IEnumerable<string>? Rotation) DefaultElectorsAt(Models.Block tip)
        {
            var emergency = string.IsNullOrEmpty(tip.Hash) ? null : VreeElection.EpochForStall(tip.Height, tip.Hash)?.Electors.Keys.ToList();
            var head = CasterMembershipStore.GetCurrent();
            var governing = head != null && head.ChangeType == VreeElection.ScheduledRotationChangeType && head.EffectiveFromHeight > tip.Height
                ? CasterMembershipStore.GetBySeq(head.RecordSeq - 1) : head;
            var term = VreeElection.TermOf(governing, CasterMembershipStore.GetBySeq);
            var rotation = term != null && governing != null ? VreeElection.EpochForRotation(term, governing)?.Electors.Keys.ToList() : null;
            return (emergency, rotation);
        }

        /// <summary>This network's hard-coded seeds: the set a seed reset must seat exactly (CasterMembershipStore.ValidateBootstrapReset).</summary>
        private static IEnumerable<string> DefaultSeeds() =>
            SeedNodeService.GetBootstrapSeedPeers().Select(p => p.ValidatorAddress).Where(a => !string.IsNullOrEmpty(a))!;
    }
}
