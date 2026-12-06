using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A re-key's ceremony must not have run before its key fell due. From RekeyDueTimeHeight the time of the block the key
    /// fell due in is kept on the key's row when it falls due, and a re-key is held to that time on every node, whether or
    /// not the node holds that block (a node started from a snapshot, or with blocks missing, holds none). A key that fell
    /// due before the height has no time kept, and no node holds its re-key to one.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private const string BeforeDueReason = "ceremony was run before the key fell due";

        /// <summary>A ceremony time older than the due block by more than the skew and the hour the rule allows.</summary>
        private static long BeforeDue(long dueTime) => dueTime - Globals.MaxFutureSkewSeconds - 3600 - 60;

        /// <summary>This node's block store holds the block the vault's key fell due in, with the time the chain gave it.</summary>
        private static void HoldTheDueBlock(string vault, long dueTime)
        {
            var due = BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceVfxHeight;
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = due, Hash = $"due{due}", Timestamp = dueTime, Transactions = new System.Collections.Generic.List<VerifiedXCore.Models.Transaction>() });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_AReKeyWhoseCeremonyRanBeforeItsKeyFellDue_IsRefused_WhetherOrNotTheNodeHoldsTheDueBlock(bool holdsTheDueBlock)
        {
            var prior = Globals.RekeyDueTimeHeight;
            try
            {
                Globals.RekeyDueTimeHeight = H1;
                var (vault, here) = await DueVault();
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                var dueTime = key.RekeyDueSinceTimestamp;
                Assert.True(dueTime > 0);                                           // kept when the key fell due
                if (holdsTheDueBlock) HoldTheDueBlock(vault, dueTime);

                var early = RekeyWithUidTail(vault, here, Tail(BeforeDue(dueTime)));
                await Refused(early, BeforeDueReason);                              // block validation
                var (admitted, why) = await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(early); // the mempool
                Assert.False(admitted);
                Assert.Contains(BeforeDueReason, why);
                await Apply(Tip + 1, early);                                        // apply refuses it too
                Assert.Single(BtcAttestStore.ScriptRowsForVault(vault));

                var after = RekeyWithUidTail(vault, here, Tail(dueTime + 60));
                var (ok, okWhy) = await Verify(after, Tip + 1);
                Assert.True(ok, okWhy);
                await Apply(Tip + 1, after);
                Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vault).Count);
            }
            finally { Globals.RekeyDueTimeHeight = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AKeyThatFellDueBeforeTheHeight_HasNoTimeKept_AndEveryNodeTakesItsReKey_WhetherOrNotItHoldsTheDueBlock(bool holdsTheDueBlock)
        {
            var prior = Globals.RekeyDueTimeHeight;
            try
            {
                var (vault, here) = await DueVault();                              // falls due below the height
                Assert.Equal(0, BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceTimestamp);
                var dueTime = TimeUtil.GetTime();
                if (holdsTheDueBlock) HoldTheDueBlock(vault, dueTime);
                var early = RekeyWithUidTail(vault, here, Tail(BeforeDue(dueTime)));

                // Below the height the node's own store decides, as before.
                Globals.RekeyDueTimeHeight = Tip + 2;
                Assert.Equal(!holdsTheDueBlock, (await Verify(early, Tip + 1)).Ok);

                // From the height every node gives the same verdict.
                Globals.RekeyDueTimeHeight = Tip + 1;
                var (ok, why) = await Verify(early, Tip + 1);
                Assert.True(ok, why);
            }
            finally { Globals.RekeyDueTimeHeight = prior; }
        }

        [Fact]
        public async Task TheKeptTime_IsTheDueBlocksAndStaysAtLaterLooksWhileTheKeyIsDue()
        {
            var prior = Globals.RekeyDueTimeHeight;
            try
            {
                Globals.RekeyDueTimeHeight = H1;
                var (vault, here) = await DueVault();
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                var (dueAt, dueTime) = (key.RekeyDueSinceVfxHeight, key.RekeyDueSinceTimestamp);
                Assert.Equal(AppliedBlocks.Single(b => b.Height == dueAt).Timestamp, dueTime);   // the time of the block it fell due in

                await ToNextEpoch(here, leaving: Enumerable.Empty<V>());            // a later look: still due, same block and time
                key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal((dueAt, dueTime), (key.RekeyDueSinceVfxHeight, key.RekeyDueSinceTimestamp));
            }
            finally { Globals.RekeyDueTimeHeight = prior; }
        }

        /// <summary>
        /// A key that fell due before RekeyDueTimeHeight kept no time, so its re-key was held to no lower bound on any node.
        /// From RekeyDueTimeBackfillHeight such a key takes the time of the block at that height, in a health check run on
        /// that very block (not a multiple of the check's interval), and its re-key is held to it from then on.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheBackfillHeight_AKeyDueWithNoTimeKept_TakesThatBlocksTime_AndItsReKeyIsHeldToIt(bool fromTheHeight)
        {
            var (priorDue, priorBackfill) = (Globals.RekeyDueTimeHeight, Globals.RekeyDueTimeBackfillHeight);
            try
            {
                var (vault, here) = await DueVault();                              // falls due below RekeyDueTimeHeight
                Assert.Equal(0, BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceTimestamp);
                var at = Tip + 1;
                if (at % BtcVaultKeys.HealthCheckBlocks == 0) at++;                  // a block no regular check runs at
                Globals.RekeyDueTimeHeight = at;
                Globals.RekeyDueTimeBackfillHeight = fromTheHeight ? at : long.MaxValue;
                await Apply(at);

                var kept = BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceTimestamp;
                Assert.Equal(fromTheHeight ? AppliedBlocks.Single(b => b.Height == at).Timestamp : 0, kept);
                var early = RekeyWithUidTail(vault, here, Tail(BeforeDue(AppliedBlocks.Single(b => b.Height == at).Timestamp)));
                var (ok, why) = await Verify(early, Tip + 1);
                if (fromTheHeight)
                {
                    Assert.False(ok);
                    Assert.Contains(BeforeDueReason, why);
                }
                else Assert.True(ok, why);                                          // no time kept: no bound, as before
            }
            finally { (Globals.RekeyDueTimeHeight, Globals.RekeyDueTimeBackfillHeight) = (priorDue, priorBackfill); }
        }

        /// <summary>
        /// A re-key carried by the backfill block itself is judged in validation against the key as the block before left it
        /// (no time kept), and the block's start then gives the key its time: its apply judges it the same way, so it is
        /// applied and not passed over. From the next block the time binds.
        /// </summary>
        [Fact]
        public async Task AReKeyInTheBackfillBlock_IsAppliedAsItWasValidated()
        {
            var (priorDue, priorBackfill) = (Globals.RekeyDueTimeHeight, Globals.RekeyDueTimeBackfillHeight);
            try
            {
                var (vault, here) = await DueVault();
                var at = Tip + 1;
                if (at % BtcVaultKeys.HealthCheckBlocks == 0) at++;
                Globals.RekeyDueTimeHeight = at;
                Globals.RekeyDueTimeBackfillHeight = at;
                var early = RekeyWithUidTail(vault, here, Tail(BeforeDue(TimeUtil.GetTime())));
                var (ok, why) = await Verify(early, at);
                Assert.True(ok, why);                                               // no time kept before the block
                await Apply(at, early);
                Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vault).Count);    // applied, as validated
            }
            finally { (Globals.RekeyDueTimeHeight, Globals.RekeyDueTimeBackfillHeight) = (priorDue, priorBackfill); }
        }
    }
}
