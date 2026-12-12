using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Sep 20–21 2026, testnet halted 16h at 975,533. The root pattern: every recovery mechanism was
    /// gated on a condition the failure itself made permanently true. These tests pin the pure
    /// decisions behind each fix so the pattern cannot silently return:
    ///  • ONE-QUORUM: a single majority rule feeds every gate (no seed-only relaxation);
    ///  • COMMITTEE-CAP: a record larger than the pool is refused at write time;
    ///  • ROTATION-LIVENESS: an aborted rotation's signed-seq mark expires instead of latching;
    ///  • SELF-HEAL maturity: height OR wall-clock, so a halted chain can still promote;
    ///  • WATCHDOG: only a real height change resets it;
    ///  • BOOTSTRAP-RESET: survey verdicts are fail-safe, and the ladder never proposes on blindness,
    ///    a peer ahead, a hash disagreement, or an undecidable committee without an operator.
    /// </summary>
    public class SelfHealDeadlockTests
    {
        // ── ONE-QUORUM ───────────────────────────────────────────────────

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(3, 2)]
        [InlineData(4, 3)]
        [InlineData(5, 3)]
        [InlineData(6, 4)]
        public void Quorum_IsMajority_FlooredAtOne(int n, int expected)
        {
            Assert.Equal(expected, ConsensusQuorum.Required(n));
        }

        [Fact]
        public void Quorum_ZeroDenominator_IsUnsatisfiable()
        {
            Assert.Equal(int.MaxValue, ConsensusQuorum.Required(0));
        }

        // ── COMMITTEE-CAP ────────────────────────────────────────────────

        private static CasterMembershipRecord Rec(long seq, long eff, string prev, string changeType, int casterCount)
        {
            var r = new CasterMembershipRecord
            {
                RecordSeq = seq,
                EffectiveFromHeight = eff,
                PrevRecordHash = prev,
                ChangeType = changeType,
                ChangedAddress = $"x{casterCount}",
                Casters = Enumerable.Range(1, casterCount).Select(i => new CasterInfo { Address = $"x{i}", PeerIP = $"10.0.0.{i}", PublicKey = $"pk{i}" }).ToList(),
                Signatures = new List<RecordSignature>()
            };
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            return r;
        }

        [Fact]
        public void CommitteeCap_RecordLargerThanPool_RefusedBeforeSignatures()
        {
            var prev = Rec(14, 1000, "p", "Promotion", CasterDiscoveryService.MaxCasters);
            var oversized = Rec(15, 1001, prev.RecordHash, "Promotion", CasterDiscoveryService.MaxCasters + 1);
            Assert.False(CasterMembershipStore.ValidateSuccessor(prev, oversized, out var reason));
            Assert.Contains("exceeds pool cap", reason);
        }

        [Fact]
        public void CommitteeCap_RecordAtPoolSize_PassesCapCheck()
        {
            var prev = Rec(14, 1000, "p", "Promotion", CasterDiscoveryService.MaxCasters - 1);
            var atCap = Rec(15, 1001, prev.RecordHash, "Promotion", CasterDiscoveryService.MaxCasters);
            // The records before prev are this test's (none), not whatever the node's record store holds when the test runs.
            CasterMembershipStore.ValidateSuccessor(prev, atCap, out var reason, bySeq: _ => null);
            Assert.DoesNotContain("exceeds pool cap", reason); // fails later on signatures, never on the cap
        }

        // ── ROTATION-LIVENESS: mark release, by chain time ───────────────

        private const long Moving = 5; // a tip 5 s old: the chain is moving
        private const long Now = 1000 + 86_400; // a day after every mark below was signed

        private static CasterMembershipStore.SignedSeqMarker Mark(long effective) =>
            new() { Id = 16, RecordHash = "h", SetHash = "s", SignedAt = 1000, EffectiveFromHeight = effective };

        [Fact]
        public void StaleMark_HeadAtOrPastSeq_IsNeverReleased()
        {
            Assert.False(CasterMembershipStore.IsStaleAbortedMark(Mark(500), 16, headSeq: 16, tipHeight: 10_000, tipAgeSeconds: Moving, nowUnix: Now));
            Assert.False(CasterMembershipStore.IsStaleAbortedMark(Mark(500), 16, headSeq: 16, tipHeight: 10_000, tipAgeSeconds: long.MaxValue, nowUnix: Now));
        }

        [Fact]
        public void StaleMark_HoldsWhileItsCandidateCouldStillBeAppended_HoweverOld()
        {
            // Wall-clock age no longer releases a mark: a withheld candidate could land after a replacement was signed.
            Assert.False(CasterMembershipStore.IsStaleAbortedMark(Mark(500), 16, headSeq: 15, tipHeight: 498, tipAgeSeconds: Moving, nowUnix: Now));
            Assert.False(CasterMembershipStore.IsStaleAbortedMark(Mark(500), 16, headSeq: 15, tipHeight: 500 + CasterMembershipStore.SignedMarkReleaseMarginBlocks - 1, tipAgeSeconds: Moving, nowUnix: Now));
        }

        [Fact]
        public void StaleMark_IsReleasedOnceItsEffectiveHeightIsBehindTheTip()
        {
            Assert.True(CasterMembershipStore.IsStaleAbortedMark(Mark(500), 16, headSeq: 15, tipHeight: 500 + CasterMembershipStore.SignedMarkReleaseMarginBlocks, tipAgeSeconds: Moving, nowUnix: Now));
        }

        [Fact]
        public void StaleMark_WrittenByThePreviousBuild_KeepsItsWallClockExpiry()
        {
            var legacy = Mark(0); // SignedAt 1000, no effective height
            Assert.False(CasterMembershipStore.IsStaleAbortedMark(legacy, 16, headSeq: 15, tipHeight: 10_000, tipAgeSeconds: Moving, nowUnix: 1000 + CasterMembershipStore.LegacyMarkExpirySeconds - 1));
            Assert.True(CasterMembershipStore.IsStaleAbortedMark(legacy, 16, headSeq: 15, tipHeight: 0, tipAgeSeconds: Moving, nowUnix: 1000 + CasterMembershipStore.LegacyMarkExpirySeconds));
            legacy.SignedAt = 0; // older still: no timestamp, never expires
            Assert.False(CasterMembershipStore.IsStaleAbortedMark(legacy, 16, headSeq: 15, tipHeight: 10_000, tipAgeSeconds: Moving, nowUnix: Now));
        }

        [Fact]
        public void StaleMark_WhileTheChainIsStalled_IsReleasedForTheRecovery()
        {
            Assert.True(CasterMembershipStore.IsStaleAbortedMark(Mark(500), 16, headSeq: 15, tipHeight: 498, tipAgeSeconds: CasterMembershipStore.BootstrapResetMinStallSeconds, nowUnix: Now));
            Assert.False(CasterMembershipStore.IsStaleAbortedMark(Mark(500), 16, headSeq: 15, tipHeight: 498, tipAgeSeconds: CasterMembershipStore.BootstrapResetMinStallSeconds - 1, nowUnix: Now));
        }

        [Fact]
        public void EffectiveHeight_HasPassedAtOrBelowTheTip()
        {
            Assert.True(CasterMembershipStore.EffectiveHeightHasPassed(500, 500));
            Assert.True(CasterMembershipStore.EffectiveHeightHasPassed(499, 500));
            Assert.False(CasterMembershipStore.EffectiveHeightHasPassed(501, 500));
            Assert.False(CasterMembershipStore.EffectiveHeightHasPassed(1, -1)); // no tip yet
        }

        // ── SELF-HEAL maturity ───────────────────────────────────────────

        [Fact]
        public void Maturity_HaltedChain_MaturesByWallClock()
        {
            // The 975,533 case: first seen at the frozen tip, Δheight stays 0 forever.
            var v = new NetworkValidator { Address = "x", FirstSeenAtHeight = 975533, FirstSeenAt = 1000 };
            Assert.False(CasterDiscoveryService.IsMatureCandidate(v, 975533, 1000 + CasterDiscoveryService.MaturitySeconds - 1, out _));
            Assert.True(CasterDiscoveryService.IsMatureCandidate(v, 975533, 1000 + CasterDiscoveryService.MaturitySeconds, out _));
        }

        [Fact]
        public void Maturity_ByHeight_StillWorks()
        {
            var v = new NetworkValidator { Address = "x", FirstSeenAtHeight = 100, FirstSeenAt = 1000 };
            Assert.True(CasterDiscoveryService.IsMatureCandidate(v, 100 + CasterDiscoveryService.MaturityBlocks, 1001, out _));
            Assert.False(CasterDiscoveryService.IsMatureCandidate(v, 100 + CasterDiscoveryService.MaturityBlocks - 1, 1001, out _));
        }

        [Fact]
        public void Maturity_UnknownFirstSeen_TreatedAsMature()
        {
            var v = new NetworkValidator { Address = "x", FirstSeenAtHeight = 0, FirstSeenAt = 0 };
            Assert.True(CasterDiscoveryService.IsMatureCandidate(v, 5000, 1, out _));
        }

        // ── WATCHDOG ─────────────────────────────────────────────────────

        [Fact]
        public void Watchdog_OnlyHeightChangeResets_AndEscalationRepeats()
        {
            var s = new ChainProgressWatchdog.State();
            Assert.Equal(ChainProgressWatchdog.Level.Moving, ChainProgressWatchdog.Evaluate(s, 100, 0));
            Assert.Equal(ChainProgressWatchdog.Level.Quiet, ChainProgressWatchdog.Evaluate(s, 100, ChainProgressWatchdog.WarnAfterSeconds - 1));
            Assert.Equal(ChainProgressWatchdog.Level.Warn, ChainProgressWatchdog.Evaluate(s, 100, ChainProgressWatchdog.WarnAfterSeconds));
            Assert.Equal(ChainProgressWatchdog.Level.Quiet, ChainProgressWatchdog.Evaluate(s, 100, ChainProgressWatchdog.WarnAfterSeconds + 1)); // warn once
            Assert.Equal(ChainProgressWatchdog.Level.Escalate, ChainProgressWatchdog.Evaluate(s, 100, ChainProgressWatchdog.EscalateAfterSeconds));
            Assert.Equal(ChainProgressWatchdog.Level.Quiet, ChainProgressWatchdog.Evaluate(s, 100, ChainProgressWatchdog.EscalateAfterSeconds + 1));
            Assert.Equal(ChainProgressWatchdog.Level.Escalate, ChainProgressWatchdog.Evaluate(s, 100, ChainProgressWatchdog.EscalateAfterSeconds + ChainProgressWatchdog.RepeatEverySeconds));
            // A real block resets everything — a "successful round" that commits nothing cannot.
            Assert.Equal(ChainProgressWatchdog.Level.Moving, ChainProgressWatchdog.Evaluate(s, 101, ChainProgressWatchdog.EscalateAfterSeconds + ChainProgressWatchdog.RepeatEverySeconds + 1));
            Assert.Equal(ChainProgressWatchdog.Level.Quiet, ChainProgressWatchdog.Evaluate(s, 101, ChainProgressWatchdog.EscalateAfterSeconds + ChainProgressWatchdog.RepeatEverySeconds + 2));
        }

        // ── BOOTSTRAP-RESET survey ───────────────────────────────────────

        private static NetworkStallSurvey.Node N(string ip, bool committee = false) => new() { Ip = ip, Address = "a" + ip, IsCommittee = committee };
        private static NetworkStallSurvey.Reply R(string ip, long h, string hash = "H") => new() { Ip = ip, Height = h, TipHash = hash };

        private static readonly List<NetworkStallSurvey.Node> SixKnown = new()
        {
            N("1", committee: true), N("2", committee: true), N("3", committee: true), N("4"), N("5"), N("6")
        };

        [Fact]
        public void Survey_PeerAhead_VetoesRegardlessOfReach()
        {
            var replies = new List<NetworkStallSurvey.Reply> { R("1", 101) }; // one responder, but AHEAD
            var r = NetworkStallSurvey.Evaluate(SixKnown, replies, 100, "H", 2);
            Assert.Equal(NetworkStallSurvey.Verdict.PeerAhead, r.Verdict);
        }

        [Fact]
        public void Survey_HashDisagreement_IsAForkNotAStall()
        {
            var replies = new List<NetworkStallSurvey.Reply> { R("1", 100), R("2", 100), R("3", 100), R("4", 100, "OTHER"), R("5", 100), R("6", 100) };
            var r = NetworkStallSurvey.Evaluate(SixKnown, replies, 100, "H", 2);
            Assert.Equal(NetworkStallSurvey.Verdict.HashDisagreement, r.Verdict);
        }

        [Fact]
        public void Survey_InsufficientReach_BlindIsNotStalled()
        {
            // The connection-leak fear: only 2 of 6 answer (below 50%), both stalled — must NOT be a stall.
            var replies = new List<NetworkStallSurvey.Reply> { R("1", 100), R("2", 100) };
            var r = NetworkStallSurvey.Evaluate(SixKnown, replies, 100, "H", 2);
            Assert.Equal(NetworkStallSurvey.Verdict.InsufficientReach, r.Verdict);
        }

        [Fact]
        public void Survey_CommitteeMajorityUnreachable_IsUndecidable()
        {
            // Enough reach overall, but only 1 of 3 committee members answered (quorum 2).
            var replies = new List<NetworkStallSurvey.Reply> { R("1", 100), R("4", 100), R("5", 100), R("6", 100) };
            var r = NetworkStallSurvey.Evaluate(SixKnown, replies, 100, "H", 2);
            Assert.Equal(NetworkStallSurvey.Verdict.CommitteeUnreachable, r.Verdict);
            Assert.Equal(1, r.CommitteeResponded);
        }

        [Fact]
        public void Survey_ProvenStall_OnlyWhenEveryGatePasses()
        {
            var replies = new List<NetworkStallSurvey.Reply> { R("1", 100), R("2", 100), R("4", 100), R("5", 100) };
            var r = NetworkStallSurvey.Evaluate(SixKnown, replies, 100, "H", 2);
            Assert.Equal(NetworkStallSurvey.Verdict.Stalled, r.Verdict);
            Assert.Equal(4, r.Responded);
            Assert.Equal(2, r.CommitteeResponded);
        }

        // ── BOOTSTRAP-RESET ladder ───────────────────────────────────────

        private static readonly long Stale = CasterMembershipStore.BootstrapResetMinStallSeconds;

        [Fact]
        public void Ladder_NotStalledLongEnough_NeverProposes()
        {
            var s = new BootstrapResetService.State { Consecutive = 2 };
            Assert.Equal(BootstrapResetService.Decision.NotStalledYet, BootstrapResetService.Decide(s, 0, Stale - 1, false, NetworkStallSurvey.Verdict.Stalled));
            Assert.Equal(0, s.Consecutive);
        }

        [Fact]
        public void Ladder_SeedsCanMeetQuorum_NoResetNeeded()
        {
            var s = new BootstrapResetService.State();
            Assert.Equal(BootstrapResetService.Decision.QuorumReachableBySeeds, BootstrapResetService.Decide(s, 0, Stale, true, NetworkStallSurvey.Verdict.Stalled));
        }

        [Fact]
        public void Ladder_ProposesOnlyAfterConsecutiveProvenStalls()
        {
            var s = new BootstrapResetService.State();
            for (var i = 1; i < BootstrapResetService.RequiredConsecutiveSurveys; i++)
                Assert.Equal(BootstrapResetService.Decision.StreakAdvanced, BootstrapResetService.Decide(s, 0, Stale, false, NetworkStallSurvey.Verdict.Stalled));
            Assert.Equal(BootstrapResetService.Decision.Propose, BootstrapResetService.Decide(s, 0, Stale, false, NetworkStallSurvey.Verdict.Stalled));
        }

        [Fact]
        public void Ladder_AnyVeto_ResetsTheStreak()
        {
            var s = new BootstrapResetService.State { Consecutive = 2 };
            Assert.Equal(BootstrapResetService.Decision.StreakReset, BootstrapResetService.Decide(s, 0, Stale, false, NetworkStallSurvey.Verdict.PeerAhead));
            Assert.Equal(0, s.Consecutive);
            s.Consecutive = 2;
            Assert.Equal(BootstrapResetService.Decision.StreakReset, BootstrapResetService.Decide(s, 0, Stale, false, NetworkStallSurvey.Verdict.HashDisagreement));
            s.Consecutive = 2;
            Assert.Equal(BootstrapResetService.Decision.StreakReset, BootstrapResetService.Decide(s, 0, Stale, false, NetworkStallSurvey.Verdict.InsufficientReach));
        }

        [Fact]
        public void Ladder_CommitteeUnreachable_RequiresOperator_UnlessForced()
        {
            var s = new BootstrapResetService.State { Consecutive = 2 };
            Assert.Equal(BootstrapResetService.Decision.OperatorRequired, BootstrapResetService.Decide(s, 0, Stale, false, NetworkStallSurvey.Verdict.CommitteeUnreachable));
            Assert.Equal(0, s.Consecutive);

            s.ForceUntilUnix = 1000; // operator armed
            for (var i = 1; i < BootstrapResetService.RequiredConsecutiveSurveys; i++)
                Assert.Equal(BootstrapResetService.Decision.StreakAdvanced, BootstrapResetService.Decide(s, 10, Stale, false, NetworkStallSurvey.Verdict.CommitteeUnreachable));
            Assert.Equal(BootstrapResetService.Decision.Propose, BootstrapResetService.Decide(s, 10, Stale, false, NetworkStallSurvey.Verdict.CommitteeUnreachable));
        }

        [Fact]
        public void Ladder_ForceNeverOverridesAheadOrDisagreement()
        {
            var s = new BootstrapResetService.State { ForceUntilUnix = 1000, Consecutive = 2 };
            Assert.Equal(BootstrapResetService.Decision.StreakReset, BootstrapResetService.Decide(s, 10, Stale, false, NetworkStallSurvey.Verdict.PeerAhead));
            s.Consecutive = 2;
            Assert.Equal(BootstrapResetService.Decision.StreakReset, BootstrapResetService.Decide(s, 10, Stale, false, NetworkStallSurvey.Verdict.HashDisagreement));
        }

        [Fact]
        public void Ladder_ForceExpires()
        {
            var s = new BootstrapResetService.State { ForceUntilUnix = 1000 };
            Assert.Equal(BootstrapResetService.Decision.OperatorRequired, BootstrapResetService.Decide(s, 1000, Stale, false, NetworkStallSurvey.Verdict.CommitteeUnreachable));
        }

        // ── BOOTSTRAP-RESET acceptance: a moving chain refuses it ────────

        [Fact]
        public void ResetRecord_RefusedWhileOurTipIsFresh()
        {
            var candidate = Rec(16, 975534, "prev", CasterMembershipStore.BootstrapResetChangeType, 3);
            Assert.False(CasterMembershipStore.ValidateBootstrapReset(candidate, CasterMembershipStore.BootstrapResetMinStallSeconds - 1, out var reason));
            Assert.Contains("not stalled here", reason);
        }

        /// <summary>
        /// C-012: a reset was judged on the seeds' addresses alone, so it could install a seed with another PeerIP or
        /// PublicKey (and its co-signers check no entry). Each seed's entry must be the hardcoded one, as the proposer
        /// builds it.
        /// </summary>
        [Fact]
        public void ResetRecord_RefusedWhenItChangesASeedsEntry()
        {
            var seeds = SeedNodeService.GetBootstrapSeedPeers().Where(p => !string.IsNullOrEmpty(p.ValidatorAddress))
                .Select(p => new CasterInfo { Address = p.ValidatorAddress!, PeerIP = (p.PeerIP ?? "").Replace("::ffff:", ""), PublicKey = p.ValidatorPublicKey ?? "" })
                .OrderBy(c => c.Address, StringComparer.Ordinal).ToList();
            CasterMembershipRecord Reset(List<CasterInfo> casters)
            {
                var r = new CasterMembershipRecord
                {
                    RecordSeq = 16, EffectiveFromHeight = 975534, PrevRecordHash = "prev", ChangeType = CasterMembershipStore.BootstrapResetChangeType,
                    ChangedAddress = "", Casters = casters, Signatures = new List<RecordSignature>(),
                };
                r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
                return r;
            }

            Assert.False(CasterMembershipStore.ValidateBootstrapReset(Reset(seeds), Stale, out var reason));
            Assert.Contains("signatures", reason);                                    // the entries pass; unsigned here

            // An empty entry among the signatures is refused as a record, not met as an error where the signers are read.
            var withEmptyEntry = Reset(seeds);
            withEmptyEntry.Signatures.Add(null!);
            Assert.False(CasterMembershipStore.ValidateBootstrapReset(withEmptyEntry, Stale, out reason));
            Assert.Equal("a signature entry is empty", reason);

            var movedIp = seeds.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList();
            movedIp[0].PeerIP = "203.0.113.9";
            Assert.False(CasterMembershipStore.ValidateBootstrapReset(Reset(movedIp), Stale, out reason));
            Assert.Contains("entry from the hardcoded one", reason);

            var otherKey = seeds.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList();
            otherKey[^1].PublicKey = "04" + new string('a', 128);
            Assert.False(CasterMembershipStore.ValidateBootstrapReset(Reset(otherKey), Stale, out reason));
            Assert.Contains("entry from the hardcoded one", reason);

            var twice = seeds.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList();
            twice.Add(new CasterInfo { Address = seeds[0].Address, PeerIP = "203.0.113.9", PublicKey = seeds[0].PublicKey });   // the hardcoded entry first
            Assert.False(CasterMembershipStore.ValidateBootstrapReset(Reset(twice), Stale, out reason));
            Assert.Contains("lists a seed twice", reason);
        }
    }
}
