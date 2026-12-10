using System;
using System.Collections.Generic;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The restart floor for an elector, through the route electors answer on. An election signature is keyed by its epoch
    /// and rung, not a height: from Globals.SlashableMessageV2Height (read at the record's effective height) a rung is not
    /// signed while the election's first signable tip is at or below the floor. The floor is counted at the sync transition,
    /// so an elector that restarted long before the stall signs; one counted only when first asked would floor itself then.
    /// </summary>
    public partial class VreeElectionTests
    {
        /// <summary>The node restarts with a block store whose tip is <paramref name="storedTip"/>, and syncs there.</summary>
        private static void RestartedAndSyncedAt(long storedTip)
        {
            var tip = new Block { Height = storedTip, Hash = VrfSeed.BlockHashAt(storedTip), PrevHash = VrfSeed.BlockHashAt(storedTip - 1), Transactions = new List<Transaction>() };
            if (BlockchainData.GetBlocks().FindOne(x => x.Height == storedTip) == null)
                BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = new Block { Height = -1 };
            Globals.IsChainSynced = false;
            // Transactions an earlier test left to the finalizer are finalized while their database is still open: LiteDB's
            // finalizer throws on a disposed engine and takes the test process down.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            DbContext.CloseDB();
            StartupService.StartupDatabase();
            CasterMembershipStore.InvalidateCache();
            Globals.LastBlock = tip;
            Globals.IsChainSynced = true;
            SigningRecord.OnSynced(tip.Height);
        }

        private IDisposable FloorV2From(long height)
        {
            var prior = Globals.SlashableMessageV2Height;
            Globals.SlashableMessageV2Height = height;
            ConsensusMessageFormatter.UseGenesisForTests(new string('0', 64));
            // V2 election texts name block hashes as a chain has them (the harness's are short words).
            for (var h = H - 2; h <= H; h++) _hashes[h] = Sha($"block-{h}");
            StallAt(H, 400);
            VreeElection.ClearCachesForTests();
            return new Restore(() =>
            {
                Globals.SlashableMessageV2Height = prior;
                ConsensusMessageFormatter.ForgetGenesisForTests();
                SigningRecord.ResetForTests();
            });
        }

        /// <summary>Also the R-10 mutation "lazy count": counted at this request, the floor would cover the stall.</summary>
        [Fact]
        public void AnElectorThatRestartedBeforeTheStall_SignsARung_ItsFloorCountedAtTheSyncTransition()
        {
            using var gate = FloorV2From(1);
            var stall = Globals.LastBlock;
            RestartedAndSyncedAt(H - 30);
            Globals.LastBlock = stall;                                                  // the chain went on, then stalled at H
            _who.Value = _electors[0];
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);
            var answer = VreeService.AnswerSignature(H, 0);
            Assert.True(string.IsNullOrEmpty(answer.Refusal), answer.Refusal);
            Assert.NotEmpty(answer.Signature);
        }

        [Fact]
        public void AnElectorWhoseFloorCoversTheStalledTip_SignsNoRung_FromTheV2Height_AndSignsBelowIt()
        {
            using (FloorV2From(1))
            {
                var stall = Globals.LastBlock;
                RestartedAndSyncedAt(H);
                Globals.LastBlock = stall;
                _who.Value = _electors[0];
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);
                var marks = DbContext.DB_Config!.GetCollection("rsrv_vree_signed").Count();
                Assert.Contains($"restart floor through height {H + 13}", VreeService.AnswerSignature(H, 0).Refusal);
                Assert.Equal(marks, DbContext.DB_Config!.GetCollection("rsrv_vree_signed").Count());
            }

            // The record takes effect below the V2 height: nothing changes there.
            using (FloorV2From(H + 2))
            {
                var stall = Globals.LastBlock;
                RestartedAndSyncedAt(H);
                Globals.LastBlock = stall;
                _who.Value = _electors[0];
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);
                Assert.NotEmpty(VreeService.AnswerSignature(H, 0).Signature);
            }
        }
    }
}
