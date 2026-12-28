using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The record of what a caster signed (TM-S2). It covers the signing record's window of heights; clearing it from
    /// the operator route keeps it and silences the node instead; a node that starts with no record, or a second process
    /// on the same data, signs nothing slashable. Each path is driven through the production signing path: the held-block
    /// finisher, which signs through the round's own certificate attach.
    /// </summary>
    public partial class HeldClaimResolverTests
    {
        private sealed class SigningRecordState : IDisposable
        {
            private readonly long _priorWindow = Globals.SigningRecordBlocks;
            private readonly bool _priorSynced = Globals.IsChainSynced;
            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Peers> _priorBanned = Globals.BannedIPs;
            public SigningRecordState() { SigningRecord.ResetForTests(); }
            public void Dispose()
            {
                SigningRecord.ResetForTests();
                Globals.BannedIPs = _priorBanned;
                Globals.SigningRecordBlocks = _priorWindow;
                Globals.IsChainSynced = _priorSynced;
            }
        }

        /// <summary>Four other casters hold <paramref name="block"/> and sign it again: this node is asked to help finish it.</summary>
        private async Task OfferedToSign(Block block)
        {
            PeersAnswer(new() { [1] = Holding(1, block), [2] = Holding(2, block), [3] = Holding(3, block), [4] = Holding(4, block) });
            HoldersSignAgain(block, 1, 2, 3, 4);
            await HeldClaimResolver.ResolveAsync(H);
        }

        /// <summary>The node as it starts: the databases closed and opened again through start-up.</summary>
        private void Restart(bool withoutConfig = false)
        {
            DbContext.CloseDB();
            if (withoutConfig) File.Delete(GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_CONFIG);
            AttestationGuard.UseDatabaseStoreForTests();   // the record in the config database, as production keeps it
            StartupService.StartupDatabase();
        }

        [Fact]
        public async Task ClearingTheGuard_KeepsWhatWasSigned_AndSignsNothingForTheWindow()
        {
            using var state = new SigningRecordState();
            AttestationGuard.UseDatabaseStoreForTests();
            var a = NextBlock(3, 1_000);
            await OfferedToSign(a);
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));

            var answer = JObject.Parse((string)((Microsoft.AspNetCore.Mvc.OkObjectResult)new ValidatorController().ClearAttestationGuard().Result!).Value!);
            Assert.Equal(1, (int)answer["ClaimsKept"]!);
            Assert.Equal(H + Globals.SigningRecordBlocks, (long)answer["SilencedThroughHeight"]!);

            // A second block at the height: once the clear made this node forget A and sign it. Now refused.
            _committed.Clear();
            Globals.LastBlock = _tip;
            var b = NextBlock(4, 2_000);
            await OfferedToSign(b);
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));
            Assert.DoesNotContain(_committed, x => x.Hash == b.Hash);

            // The silence outlives a restart, and holds to its last height; past it the node signs again.
            Restart();
            Assert.False(AttestationGuard.TryClaim(H + Globals.SigningRecordBlocks, "x"));
            Assert.True(AttestationGuard.TryClaim(H + Globals.SigningRecordBlocks + 1, "x"));
        }

        [Fact]
        public async Task ANodeThatStartsWithNoRecord_SignsNothing_UntilTheWindowPassesItsSyncedTip()
        {
            using var state = new SigningRecordState();
            Globals.SigningRecordBlocks = 600;   // the chain (tip 51,143) is older than the window
            Restart(withoutConfig: true);
            // Stopped before it counted the silence: the start made the config database, and the wait must outlive that.
            Restart();

            Globals.IsChainSynced = false;
            Assert.False(AttestationGuard.TryClaim(H, "x"));                   // not even counted until synced
            Globals.IsChainSynced = true;
            var a = NextBlock(3, 1_000);
            await OfferedToSign(a);
            Assert.Null(AttestationGuard.SignedAt(H));
            Assert.Empty(_committed);
            Assert.Equal(Tip + 600, SigningRecord.SilencedThrough());
            Assert.True(AttestationGuard.TryClaim(Tip + 601, "x"));

            // A node whose record is there signs as before, after a restart.
            SigningRecord.ResetForTests();
            Restart();
            await OfferedToSign(a);
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));
        }

        [Fact]
        public void OnAChainYoungerThanTheWindow_ANodeWithNoRecordIsNotHeldBack()
        {
            using var state = new SigningRecordState();
            Globals.SigningRecordBlocks = 100_000;   // longer than the chain: a new network must be able to start
            Restart(withoutConfig: true);
            Globals.IsChainSynced = true;
            Assert.True(AttestationGuard.TryClaim(H, "x"));
            Assert.Equal(0, SigningRecord.SilencedThrough());
        }

        [Fact]
        public async Task ASecondProcessOnTheSameData_SignsNothing()
        {
            using var state = new SigningRecordState();
            DbContext.CloseDB();
            using (new FileStream(GetPathUtility.GetDatabasePath() + SigningRecord.LockFileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                StartupService.StartupDatabase();                             // the other process holds the lock
                AttestationGuard.UseDatabaseStoreForTests();
                await OfferedToSign(NextBlock(3, 1_000));
                Assert.Null(AttestationGuard.SignedAt(H));
                Assert.Contains("another process", SigningRecord.Refusal(H));
            }
        }

        [Fact]
        public void TheRecordCoversTheWindow_AndIsNotInTheChainSnapshots()
        {
            using var state = new SigningRecordState();
            AttestationGuard.ResetForTests();
            Globals.SigningRecordBlocks = 14_400;
            var newest = 2 * 14_400 + 1;
            for (var h = 1; h <= newest; h++)
                Assert.True(AttestationGuard.TryClaim(h, "a"));
            Assert.Equal("a", AttestationGuard.SignedAt(newest - 14_400));   // 14,400 heights back: kept
            Assert.Null(AttestationGuard.SignedAt(newest - 14_401));
            Assert.False(AttestationGuard.TryClaim(newest - 14_400, "b"));

            // A snapshot restore puts back the chain files only: the record lives in the config database, never copied.
            var files = (string[])typeof(DbContext).Assembly.GetType("VerifiedXCore.Services.LocalDbSnapshotService")!
                .GetField("ChainDatabaseFiles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            Assert.DoesNotContain(DbContext.RSRV_DB_CONFIG, files);
        }
    }
}
