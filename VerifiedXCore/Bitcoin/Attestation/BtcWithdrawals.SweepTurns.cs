using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>Separate from what withdrawals can spend. Each vault gets at most a fifth per visit.</summary>
        public const int SweepAllowance = PinCoinReadBudget / 5;

        // Only the synchronous block start charges a visit. Validation on another thread has no part in it.
        [ThreadStatic] private static SweepVisit? _sweepVisit;

        private sealed class SweepVisit
        {
            public long Used;
            public string? After;
            public bool Held;
            public bool Deferred;
            private readonly long _room;

            // TakeableAmong keeps each coin and each exit decision through this visit.
            private readonly HashSet<string> _heldReads = new(StringComparer.Ordinal);

            public void CountHeld(string outpointOrRef, int coins)
            {
                if (_heldReads.Add(outpointOrRef)) Used += coins;
            }

            public SweepVisit(string? after, long left)
            {
                After = after;
                _room = Math.Min(left, SweepAllowance / 5);
            }

            // Finish a key once started, even if more coins than expected have to be read to find mature
            // inputs. Before starting, leave room for one fix on the most inputs its totals could supply.
            public IEnumerable<VaultDepositScriptRow> Keys(string vault, LiteDatabase? db)
            {
                var minimum = BtcCanonicalWithdrawal.DustSats + SweepFeeRate * BtcCanonicalWithdrawal.VSize(1);
                while (BtcAttestStore.NextSweepKey(vault, After, db) is { } key)
                {
                    var tryKey = key.HeldCount != 0 || key.FreeSats >= minimum;
                    var inputs = Math.Min(BtcCanonicalWithdrawal.MaxInputs, key.FreeCount + key.HeldCount);
                    var needed = PinSearchCharge + (tryKey ? PinFixCharge + inputs * (1 + PinCoinWriteCharge) : 0);
                    if (Used + needed > _room)
                    {
                        Deferred = Used == 0;
                        yield break;
                    }
                    Used += PinSearchCharge;
                    After = key.SweepOrder;
                    if (!tryKey) continue;
                    Held = key.HeldCount != 0;
                    yield return BtcAttestStore.ScriptRow(key.ScriptHex, db)
                        ?? throw new System.IO.IOException($"The sweep key for {vault} is missing.");
                }
                After = null;
            }
        }

        // A round starts on a retry block. Continue it on intervening blocks, even across a restart.
        // Move on after one visit. Only after reaching the last vault can one with work left go again.
        private static void PlanSweepsInTurn(long height, LiteDatabase? db)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null || meta.Sweeps == null && height % BtcAttestRules.TakeRetryBlocks != 0) return;
            SweepPass? pass = meta.Sweeps ?? new SweepPass { StartedAt = height };
            long left = SweepAllowance;
            while (left >= PinSearchCharge)
            {
                var vault = BtcAttestStore.NextSweepVault(pass.AfterVault, db);
                if (vault == null)
                {
                    if (!pass.More) { pass = null; break; }
                    pass = new SweepPass { StartedAt = pass.StartedAt, Continuing = true };
                    continue;
                }

                left -= PinSearchCharge;
                var place = BtcAttestStore.Total(vault, db).SweepPlace;
                var previous = place?.StartedAt == pass.StartedAt ? place.AfterKey : null;
                if (!pass.Continuing || previous != null)
                {
                    var visit = new SweepVisit(pass.Continuing ? previous : null, left);
                    var outer = _sweepVisit;
                    _sweepVisit = visit;
                    try { PlanVaultSweeps(vault, height, db, visit); }
                    finally { _sweepVisit = outer; }

                    // If the first key would not fit, give this vault first place in the next block.
                    if (visit.Deferred) break;
                    left -= visit.Used;
                    if (visit.After != previous || place != null && previous == null)
                    {
                        var next = visit.After == null ? null : new SweepPosition { StartedAt = pass.StartedAt, AfterKey = visit.After };
                        BtcAttestStore.SaveSweepPlace(vault, next, db);
                    }
                    if (visit.After != null) pass.More = true;
                }
                pass.AfterVault = vault;
            }
            if (pass == null && meta.Sweeps == null) return;
            meta.Sweeps = pass;
            BtcAttestStore.SaveMeta(meta, db);
        }
    }
}
