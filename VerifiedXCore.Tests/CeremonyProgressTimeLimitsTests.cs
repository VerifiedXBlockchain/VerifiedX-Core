using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The time limits around a vault creation's key ceremony count from its last progress, not from its start: a ceremony
    /// that drops a stalling validator and runs again may run past any one limit while it still goes on. The cleanup of held
    /// ceremonies times out one with no progress for its period and keeps a finished one for a full period after it ended;
    /// an S3C bridge run waits for its companion's ceremony while it progresses. Each attempt's start counts as progress.
    /// </summary>
    public class CeremonyProgressTimeLimitsTests
    {
        private static MPCCeremonyState Held(CeremonyStatus status, long initiated, long? lastProgress, long? completed = null)
        {
            var ceremony = new MPCCeremonyState
            {
                CeremonyId = "test-" + Guid.NewGuid().ToString("N"), OwnerAddress = "xOwner", Status = status,
                InitiatedTimestamp = initiated, LastProgressTimestamp = lastProgress, CompletedTimestamp = completed,
            };
            var ceremonies = (System.Collections.Concurrent.ConcurrentDictionary<string, MPCCeremonyState>)typeof(VBTCController)
                .GetField("_ceremonies", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            ceremonies[ceremony.CeremonyId] = ceremony;
            return ceremony;
        }

        [Fact]
        public void TheCleanup_TimesOutACeremonyOnlyAfterAnHourWithoutProgress_AndKeepsAResultAnHourAfterItEnded()
        {
            var now = TimeUtil.GetTime();
            var held = new List<MPCCeremonyState>();
            try
            {
                // Begun two hours ago and still going on: running.
                var progressing = Held(CeremonyStatus.Round2InProgress, now - 7200, now - 60);
                // No progress for more than an hour: timed out.
                var stalled = Held(CeremonyStatus.Round1InProgress, now - 7200, now - 3700);
                // Finished a minute ago after a long run: its result is kept.
                var lateResult = Held(CeremonyStatus.Completed, now - 7200, now - 60, completed: now - 60);
                // Finished more than an hour ago: removed.
                var oldResult = Held(CeremonyStatus.Completed, now - 7200, now - 3700, completed: now - 3700);
                held.AddRange(new[] { progressing, stalled, lateResult, oldResult });

                VBTCController.CleanupStaleCeremonies(3600, 3600);

                Assert.Equal(CeremonyStatus.Round2InProgress, progressing.Status);
                Assert.Equal(CeremonyStatus.TimedOut, stalled.Status);
                Assert.Same(lateResult, VBTCController.HeldCeremony(lateResult.CeremonyId));
                Assert.Null(VBTCController.HeldCeremony(oldResult.CeremonyId));
                Assert.NotNull(VBTCController.HeldCeremony(progressing.CeremonyId));
            }
            finally { foreach (var c in held) VBTCController.RemoveCeremony(c.CeremonyId); }
        }

        [Fact]
        public void TheCleanup_StillTimesOutACeremonyThatNeverMadeProgress()
        {
            var now = TimeUtil.GetTime();
            var never = Held(CeremonyStatus.Initiated, now - 3700, null);
            var fresh = Held(CeremonyStatus.Initiated, now - 60, null);
            try
            {
                VBTCController.CleanupStaleCeremonies(3600, 3600);
                Assert.Equal(CeremonyStatus.TimedOut, never.Status);
                Assert.Equal(CeremonyStatus.Initiated, fresh.Status);
            }
            finally { VBTCController.RemoveCeremony(never.CeremonyId); VBTCController.RemoveCeremony(fresh.CeremonyId); }
        }

        [Fact]
        public async Task TheBridgeRun_WaitsForAProgressingCeremonyPastTenMinutes_AndGivesUpOnOneWithoutProgress()
        {
            var priorClock = S3CAutoBridgeService.CeremonyClock;
            var priorPoll = S3CAutoBridgeService.CeremonyPoll;
            var now = TimeUtil.GetTime();
            var clock = now;
            S3CAutoBridgeService.CeremonyClock = () => clock;
            S3CAutoBridgeService.CeremonyPoll = TimeSpan.FromMilliseconds(10);
            // Begun twenty minutes ago, its last progress a minute ago.
            var progressing = Held(CeremonyStatus.Round2InProgress, now - 1200, now - 60);
            // Begun five minutes ago with no progress since (the clock then moves on while it is waited for).
            var stalled = Held(CeremonyStatus.Round1InProgress, now - 300, null);
            try
            {
                var waiting = S3CAutoBridgeService.WaitForCeremony(progressing.CeremonyId);
                await Task.Delay(100);
                Assert.False(waiting.IsCompleted);
                // Fifteen minutes on, with progress a little before: still waited for.
                progressing.LastProgressTimestamp = now + 850;
                clock = now + 900;
                await Task.Delay(100);
                Assert.False(waiting.IsCompleted);
                progressing.Status = CeremonyStatus.Completed;
                Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));

                clock = now;
                var waitingStalled = S3CAutoBridgeService.WaitForCeremony(stalled.CeremonyId);
                await Task.Delay(100);
                Assert.False(waitingStalled.IsCompleted);
                clock = now + 360;
                Assert.Null(await waitingStalled.WaitAsync(TimeSpan.FromSeconds(10)));

                var failed = Held(CeremonyStatus.Failed, now, now);
                try { Assert.False(await S3CAutoBridgeService.WaitForCeremony(failed.CeremonyId)); }
                finally { VBTCController.RemoveCeremony(failed.CeremonyId); }
            }
            finally
            {
                S3CAutoBridgeService.CeremonyClock = priorClock;
                S3CAutoBridgeService.CeremonyPoll = priorPoll;
                VBTCController.RemoveCeremony(progressing.CeremonyId);
                VBTCController.RemoveCeremony(stalled.CeremonyId);
            }
        }

        [Fact]
        public async Task EachAttemptsStart_IsReportedAsProgress()
        {
            var validators = Enumerable.Range(0, 20).Select(i => new VBTCValidator { ValidatorAddress = $"xV{i:D2}", IPAddress = "127.0.0.1" }).ToList();
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                attempts++;
                if (attempts < 3)
                {
                    attempt.Failed[participants[0].ValidatorAddress] = "did not join the key ceremony";   // fails at its start
                    attempt.Error = "stalled";
                }
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q" + uid, ParticipantAddresses = participants.Select(p => p.ValidatorAddress).ToList() };
                return Task.FromResult(attempt);
            };
            var priorFfi = Globals.FrostFFIAvailable;
            Globals.FrostFFIAvailable = true;
            try
            {
                var reported = 0;
                var run = await FrostMPCService.CoordinateDKGCeremony("c-" + Guid.NewGuid().ToString("N"), "xOwner", validators, 51,
                    progressCallback: (_, _) => reported++,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: () => Task.FromResult(false));
                Assert.True(run.Result != null, run.Error);
                Assert.Equal(3, attempts);
                Assert.Equal(3, reported);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; Globals.FrostFFIAvailable = priorFfi; }
        }
    }
}
