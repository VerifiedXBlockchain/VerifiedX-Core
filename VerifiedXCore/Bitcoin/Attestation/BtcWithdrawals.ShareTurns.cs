using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        // ── Shares paid back in turns (from Globals.WithdrawalWorkInTurnsHeight) ───────────────────────────────────────────────
        //
        // One report can settle thousands of payments that each left a share owed, all due at the same Bitcoin block: paid back by one
        // block, they took it longer than a block lasts. From the height a block does a share of that work (ShareTurnUnits) and the next ones
        // go on from there: a round over every share owed, vault by vault, in each the one due first (VaultWithdrawalRow.ShareTurnKey).
        // How far it got is part of the state (AttestationMetaRow.ShareRoundAfter), so every node goes on from the same place, restarted,
        // restored or rewound. A round starts at a 30th block, once the one before is done: each vault has its turn in every round.

        /// <summary>
        /// The most work a block does paying shares back, in units of the block's budget (<see cref="PinCoinReadBudget"/>, a fifth of it), at least
        /// one share: <see cref="ShareReadCharge"/> for each looked at, <see cref="PinVaultCharge"/> and its keys (<see cref="KeyRowsPerUnit"/>) for
        /// each vault whose surplus is worked out, and what paying one back counts (<see cref="PayBackShare"/>).
        /// </summary>
        public const int ShareTurnUnits = PinCoinReadBudget / 5;
        /// <summary>What reading one share owed counts for <see cref="ShareTurnUnits"/>.</summary>
        public const int ShareReadCharge = PinTryCharge;
        /// <summary>Tests only: another size than <see cref="ShareTurnUnits"/>.</summary>
        internal static long? ShareTurnUnitsForTests;
        /// <summary>Tests only: what the last block's share of a round counted.</summary>
        internal static long ShareUnitsForTests;

        /// <summary><see cref="AttestationMetaRow.ShareRoundAfter"/> of a round that has done nothing yet.</summary>
        private const string ShareRoundStart = "0";

        /// <summary>
        /// A block's share of a round (above). A vault is passed over from its first share that is not due yet or that its surplus does not
        /// cover, without reading the rest: they wait for the next round, and none is paid ahead of an earlier one.
        /// </summary>
        private static void PayBackSharesInTurns(long vfxHeight, LiteDatabase? db)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return;
            var after = meta.ShareRoundAfter;
            if (after == null && vfxHeight % BtcAttestRules.TakeRetryBlocks != 0) return;
            var through = meta.EventsThroughHeight;
            var most = ShareTurnUnitsForTests ?? ShareTurnUnits;
            var units = 0L;
            string? next = after ?? ShareRoundStart;
            if (GiveSharesTheirPlaces(most, ref units, db))
            {
                var at = next == ShareRoundStart ? null : next;
                var drawnByExit = new Dictionary<string, ILookup<string?, PoolUnlockAllocation>>(StringComparer.Ordinal); // its locks looked up once, not again for each part
                string? vault = null; // whose surplus is the one below
                var surplus = 0L;
                var page = 1;
                while (units < most)
                {
                    // Read before anything is written, few at a vault's start: the rest of a vault that is passed over is not read.
                    var shares = BtcAttestStore.SharesInTurn(at, page, db);
                    if (shares.Count == 0)
                    {
                        next = null; // the round is done
                        break;
                    }
                    page = Math.Min(2 * page, 32);
                    foreach (var share in shares)
                    {
                        if (units >= most) break;
                        units += ShareReadCharge;
                        if (share.SmartContractUID != vault)
                        {
                            vault = share.SmartContractUID;
                            units += PinVaultCharge + BtcAttestStore.ScriptRowCountForVault(vault, db) / KeyRowsPerUnit;
                            surplus = SurplusForShares(vault, vfxHeight, db) ?? -1;
                        }
                        var key = share.ShareTurnKey!;
                        if (share.ShareReturnDueBitcoinHeight <= through && surplus >= 0 && PayBackShare(share.Ref, ref surplus, drawnByExit, ref units, vfxHeight, db))
                        {
                            next = at = key;
                            continue;
                        }
                        next = at = BtcAttestStore.AfterItsVaultsShares(key);
                        page = 1;
                        break;
                    }
                }
            }
            ShareUnitsForTests = units;
            if (meta.ShareRoundAfter == next) return;
            meta = BtcAttestStore.GetMeta(db)!;
            meta.ShareRoundAfter = next;
            BtcAttestStore.SaveMeta(meta, db);
        }

        /// <summary>
        /// Shares owed since before the height have no place in the turns: they are given one first, whoever is due first, within the block's
        /// share of the work. True once none is without. Later it is one look-up that finds nothing: every write of a row gives it its place.
        /// </summary>
        private static bool GiveSharesTheirPlaces(long most, ref long units, LiteDatabase? db)
        {
            const int page = 32;
            while (true)
            {
                var shares = BtcAttestStore.SharesWithNoPlace(page, db);
                foreach (var share in shares)
                {
                    BtcAttestStore.SaveWithdrawal(share, db);
                    units += ShareReadCharge + PinCoinWriteCharge;
                }
                if (shares.Count < page) return true;
                if (units >= most) return false;
            }
        }
    }
}
