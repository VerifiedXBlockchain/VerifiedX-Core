using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using static VerifiedXCore.Models.RecoveryItem;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What a reserve's Recover() moved, what stayed and why, for its owner: a Recover() that is sent says nothing of it, and from
    /// Globals.BlockWriteLimitHeight it takes several blocks. The apply notes here what it does as it does it
    /// (StateData.Recoveries), and once a block is applied in full the notes of the recoveries this node follows are kept
    /// (<see cref="RecoveryReceipt"/>): those of this wallet's reserves and of the reserves one was sent for through this node. Nothing here decides
    /// anything for the chain, and a fault of it is logged: the receipt then says that it does not know.
    /// </summary>
    internal static class RecoveryReceipts
    {
        // ── While a block is applied ─────────────────────────────────────────────────────────────────────────────

        /// <summary>What one recovery did in the block being applied.</summary>
        private sealed class Notes
        {
            /// <summary>The Recover()'s hash in its own block, null in the blocks after.</summary>
            public string? Hash;
            public bool OwnReserve;
            public string Reserve = "", Recovery = "", From = "", To = "";
            public long Begun, SignedAt;
            public RecoveryReceipt.Holds HeldUpBy;
            public readonly List<RecoveryItem> Items = new();
        }

        private sealed class BlockNotes
        {
            public long Height;
            public string Hash = "";
            public bool InFull;
            /// <summary>The block's Recover()s this node follows: whether the reserve is this wallet's, and the time of the recovery signature.</summary>
            public readonly Dictionary<string, (bool Own, long SignedAt)> Followed = new(StringComparer.Ordinal);
            public readonly List<Notes> All = new();
            public Notes? Now;
        }

        /// <summary>Blocks are applied one at a time.</summary>
        private static BlockNotes? _block;
        /// <summary>Odd while a block is applied: what is read meanwhile may be from before it and from after it (<see cref="Steady"/>).</summary>
        private static long _round;

        /// <summary>Where a recovery has come to, and the end.</summary>
        private static string PlaceOf(ReserveRecovery r) => $"{(int)r.Part}|{r.After}";
        private const string Ended = "4|";

        /// <summary>A block's apply begins. Which of its Recover()s this node follows is read here, before the apply counts this node's faults.</summary>
        internal static void BlockBegins(Block block)
        {
            if (Interlocked.Increment(ref _round) % 2 == 0) Interlocked.Increment(ref _round);
            _block = null;
            try
            {
                var notes = new BlockNotes { Height = block.Height, Hash = block.Hash ?? "" };
                foreach (var tx in block.Transactions ?? Enumerable.Empty<Transaction>())
                {
                    if (tx?.TransactionType != TransactionType.RESERVE || string.IsNullOrEmpty(tx.Hash) || !SameBlockDebitGuard.IsReserveRecover(tx, block.Height)) continue;
                    var own = ReserveAccount.GetReserveAccountsDb()?.Find(DbQuery.EQ("Address", tx.FromAddress)).Any(a => a.Address == tx.FromAddress) == true;
                    if (own || RecoveryReceipt.OfReserve(tx.FromAddress).Count > 0) notes.Followed[tx.Hash] = (own, SignedAt(tx));
                }
                _block = notes;
            }
            catch (Exception ex) { Lost(block.Height, ex); }
        }

        /// <summary>A Recover() is applied; what is noted from here on is its.</summary>
        internal static void Begins(Transaction tx, string recovery, long height)
        {
            if (_block is not { } block) return;
            block.Now = null;
            if (tx.Hash == null || !block.Followed.TryGetValue(tx.Hash, out var followed)) return;
            block.All.Add(block.Now = new Notes { Hash = tx.Hash, OwnReserve = followed.Own, SignedAt = followed.SignedAt, Reserve = tx.FromAddress, Recovery = recovery, Begun = height, To = height >= Globals.BlockWriteLimitHeight ? "" : Ended });
        }

        /// <summary>A recovery of an earlier block goes on; what is noted from here on is its.</summary>
        internal static void GoesOn(ReserveRecovery r)
        {
            if (_block is not { } block) return;
            block.Now = block.All.Find(n => n.Hash == null && n.Reserve == r.Reserve);
            if (block.Now == null) block.All.Add(block.Now = new Notes { Reserve = r.Reserve, Recovery = r.Recovery, Begun = r.Height, From = PlaceOf(r), To = PlaceOf(r) });
        }

        /// <summary>The place a recovery has come to is saved.</summary>
        internal static void CameTo(ReserveRecovery r)
        {
            if (_block?.Now is { } notes && notes.Reserve == r.Reserve) notes.To = PlaceOf(r);
        }

        internal static void Note(RecoveryItem item) => _block?.Now?.Items.Add(item);
        internal static void Note(IEnumerable<RecoveryItem> items) => _block?.Now?.Items.AddRange(items);
        internal static void HeldUp(RecoveryReceipt.Holds by) { if (_block?.Now is { } notes) notes.HeldUpBy = by; }

        /// <summary>The block was applied in full: its notes are kept as its apply ends.</summary>
        internal static void AppliedInFull() { if (_block is { } block) block.InFull = true; }

        /// <summary>
        /// A block's apply ends, the scopes that count this node's faults closed. Before the block counts as applied: when this node
        /// stops in between, it applies the block again, and its notes with it.
        /// </summary>
        internal static void BlockEnds()
        {
            try
            {
                ILookup<string, RecoveryItem>? names = null;
                if (_block is { InFull: true } block)
                    foreach (var notes in block.All)
                    {
                        try
                        {
                            // What no recovery moves, as it is once the Recover()'s own block is applied.
                            if (notes.Hash != null)
                                notes.Items.AddRange((names ??= StateData.NamesOn(block.All.Where(n => n.Hash != null).Select(n => n.Reserve).ToHashSet(StringComparer.Ordinal)))[notes.Reserve]);
                            Keep(block, notes);
                        }
                        catch (Exception ex) { Lost(block.Height, ex); }
                    }
            }
            finally
            {
                _block = null;
                Interlocked.Increment(ref _round);
            }
        }

        private static void Keep(BlockNotes block, Notes notes)
        {
            var hash = notes.Hash ?? RecoveryReceipt.OfReserve(notes.Reserve).Find(r => r.Height == notes.Begun)?.Id;
            if (hash == null) return; // not followed
            if (notes.Hash != null)
            {
                RecoveryReceipt.InBlock(hash, notes.Reserve, notes.Recovery, block.Height, block.Hash, notes.SignedAt, notes.OwnReserve, NonceOrNone(notes.Reserve));
                if (RecoveryReceipt.Of(hash) == null) return; // an old block applied again: later ones are kept
            }
            else RecoveryReceipt.HeldUp(hash, notes.HeldUpBy);
            if (notes.Hash != null || notes.Items.Count > 0 || notes.From != notes.To)
                RecoveryReceiptPart.Keep(hash, block.Height, block.Hash, notes.From, notes.To, notes.Items);
        }

        private static void Lost(long height, Exception ex) =>
            ErrorLogUtility.LogError($"Block {height}: what it did for a reserve's recovery was not noted ({ex.Message}). The block is applied; the recovery's receipt will say that it does not know.", "RecoveryReceipts");

        // ── What is sent, and what is taken back ─────────────────────────────────────────────────────────────────

        /// <summary>A Recover()'s signature holds for ten minutes, and a block's time may be off by the margin.</summary>
        private const long SignatureSeconds = 600 + LedgerIntegrityRules.BlockTimeMarginSeconds;

        private static long SignedAt(Transaction tx) => SameBlockDebitGuard.RecoverSignatureTime(tx) ?? tx.Timestamp;

        private static long NonceOf(string reserve) => StateData.GetSpecificAccountStateTrei(reserve) is { } row && row.Key == reserve ? row.Nonce : 0;

        /// <summary>The nonce of a reserve in the state, read before its transaction goes into the pool (<see cref="RecoveryReceipt.NonceBefore"/>).</summary>
        internal static long NonceBefore(Transaction tx) => tx.TransactionType == TransactionType.RESERVE && tx.FromAddress != null ? NonceOrNone(tx.FromAddress) : 0;

        private static long NonceOrNone(string reserve)
        {
            try { return NonceOf(reserve); }
            catch (Exception) { return 0; } // the receipt then says sooner that it does not know
        }

        /// <summary>A transaction was put in this node's pool by who made it: a Recover() is followed from here on, whosever it is.</summary>
        internal static void Sent(Transaction tx, long nonceBefore)
        {
            try
            {
                if (tx.TransactionType != TransactionType.RESERVE || !SameBlockDebitGuard.IsReserveRecover(tx)) return;
                var recovery = StateData.GetSpecificAccountStateTrei(tx.FromAddress)?.RecoveryAccount ?? "";
                RecoveryReceipt.Sent(tx.Hash, tx.FromAddress, recovery, nonceBefore, SignedAt(tx), TimeUtil.GetTime(),
                    deadBefore: (Globals.LastBlock?.Timestamp ?? 0) - SignatureSeconds);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Recover() {tx.Hash} was sent, but this node could not note that it follows it: {ex.Message}", "RecoveryReceipts.Sent()"); }
        }

        /// <summary>The blocks above <paramref name="height"/> were taken back. What cannot be forgotten is passed over when it is read: its block is another by then.</summary>
        internal static void ForgetAbove(long height)
        {
            try { RecoveryReceipt.ForgetAbove(height); }
            catch (Exception ex) { ErrorLogUtility.LogError($"The receipts of recoveries above block {height} could not be taken back: {ex.Message}", "RecoveryReceipts.ForgetAbove()"); }
        }

        // ── What the owner is told ───────────────────────────────────────────────────────────────────────────────

        internal enum Statuses { NotInBlock, InProgress, Complete, CompleteSomeStayed, WaitingForHandover, Unknown }

        /// <summary>How many moved things a page shows; and how many that did not, and as many that went to their payees: nearly always all of them are on the first.</summary>
        internal const int PageSize = 500, NotMovedPageSize = 5_000;

        /// <summary>The answer of <paramref name="read"/>, made between two blocks; null when blocks are applied without a pause, or the state is being made anew.</summary>
        /// <param name="tooSoon">Asked once it is read: whether the answer is not to be given yet.</param>
        internal const int SteadyMilliseconds = 3_000;
        internal static async Task<T?> Steady<T>(Func<T> read, Func<bool>? tooSoon = null) where T : class
        {
            for (var watch = System.Diagnostics.Stopwatch.StartNew(); watch.ElapsedMilliseconds < SteadyMilliseconds;)
            {
                var round = Interlocked.Read(ref _round);
                if (round % 2 == 0 && !Globals.IsResyncing)
                {
                    var answer = read();
                    if (tooSoon?.Invoke() != true && Interlocked.Read(ref _round) == round && !Globals.IsResyncing) return answer;
                }
                await Task.Delay(50);
            }
            return null;
        }

        /// <summary>A block took one that is asked for, and its apply is only about to begin: what it does will be noted in a moment. Not where the apply failed.</summary>
        internal static bool AboutToBeApplied(string hashOrAddress) => Asked(hashOrAddress).Exists(r => r.Height == 0 && Globals.MemBlocks.TryGetValue(r.Id, out var height)
            && height > StateData.StateAppliedThrough && !StateTreiStatusService.HoldsStateAppliedThroughDown());

        private static bool IsReserve(string hashOrAddress) => hashOrAddress.StartsWith("xRBX", StringComparison.Ordinal);
        private static List<RecoveryReceipt> Asked(string hashOrAddress) => IsReserve(hashOrAddress) ? RecoveryReceipt.OfReserve(hashOrAddress)
            : RecoveryReceipt.Of(hashOrAddress.ToLowerInvariant()) is { } one ? new() { one } : new();

        /// <summary>The receipt of a Recover() by its hash, or of a reserve's latest by the reserve's address. Null when this node knows of none.</summary>
        internal static object? Find(string hashOrAddress, int page)
        {
            var rows = Asked(hashOrAddress);
            if (!IsReserve(hashOrAddress)) return rows.Count > 0 ? View(rows[0], page) : null;
            var chain = ReserveRecovery.Rows().FindById(ReserveRecovery.IdOf(hashOrAddress));
            var noted = rows.Find(r => r.Height > 0);
            // One that no block is known to have taken is the latest only when it was signed after those that were, and could still be or may have been.
            var sent = chain?.Open == true ? null : rows.Find(r => r.Height == 0 && (!Dead(r) || MayBeTaken(r, rows)) && r.SignedAt > (noted?.SignedAt ?? 0));
            // Where a block took another after it was sent, what moved is in that one's receipt: this one is mentioned there, unless a block took it too, and
            // no earlier. Of a recovery whose nonce is not known, its block's time has to tell.
            var nonceKnown = noted is { NonceAfter: > 0 } && noted.Height >= (chain?.Height ?? 0);
            if (sent != null && (nonceKnown || sent.SignedAt > (chain?.Timestamp ?? 0))
                && (noted?.TakenSince(sent) != true || (Globals.MemBlocks.TryGetValue(sent.Id, out var takenAt) && takenAt >= noted.Height))) return View(sent, page, rows);
            if (chain != null && (noted == null || noted.Height < chain.Height))
                return View(new RecoveryReceipt { Reserve = chain.Reserve, Recovery = chain.Recovery, Height = chain.Height }, page, rows, sent); // from another node, or from before this one followed it
            return (noted ?? rows.FirstOrDefault()) is { } latest ? View(latest, page, rows, sent) : null;
        }

        /// <summary>No block can take it any more.</summary>
        private static bool Dead(RecoveryReceipt r) => (Globals.LastBlock?.Timestamp ?? 0) > r.SignedAt + SignatureSeconds;

        /// <summary>A block took it, and this node did not note what it did.</summary>
        private static bool TakenUnnoted(RecoveryReceipt r) => r.Height == 0 && Globals.MemBlocks.ContainsKey(r.Id);

        /// <summary>
        /// The same, or it cannot be told: its time is over, and a block took something of the reserve's since it was sent, besides the
        /// Recover()s this node noted (<paramref name="all"/>: those of the reserve). Each transaction a block takes of it counts its nonce up by one.
        /// </summary>
        private static bool MayBeTaken(RecoveryReceipt r, List<RecoveryReceipt> all) => TakenUnnoted(r) || (r.Height == 0 && Dead(r) && NonceOf(r.Reserve) - r.NonceBefore > all.Count(other => other.MovedTheNonceSince(r)));

        /// <param name="all">Those of the reserve, when it was asked for by its address.</param>
        /// <param name="sent">Another that was sent from here, and that no block is known to have taken.</param>
        private static object View(RecoveryReceipt receipt, int page, List<RecoveryReceipt>? all = null, RecoveryReceipt? sent = null)
        {
            var ofReserve = all ?? (receipt.Height == 0 ? RecoveryReceipt.OfReserve(receipt.Reserve) : new());
            var taken = receipt.Height == 0 ? ofReserve.Find(r => r.TakenSince(receipt)) : null; // the last of those a block took instead of it
            var latest = ReserveRecovery.Rows().FindById(ReserveRecovery.IdOf(receipt.Reserve)); // the reserve's, whichever of its Recover()s is asked for
            var frozen = latest?.Open == true;
            var chain = receipt.Height != 0 && latest?.Height == receipt.Height ? latest : null;
            var (moved, notMoved, toPayees) = (new List<RecoveryItem>(), new List<RecoveryItem>(), new List<RecoveryItem>());
            var counts = new Dictionary<Outcomes, int>();
            var vaults = new Dictionary<string, RecoveryItem>(StringComparer.Ordinal); // those that wait to change hands
            var (place, vfx, movedSeen, stayedSeen, payeesSeen, last, toCome) = ("", 0M, 0, 0, 0, 0L, 0);
            var outcomes = new HashSet<(Outcomes, Reasons)>(); // of everything that did not move, whatever the page
            void NotMoved(RecoveryItem item)
            {
                outcomes.Add((item.Outcome, item.Reason));
                var (list, n) = item.Outcome == Outcomes.ToPayee ? (toPayees, payeesSeen++) : (notMoved, stayedSeen++);
                if (n / NotMovedPageSize == page - 1) list.Add(item);
            }
            var whole = receipt.Height > 0 && receipt.Id.Length > 0;
            foreach (var part in whole ? RecoveryReceiptPart.Of(receipt.Id) : Enumerable.Empty<RecoveryReceiptPart>())
            {
                if (part.Height != last)
                {
                    // Each goes on where the one before it ended, and is of a block this node still has: otherwise some are missing.
                    if (toCome != 0 || part.From != place || (last == 0 && part.Height != receipt.Height) || BlockchainData.StoredBlockHashAt(part.Height) != part.BlockHash) { whole = false; break; }
                    (place, last, toCome) = (part.To, part.Height, part.Documents);
                }
                toCome--;
                foreach (var item in part.Items)
                {
                    if (item.Outcome == Outcomes.WaitsForHandover) { vaults[item.Id] = item; continue; }
                    counts[item.Outcome] = counts.GetValueOrDefault(item.Outcome) + 1;
                    if (item.Outcome != Outcomes.Moved) { NotMoved(item); continue; }
                    if (item.Kind is Kinds.Vfx or Kinds.WaitingPayment) vfx += item.Amount;
                    if (item.Kind == Kinds.Contract) vaults.Remove(item.Id); // its coins were buried before the recovery came to it
                    if (movedSeen++ / PageSize == page - 1) moved.Add(item);
                }
            }
            whole &= toCome == 0;
            var ended = whole && place == Ended;
            var known = ended || (whole && chain is { Open: true } && PlaceOf(chain) == place);

            var waiting = vaults.Values.Where(v => ReserveTransactions.GetTransactions($"{StateData.HandoverHash}{receipt.Height}:{receipt.Reserve}:{v.Id}") is not { } handover
                || handover.ReserveTransactionStatus == ReserveTransactionStatus.Pending).ToList();
            foreach (var vault in vaults.Values.Except(waiting)) // it changed hands meanwhile
            {
                counts[Outcomes.Moved] = counts.GetValueOrDefault(Outcomes.Moved) + 1;
                if (movedSeen++ / PageSize == page - 1) moved.Add(vault.As(Outcomes.Moved));
            }
            if (waiting.Count > 0) counts[Outcomes.WaitsForHandover] = waiting.Count;
            waiting.ForEach(NotMoved);
            notMoved.AddRange(toPayees);

            var onReserve = counts.GetValueOrDefault(Outcomes.Stayed) + counts.GetValueOrDefault(Outcomes.ToReserve);
            var status = receipt.Height == 0 ? MayBeTaken(receipt, ofReserve) ? Statuses.Unknown : Statuses.NotInBlock
                : ended ? onReserve > 0 ? Statuses.CompleteSomeStayed : waiting.Count > 0 ? Statuses.WaitingForHandover : Statuses.Complete
                : chain?.Open == true ? Statuses.InProgress : Statuses.Unknown;
            return new
            {
                Success = true,
                Message = Says(status, receipt, chain, known, onReserve, waiting.Count, another: taken == null)
                    + (taken == null ? "" : $" Block {taken.Height} took another Recover() of the reserve since ({taken.Id}): its receipt says what moved and what stayed.")
                    + (sent == null ? "" : $" Another Recover() was sent from this node ({sent.Id}). " + (MayBeTaken(sent, ofReserve) ? "Whether a block took it, this node does not know."
                        : "It is not in a block. One can still take it until ten minutes after it was signed, and it would then move what the reserve holds by that time."))
                    + (frozen && chain == null ? $" {(receipt.Height > 0 ? "Another" : "A")} recovery of the reserve goes on, since block {latest!.Height}: until it ends the reserve is frozen, and another Recover() is refused." : ""),
                Status = status.ToString(),
                Hash = receipt.Id.Length == 0 ? null : receipt.Id,
                receipt.Reserve,
                RecoveryAddress = receipt.Recovery,
                receipt.Height,
                // Whether what is listed is all that the blocks so far did.
                IsListComplete = known,
                IsReserveFrozen = frozen,
                StillToMove = chain?.Open == true ? StillToMove(chain.Part) : null,
                VfxMoved = known ? vfx : (decimal?)null,
                Counts = counts.ToDictionary(c => c.Key.ToString(), c => c.Value),
                NotMoved = notMoved.Select(Show).ToList(),
                Moved = moved.Select(Show).ToList(),
                Page = page,
                // Of the longest of the lists: one that is shorter is empty on the last pages.
                Pages = Math.Max(Math.Max(1, (movedSeen + PageSize - 1) / PageSize), (Math.Max(stayedSeen, payeesSeen) + NotMovedPageSize - 1) / NotMovedPageSize),
                NextSteps = NextSteps(outcomes, inProgress: frozen),
                Others = all?.Where(r => r.Id != receipt.Id).Select(r => new { Hash = r.Id, r.Height }).ToList(),
            };
        }

        private static string Says(Statuses status, RecoveryReceipt receipt, ReserveRecovery? chain, bool known, int onReserve, int waiting, bool another)
        {
            var vaults = waiting > 0 ? $" {waiting} vault(s) are locked to the recovery address and change hands by themselves once their newest deposits are buried deep enough in Bitcoin." : "";
            const string due = " A payment or transfer that was settled before the recovery came to it is its payee's.";
            const string notNoted = " This node has not noted all that its blocks moved (it was not following the recovery then, or did not apply those blocks itself), so what is listed here may not be all.";
            return status switch
            {
                Statuses.NotInBlock when Dead(receipt) => "This Recover() was sent from this node, and no block took it while its recovery signature was valid (ten minutes). Nothing moved by it." + (another ? " Send another one." : ""),
                Statuses.NotInBlock => "This Recover() was sent from this node and is not in a block yet. Nothing has moved by it." + (another ? " Its recovery signature is valid for ten minutes: if no block takes it by then, send another one." : ""),
                Statuses.InProgress => $"The recovery goes on. Block {receipt.Height} moved the VFX and the tokens that had room; still to move: {StillToMove(chain!.Part)}. Until it ends the reserve is frozen: it sends nothing, and another Recover() is refused."
                    + (receipt.HeldUpBy switch
                    {
                        RecoveryReceipt.Holds.PaymentsDueFirst => " It is waiting for payments that were due before the Recover() to reach their payees.",
                        RecoveryReceipt.Holds.AFault => " The last block could not take it further; each block tries again. This node's log says why.",
                        _ => "",
                    }) + (known ? "" : notNoted),
                Statuses.Complete => "The recovery is complete. All that it found to move is at the recovery address." + due + " What was sent to the reserve afterwards is not part of it.",
                Statuses.CompleteSomeStayed => $"The recovery is complete, and {onReserve} thing(s) are on the reserve: NotMoved says which and why, NextSteps what to do." + vaults + due,
                Statuses.WaitingForHandover => "The recovery is complete but for the vaults that wait." + vaults + due,
                _ when TakenUnnoted(receipt) => "A block took this Recover(), and this node did not note what it moved. What the reserve still holds, and whether its recovery goes on, is in its recovery preview.",
                _ when receipt.Height == 0 => "This node does not know whether a block took this Recover(): its recovery signature is no longer valid (ten minutes), and a block took a transaction of the reserve since it was sent, this one or another. The reserve's recovery preview says what it still holds and whether a recovery goes on. If none does and something is left to move, send another one.",
                _ => $"The reserve was recovered at block {receipt.Height}." + (chain is { Open: false } ? " The recovery has ended." : "") + notNoted + " What the reserve still holds is in its recovery preview.",
            };
        }

        private static string StillToMove(ReserveRecovery.Parts part) => part switch
        {
            ReserveRecovery.Parts.Waiting => "payments and transfers that were waiting, NFTs, contracts and vaults, token ownership, vBTC balances",
            ReserveRecovery.Parts.Contracts => "NFTs, contracts and vaults, token ownership, vBTC balances",
            ReserveRecovery.Parts.Tokens => "token ownership, vBTC balances",
            _ => "vBTC balances",
        };

        /// <summary>What a Recover() would move and what would stay, as its owner is told before it is sent (StateData.PreviewRecovery).</summary>
        /// <param name="whole">The answer lists everything: it is not one of several parts.</param>
        internal static object View(string reserve, StateData.RecoveryPreview preview, bool whole)
        {
            var notMoved = preview.Items.Where(i => i.Outcome != Outcomes.Moved).ToList();
            var moved = preview.Items.Where(i => i.Outcome == Outcomes.Moved).ToList();
            return new
            {
                Success = true,
                Message = preview.Cannot != null && preview.Items.Count == 0 ? preview.Cannot
                    : "This is a preview of a Recover() in the next block. Other transactions can come before it and change it; its receipt says what the blocks did. A payment or transfer that is settled before the recovery comes to it goes to its payee."
                        + (preview.Height < Globals.BlockWriteLimitHeight ? "" : " The VFX and the tokens move in the Recover()'s own block, the rest in the blocks after it, and until all has moved the reserve is frozen.")
                        + (whole ? "" : " This is one part of the list: VfxMoves, NotMoved and NextSteps are of this part, and More says where the next one begins."),
                IsPreview = true,
                AsOfHeight = preview.Height - 1,
                Reserve = reserve,
                RecoveryAddress = preview.Recovery,
                CanSend = preview.Cannot == null,
                WhyNot = preview.Cannot,
                preview.Warning,
                // The tokens the wallet would name; who signs a Recover() elsewhere puts them in its Data.
                Tokens = preview.Named == null ? null : new { preview.Named.Take, preview.Named.Leave },
                // Before the Recover()'s fee.
                VfxMoves = moved.Where(i => i.Kind is Kinds.Vfx or Kinds.WaitingPayment).Sum(i => i.Amount),
                NotMoved = notMoved.Select(Show).ToList(),
                Moved = moved.Select(Show).ToList(),
                // The list goes on: ask again with this as "from".
                More = preview.More,
                NextSteps = NextSteps(notMoved.Select(i => (i.Outcome, i.Reason)).ToHashSet(), inProgress: false),
            };
        }

        /// <summary>What of the reserve's balances a Recover() sent now would leave on the reserve, and what its owner should know of it; null when this node cannot tell just now. Throws nothing: the Recover() goes out whatever is said of it.</summary>
        internal static async Task<(List<RecoveryItem> Stays, string? Warning)?> ExpectedToStay(string reserve, IReadOnlyCollection<string>? take, IReadOnlyCollection<string>? leave)
        {
            try
            {
                return await Steady(() => StateData.PreviewRecovery(reserve, take, leave, units: 0)) is { } preview
                    ? (preview.Items.Where(i => i.Outcome != Outcomes.Moved).ToList(), preview.Warning) : null;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"What a Recover() of {reserve} leaves could not be told beforehand: {ex.Message}", "RecoveryReceipts.ExpectedToStay()");
                return null;
            }
        }

        /// <summary>An item as the preview and the receipt show it.</summary>
        internal static object Show(RecoveryItem item) => new
        {
            Kind = item.Kind == Kinds.Contract && Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(item.Id) ? "Vault" : item.Kind.ToString(),
            Id = item.Id.Length == 0 ? null : item.Id, item.Name, item.Ticker,
            Amount = item.Kind is Kinds.Contract or Kinds.TokenOwnership or Kinds.Part or Kinds.DomainName ? (decimal?)null : item.Amount,
            Outcome = item.Outcome.ToString(),
            Reason = item.Reason == Reasons.None ? null : item.Reason.ToString(),
            Why = Why(item),
        };

        private static string? Why(RecoveryItem item) => (item.Outcome, item.Reason) switch
        {
            (Outcomes.Stayed, Reasons.RecoveryAddressFull) => "The recovery address is full: it has no room for another token.",
            (Outcomes.Stayed, Reasons.SumTooLarge) => "The recovery address holds so much of this token already that the sum would be larger than the largest amount there is.",
            (Outcomes.Stayed, Reasons.NamedToLeave) => "The Recover() named this token as one that leaves the recovery address, so it does not move there.",
            (Outcomes.Stayed, Reasons.NotAtThatHeight) => "By the rules of that block a Recover() moved no tokens.",
            (Outcomes.Stayed, Reasons.Stopped) => item.Kind == Kinds.Part ? "The recovery stopped before it came to this, so it is still on the reserve." : "The recovery stops before it comes to this.",
            (Outcomes.Stayed, Reasons.NeverMoves) => "A domain name cannot be taken off a reserve: neither a Recover() nor the reserve itself can hand it on.",
            (Outcomes.Stayed, Reasons.SameAddress) => "The reserve is its own recovery address.",
            (Outcomes.Stayed, _) => "It could not be moved because of what its own data holds. The rest went on.",
            (Outcomes.WaitsForHandover, _) => "The vault holds new Bitcoin deposits. It is locked to the recovery address and changes hands by itself once they are buried deep enough.",
            (Outcomes.ToPayee, _) => "It was due before the Recover(), so it goes to whom it was sent.",
            (Outcomes.Moved, _) when item.Kind == Kinds.WaitingPayment && item.Name != null => "The transfer was called back. What it would have handed over is listed by itself.",
            (Outcomes.ToReserve, _) => "The Recover() named it as one that leaves the full recovery address, to make room for a token of the reserve.",
            _ => null,
        };

        /// <summary>What to do about what did not move, by what became of it and why, in order. Nothing when all of it goes by itself.</summary>
        internal static List<string> NextSteps(IReadOnlySet<(Outcomes Outcome, Reasons Reason)> notMoved, bool inProgress)
        {
            var steps = new List<string>();
            var reasons = notMoved.Where(i => i.Outcome == Outcomes.Stayed).Select(i => i.Reason).ToHashSet();
            var gaveWay = notMoved.Any(i => i.Outcome == Outcomes.ToReserve);
            var another = reasons.Overlaps(new[] { Reasons.RecoveryAddressFull, Reasons.SumTooLarge, Reasons.NamedToLeave, Reasons.Failed, Reasons.NotAtThatHeight, Reasons.Stopped }) || gaveWay;
            if (reasons.Contains(Reasons.NeverMoves)) steps.Add("For the domain name there is nothing to do: it stays on the reserve, and holds nothing else back.");
            if (!another) return steps;
            if (inProgress) steps.Add("Wait until the recovery that goes on is complete: another Recover() is refused until then.");
            if (reasons.Contains(Reasons.RecoveryAddressFull))
                steps.Add(RecoveryTokens.Active((Globals.LastBlock?.Height ?? 0) + 1)
                    ? $"For the tokens that found no room: name in another Recover() which of them come (take) and which tokens of the recovery address give way to them (leave), up to {RecoveryTokens.MaxNames} each way. Without names the wallet picks ones the recovery address cannot send on."
                    : "For the tokens that found no room: send tokens on from the recovery address first, then send another Recover().");
            if (reasons.Contains(Reasons.SumTooLarge))
                steps.Add("For a token whose sum would be too large: it cannot go to the recovery address while that address holds so much of it. Send some of it on from there first, then send another Recover().");
            if (reasons.Contains(Reasons.NamedToLeave) || gaveWay)
                steps.Add("A token that left the recovery address is on the reserve and stays yours: a later Recover() brings it back once there is room.");
            if (reasons.Contains(Reasons.Stopped))
                steps.Add("For what the recovery did not come to: the reserve's recovery preview says whether something would stop another one, and what. Once nothing does, send another Recover().");
            if (reasons.Contains(Reasons.Failed))
                steps.Add("For what could not be moved: another Recover() tries it again. If it stays again, report the Recover()'s hash.");
            if (reasons.Contains(Reasons.NotAtThatHeight)) steps.Add("For the tokens that did not move by the rules of that block: another Recover() moves them.");
            steps.Add($"Before another Recover(), send {TransactionValidatorService.CallBackRest} VFX to the reserve if it has none left: a Recover() takes all its VFX along, and the next one pays its fee from there.");
            return steps;
        }
    }
}
