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
            void Take(IEnumerable<ReserveTransactions> candidates, int leave, bool firstTurn = false)
            {
                foreach (var row in candidates)
                {
                    if (seen.Contains(row.Hash)) continue;
                    // A turn passed over for its price is first next time. Give that first send all the
                    // remaining room if necessary, including the share normally left for handovers.
                    if (chosen.Count > 0 && Cost(row) > room - (firstTurn ? 0 : leave)) break;
                    firstTurn = false;
                    chosen.Add(row);
                    seen.Add(row.Hash);
                    room -= Cost(row);
                }
            }

            Take(oldest, Units / 2);
            if (room <= 0) return chosen;
            Take(ReserveTurns(rows, before, world), Units / 4, firstTurn: true);
            // A recovery can claim a waiting row, and a change of hands can wait for a deposit to mature.
            // In either case keep advancing through the rest, even if the oldest page never changes.
            if (ReserveRecovery.AnyOpen() || oldest.Any(r => r.TransactionType != TransactionType.TX && r.TransactionType != TransactionType.VBTC_V2_TRANSFER))
            {
                var next = Page(world.AfterDelayedSend ?? At(oldest[0]), Units / 4);
                Take(next, 0);
                // The first reserve's turn can use part of this page's room. Stop before the first send left out.
                if (next.Count == 0) world.AfterDelayedSend = null;
                foreach (var row in next)
                {
                    if (!seen.Contains(row.Hash)) break;
                    world.AfterDelayedSend = At(row);
                }
            }
            else world.AfterDelayedSend = null;
            Take(oldest, 0);
            return chosen;
        }

        // Only a reserve with a due send uses a turn. Seek past all of one sender's rows, and
        // pass future senders a page at a time. Bound the search separately from the turns. If the
        // search fills, continue after the last sender next block even when none was due.
        private static IEnumerable<ReserveTransactions> ReserveTurns(ILiteCollection<ReserveTransactions> rows, long before, WorldTrei world)
        {
            var start = world.AfterReserve;
            var wrapped = false;
            var order = DbContext.DB_Reserve.Collation;
            int turns = Turns, reads = 8192, page = 1;
            for (int pass = 0; pass < 128 && reads > 0; pass++)
            {
                var after = world.AfterReserve ?? "0";
                var heads = rows.Query().Where(DbQuery.GT(ByReserve, after)).OrderBy(BsonExpression.Create(ByReserve))
                    .Select("{ id: $._id, sender: $.FromAddress, due: $.ConfirmTimestamp }").Limit(Math.Min(page, reads)).ToList();
                if (heads.Count == 0)
                {
                    if (wrapped || start == null) yield break;
                    wrapped = true;
                    world.AfterReserve = null;
                    continue;
                }
                reads -= heads.Count;
                int senders = 0;
                foreach (var head in heads)
                {
                    var last = head["sender"].AsString + "|g";
                    if (order.Compare(last, world.AfterReserve ?? "0") <= 0) continue;
                    if (wrapped && order.Compare(last, start) > 0) yield break;
                    senders++;
                    if (head["due"].AsInt64 < before)
                    {
                        // Take stops enumerating when the row does not fit. Move the position only
                        // when it asks for the next row, so that a refused turn is still due.
                        yield return rows.FindById(head["id"]) ?? throw new IOException("Missing delayed reserve send.");
                        turns--;
                    }
                    world.AfterReserve = last;
                    if (turns == 0) yield break;
                }
                // Keep growing the page past short runs of the same sender. For a long run seek past it.
                page = senders * 8 < heads.Count ? 1 : Math.Min(page * 2, 128);
            }
        }
    }
}
