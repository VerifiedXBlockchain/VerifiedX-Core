using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What GiveBackLocks answers from what it keeps for a block, compared each time with the same answer read whole from the
    /// store: the way every small give-back read it before it was kept. On in every test of the attestation (BtcAttestTestBase),
    /// but for those that count reads. A difference fails the test at its end.
    /// </summary>
    internal static class GiveBackLocksOracle
    {
        private static readonly List<string> Differences = new();
        /// <summary>How many answers this test compared.</summary>
        public static int Compared { get; private set; }

        public static void Watch()
        {
            Differences.Clear();
            Compared = 0;
            GiveBackLocks.AnsweredForTests = Compare;
        }

        public static void Stop() => GiveBackLocks.AnsweredForTests = null;

        /// <summary>Stops, and returns what differed.</summary>
        public static List<string> StopAndTell()
        {
            Stop();
            var told = Differences.ToList();
            Differences.Clear();
            return told;
        }

        /// <summary>A vault UID is another as the database compares them.</summary>
        private static bool IsOf(string? uid, string vault) => !string.IsNullOrEmpty(uid) && BtcAttestStore.Db.Collation.Compare(uid, vault) == 0;

        private static void Compare(GiveBackLocks.OfVault kept, string vault, long height)
        {
            Compared++;
            static IEnumerable<string> Ordered(IEnumerable<string> ids) => ids.OrderBy(id => id, StringComparer.Ordinal);
            void Same(string what, IEnumerable<string> read, IEnumerable<string> answered)
            {
                var (r, a) = (string.Join(",", read), string.Join(",", answered));
                if (r != a) Differences.Add($"block {height}, vault {vault}, {what}: the store has [{r}], kept [{a}]");
            }
            var drawnByExits = DrawnByReversibleExits(vault, height);
            var all = VBTCBridgeLockState.GetCollection().FindAll().Where(l => IsOf(l.SmartContractUID, vault) && VBTCBridgeLockState.RoomOf(l) > 0).ToList();
            var open = all.Where(l => !l.IsUnlocked && !l.IsBlacklisted).Select(l => l.LockId).ToList();
            Same("open", Ordered(open), kept.Open);
            Same("free", Ordered(open.Where(id => !drawnByExits.Contains(id))), kept.Free);
            Same("drawn", Ordered(all.Select(l => l.LockId).Where(drawnByExits.Contains)), Ordered(all.Select(l => l.LockId).Where(kept.IsDrawn)));
            Same("closed", all.Where(l => l.IsUnlocked || l.IsBlacklisted).OrderBy(l => l.IsBlacklisted).ThenBy(l => l.LockId, StringComparer.Ordinal).Select(l => l.LockId), kept.Closed);
        }

        /// <summary>
        /// The locks of the vault drawn on by an exit that can still give back what it drew there, read whole: every part of the
        /// vault, and every settled one that a coin of the vault names as the payment it was spent for.
        /// </summary>
        private static HashSet<string> DrawnByReversibleExits(string vault, long height)
        {
            var tip = BtcAttestStore.GetMeta()?.TipHeight ?? 0;
            var coins = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).FindAll().Where(c => IsOf(c.SmartContractUID, vault) && c.SpentByTxid != null && c.SpentInHeight > tip - BtcAttestRules.RewindWindowBlocks).ToList();
            var drawn = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindAll().Where(p => p.IsBridgeExit && !string.IsNullOrEmpty(p.ExitBurnHash)))
            {
                var ofVault = IsOf(part.SmartContractUID, vault);
                var counts = ofVault && part.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned
                    || part.State == VaultWithdrawalState.Settled
                        && (ofVault && part.ShareReturnDueBitcoinHeight > 0 && part.ShareReturnSats > 0 && part.ShareReturnedAtVfxHeight == 0
                            || coins.Any(c => c.SpentByTxid == part.SettledTxid && BtcWithdrawals.RefsOn(c).Contains(part.Ref)));
                if (counts) drawn.UnionWith(VBTCBridgeLockState.LocksDrawnBy(VBTCBridgeBtcExitState.GetCollection().FindById(part.ExitBurnHash), height));
            }
            return drawn;
        }
    }
}
