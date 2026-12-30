using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The delayed sends a block settles. Give the oldest at least half the room, each reserve a turn in a quarter,
    /// and use a quarter to pass handovers that can stay pending for many blocks. Unused room goes to the oldest.
    /// The selected rows settle in the usual order, with the same checks of status, recovery and balances.
    /// </summary>
    internal static class ReserveSettlement
    {
        internal const int Units = 768;
        // Charge a figure even if an earlier send has already paid for a read of the same vault.
        internal const int WithFigure = 5;
        internal const int Turns = Units / 4 / WithFigure;

        // The height and hash belong to the send. The store gives a row a different ID on every node.
        private const string Place = "FORMAT($.ConfirmTimestamp, 'D19') + '|' + FORMAT($.Height, 'D19') + '|' + $.Hash";
        internal const string ByTime = "IIF($.ReserveTransactionStatus = 'Pending', " + Place + ", null)";
        internal const string ByReserve = "IIF($.ReserveTransactionStatus = 'Pending', $.FromAddress + '|' + " + Place + ", null)";
        private static string At(ReserveTransactions r) => ChangeOrder.Number(r.ConfirmTimestamp) + "|" + ChangeOrder.Number(r.Height) + "|" + r.Hash;

        // Before the first limited block, every due send already had a turn.
        internal static long? ParentTime(long height) => height <= Globals.ReserveSettlementHeight ? null
            : NodeStateFaultException.OnRead("the parent time for reserve payments", () => BlockchainData.StoredBlockTimeAt(height - 1)
                ?? throw new IOException($"Missing parent of block {height} for reserve payments."));

        internal static void EnsureIndexes(ILiteCollection<ReserveTransactions> rows)
        {
            rows.EnsureIndex("SettlementTime", ByTime);
            rows.EnsureIndex("SettlementReserve", ByReserve);
        }

        internal static async Task<bool> Settle(ILiteCollection<ReserveTransactions>? rows, Block block, Action<Block>? beforeFirst)
        {
            try
            {
                if (rows == null) throw new IOException("The reserve transactions store is not open.");
                var world = WorldTrei.GetWorldTreiRecord() ?? new WorldTrei { StateRoot = block.StateRoot };
                if (world.ReserveSettledAt == block.Height) return true;
                if (world.ReserveSettledAt > block.Height) throw new IOException("Reserve settlement is ahead of the block being applied.");
                var batch = ForBlock(rows, block.Timestamp, world, block.Height);
                if (batch.Count == 0) return true;

                beforeFirst?.Invoke(block);
                if (!await StateData.UpdateTreiFromReserve(batch, block)) return false;
                world.ReserveSettledAt = block.Height;
                WorldTrei.GetWorldTrei().Upsert(world);
                return true;
            }
            catch (Exception ex)
            {
                StateTreiStatusService.SetIncompleteApply($"Reserve settlement at block {block.Height} could not finish: {ex.Message}");
                return false;
            }
        }

        internal static List<ReserveTransactions> ForBlock(ILiteCollection<ReserveTransactions> rows, long before, WorldTrei world, long height = 0)
        {
            var sizes = new BlockWriteLimit.RowSizes(height);
            var prices = new Dictionary<string, long>(StringComparer.Ordinal);
            long Cost(ReserveTransactions row) => prices.TryGetValue(row.Hash, out var cost)
                ? cost : prices[row.Hash] = sizes.OfSettlement(row);

            // Close each reader before opening another. The upper bound is before the first send of that second.
            var end = ChangeOrder.Number(before);
            List<ReserveTransactions> Page(string start, int units, bool includeNext = false)
            {
                var page = new List<ReserveTransactions>();
                // The block clock can move back past the last handover tried.
                if (string.CompareOrdinal(start, end) >= 0) return page;
                long left = units;
                foreach (var row in rows.Query().Where(DbQuery.Between(ByTime, start, end)).OrderBy(BsonExpression.Create(ByTime)).Limit(units + 1).ToEnumerable())
                {
                    if (page.Count == 0 && At(row) == start) continue;
                    left -= Cost(row);
                    if (left >= 0 || includeNext || page.Count == 0) page.Add(row);
                    if (left < 0) break;
                }
                return page;
            }

            // Read the first row beyond the allowance too. Its size can exceed the entire allowance.
            var oldest = Page("0", Units, includeNext: true);
            if (oldest.Sum(Cost) <= Units)
            {
                world.AfterReserve = world.AfterDelayedSend = null;
                return oldest;
            }

            var chosen = new List<ReserveTransactions>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long room = Units;
            void Take(IEnumerable<ReserveTransactions> candidates, int leave)
            {
                foreach (var row in candidates)
                {
                    if (seen.Contains(row.Hash)) continue;
                    if (chosen.Count > 0 && Cost(row) > room - leave) break;
                    chosen.Add(row);
                    seen.Add(row.Hash);
                    room -= Cost(row);
                }
            }

            Take(oldest, Units / 2);
            if (room <= 0) return chosen;
            Take(ReserveTurns(rows, before, world), Units / 4);
            // A recovery can claim a waiting row, and a change of hands can wait for a deposit to mature.
            // In either case keep advancing through the rest, even if the oldest page never changes.
            if (ReserveRecovery.AnyOpen() || oldest.Any(r => r.TransactionType != TransactionType.TX && r.TransactionType != TransactionType.VBTC_V2_TRANSFER))
            {
                var next = Page(world.AfterDelayedSend ?? At(oldest[0]), Units / 4);
                world.AfterDelayedSend = next.Count == 0 ? null : At(next[^1]);
                Take(next, 0);
            }
            else world.AfterDelayedSend = null;
            Take(oldest, 0);
            return chosen;
        }

        // Seek past a sender in one step, however many rows it has. Future sends also count towards the read limit.
        // Visit each pending reserve once before wrapping, even across a restart.
        private static IEnumerable<ReserveTransactions> ReserveTurns(ILiteCollection<ReserveTransactions> rows, long before, WorldTrei world)
        {
            var start = world.AfterReserve;
            var wrapped = false;
            for (int i = 0; i < Turns; i++)
            {
                var after = world.AfterReserve ?? "0";
                var row = rows.Query().Where(DbQuery.GT(ByReserve, after)).OrderBy(BsonExpression.Create(ByReserve)).FirstOrDefault();
                if (row == null)
                {
                    if (wrapped || start == null) yield break;
                    wrapped = true;
                    world.AfterReserve = null;
                    i--;
                    continue;
                }
                var last = row.FromAddress + "|g";
                if (wrapped && DbContext.DB_Reserve.Collation.Compare(last, start) > 0) yield break;
                world.AfterReserve = last;
                if (row.ConfirmTimestamp < before) yield return row;
            }
        }
    }
}
