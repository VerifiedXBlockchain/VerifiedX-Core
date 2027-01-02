using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What this node knows of a transaction, by its hash, kept apart: how far its send came, whether a block of this chain holds it, whether that
    /// block is final, and (<see cref="Answer.Outcome"/>) what became of what it asked for, where more follows than the block that takes it. Each
    /// is said only when it is known. Read by the wallet API alone: nothing here decides anything for the chain.
    /// </summary>
    internal static class TransactionLookUp
    {
        internal enum Statuses
        {
            /// <summary>Nothing says more; never to be read as "not sent".</summary>
            Unknown,
            /// <summary>It was made here and given to nobody.</summary>
            NotSent,
            HeldHere, TakenByPeers, Refused,
            /// <summary>A block of this chain holds it, and can still be rolled back.</summary>
            InBlock,
            /// <summary>A block of this chain at or below its last final checkpoint holds this very transaction.</summary>
            Final,
            /// <summary>No block holds it, and none can any more: a final block is past the time in which one could.</summary>
            Expired,
        }

        internal sealed class Answer
        {
            /// <summary>Whether this node knows anything of the transaction. The rest is as true without it.</summary>
            public bool Success { get; set; } = true;
            public string Status { get; set; } = "";
            public string Message { get; set; } = "";
            public string Hash { get; set; } = "";
            public string? TransactionType { get; set; }
            public bool IsInBlock { get; set; }
            /// <summary>True only for this transaction in a final block.</summary>
            public bool IsFinal { get; set; }
            public long? Height { get; set; }
            public string? BlockHash { get; set; }
            public long? BlocksOnTop { get; set; }
            /// <summary>The chain's last final block; null while finality is not active on it.</summary>
            public long? LastFinalHeight { get; set; }
            /// <summary>The block all of this is as of.</summary>
            public long AsOfHeight { get; set; }
            public bool WaitsInMempool { get; set; }
            /// <summary>When it was sent from here, and the peers' last answers; null when it was not sent from here (or longer ago than this node keeps).</summary>
            public long? SentAt { get; set; }
            public long? HeardAt { get; set; }
            public int? PeersAccepted { get; set; }
            public int? PeersRefused { get; set; }
            public int? PeersSilent { get; set; }
            public int? PushedToInbound { get; set; }
            public int? PeersNotAsked { get; set; }
            /// <summary>The blocks searched for it, and where to go on when they are not all: null when it needed no search.</summary>
            public long? SearchedFrom { get; set; }
            public long? SearchedThrough { get; set; }
            public long? ContinueFrom { get; set; }
            /// <summary>What became of what it asked for, once it is in a block: null when nothing more follows, or nothing that this tells.</summary>
            public object? Outcome { get; set; }
        }

        /// <summary>How long one answer searches from a block its caller named, and how many blocks one query reads.</summary>
        internal static TimeSpan SearchLimit = TimeSpan.FromSeconds(5);
        private const int BlocksAQuery = 10;
        /// <summary>One search at a time: a block is read whole, and the reads are the same disk's as the node's own.</summary>
        private static readonly SemaphoreSlim OneSearch = new(1, 1);

        internal static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

        /// <summary>The answer for one hash; null when blocks are applied without a pause. <paramref name="fromBlock"/>: where to begin to search for one this node knows no time of.</summary>
        internal static async Task<Answer?> Find(string hash, long? fromBlock)
        {
            hash = hash.ToLowerInvariant();
            for (var tries = 0; tries < 3; tries++)
            {
                var search = await Locate(hash, fromBlock);
                // A block found before the rollback of it is no block of this chain: looked for again.
                var (moved, read) = (new Answer(), new Answer());
                // A block is listed a moment before its apply begins: until then the state does not have what became of it. Not waited for where the apply failed.
                var answer = await RecoveryReceipts.Steady(() => read = Describe(hash, search) ?? moved, tooSoon: () => read.Outcome != null
                    && read.Height > StateData.StateAppliedThrough && !StateTreiStatusService.HoldsStateAppliedThroughDown());
                if (!ReferenceEquals(answer, moved)) return answer;
            }
            return null;
        }

        // ── What this node has of it ─────────────────────────────────────────────────────────────────────────────

        private sealed record Known(Transaction? Waiting, List<Transaction> Wallet, SendRecord? Sent)
        {
            internal static Known Of(string hash) => new(
                TransactionData.GetPool().Find(DbQuery.EQ(nameof(Transaction.Hash), hash)).FirstOrDefault(t => t.Hash == hash),
                TransactionData.GetAll().Find(DbQuery.EQ(nameof(Transaction.Hash), hash)).Where(t => t.Hash == hash).ToList(),
                SendRecord.Of(hash));

            internal bool Anything => Waiting != null || Wallet.Count > 0 || Sent != null;
            internal long? Timestamp => Waiting?.Timestamp ?? Sent?.Timestamp ?? Wallet.FirstOrDefault()?.Timestamp;
            internal TransactionType? Type => Waiting?.TransactionType ?? Sent?.TransactionType ?? Wallet.FirstOrDefault()?.TransactionType;
        }

        // ── Its block ────────────────────────────────────────────────────────────────────────────────────────────

        private sealed class Search
        {
            public long? Found, From, Through, ContinueFrom;
            /// <summary>Why not each block that could hold it was searched, and what helps; null when each was.</summary>
            public string? NotWhole;
            /// <summary>The chain is past the time in which a block could take it, by how many blocks.</summary>
            public long? OverFor;
            /// <summary>The same by a final block, and none of the blocks that could hold it does.</summary>
            public bool NoBlockCan;
        }

        /// <summary>
        /// The block that holds it. Its own time bounds the blocks that can (LedgerIntegrityRules.TimestampOutsideItsBlock), so for one this node
        /// has anything of those alone are read; for another the blocks from the one its caller names. The last blocks are not read at
        /// all: their transactions are in memory (<see cref="TxHashGuard"/>).
        /// </summary>
        private static async Task<Search> Locate(string hash, long? fromBlock)
        {
            var search = new Search();
            if (Globals.MemBlocks.TryGetValue(hash, out var recent) && Holds(recent, hash)) { search.Found = recent; return search; }
            var known = Known.Of(hash);
            var hints = known.Wallet.Select(t => t.Height).Concat(known.Type == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST
                ? VBTCWithdrawalRequest.GetAllByTransactionHash(hash).Select(r => r.RequestBlockHeight) : Enumerable.Empty<long>());
            foreach (var height in hints.Where(h => h > 0).Distinct().ToList())
                if (Holds(height, hash)) { search.Found = height; return search; }

            var tip = Globals.LastBlock?.Height ?? -1;
            var final = FinalHeight();
            var inMemoryFrom = InMemoryFrom(tip);
            if (known.Timestamp is { } time && BlocksOf(time, tip) is { } blocks)
            {
                // Only where the time is a rule of the block's own. (An old withdrawal request can still be carried by a holder of its vault's key:
                // LedgerIntegrityRules.AgedWithdrawalRequestRefusal.)
                if (blocks.Through < tip && blocks.From >= Globals.PathAuditRulesHeight && known.Type != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST) search.OverFor = tip - blocks.Through;
                var byAFinalBlock = search.OverFor != null && final > blocks.Through;
                // To say that no block can hold it every one is read, those in memory too.
                await Read(hash, search, blocks.From, byAFinalBlock ? blocks.Through : Math.Min(blocks.Through, inMemoryFrom - 1), limit: null);
                search.NoBlockCan = byAFinalBlock && search.NotWhole == null && search.Found == null;
                (search.From, search.Through) = (blocks.From, search.ContinueFrom - 1 ?? blocks.Through);
                return search;
            }
            if (fromBlock is { } from && from < inMemoryFrom)
            {
                await Read(hash, search, Math.Max(0, from), inMemoryFrom - 1, SearchLimit);
                (search.From, search.Through) = (Math.Max(0, from), search.ContinueFrom - 1 ?? tip);
                return search;
            }
            (search.From, search.Through) = (Math.Min(inMemoryFrom, tip), tip);
            if (known.Timestamp != null) search.NotWhole = "which blocks could hold it cannot be told here, as this node misses a block. Name one to search from (fromBlock)";
            return search;
        }

        /// <summary>Reads the blocks of a range, in order, for the one that holds it.</summary>
        private static async Task Read(string hash, Search search, long from, long through, TimeSpan? limit)
        {
            if (from > through) return;
            if (!await OneSearch.WaitAsync(SearchLimit)) { (search.ContinueFrom, search.NotWhole) = (from, "another search is under way. Ask again"); return; }
            try
            {
                for (var (next, watch) = (from, System.Diagnostics.Stopwatch.StartNew()); next <= through; next += BlocksAQuery)
                {
                    var last = Math.Min(next + BlocksAQuery - 1, through);
                    var rows = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS).Query().Where(DbQuery.Between(nameof(Block.Height), next, last))
                        .Select("{ at: $.Height, held: ARRAY($.Transactions[*].Hash) }").ToList();
                    if (rows.Select(r => r["at"].AsInt64).Distinct().Count() != last - next + 1) search.NotWhole = "this node misses a block that could. Ask another node";
                    foreach (var row in rows)
                        if (row["held"].AsArray is { } held && held.Any(h => h.IsString && h.AsString == hash)) { search.Found = row["at"].AsInt64; return; }
                    if (last < through && watch.Elapsed > limit) { (search.ContinueFrom, search.NotWhole) = (last + 1, "there are more. Go on from ContinueFrom"); return; }
                    await Task.Yield();
                }
            }
            finally { OneSearch.Release(); }
        }

        private static bool Holds(long height, string hash) => Of(height, hash) != null;

        private static (Block Block, Transaction Transaction)? Of(long height, string hash) =>
            height <= (Globals.LastBlock?.Height ?? -1) && BlockchainData.GetBlockByHeight(height) is { } block
                && block.Transactions?.FirstOrDefault(t => t.Hash == hash) is { } held ? (block, held) : null;

        /// <summary>The first of the blocks up to the tip whose transactions are all in memory; above the tip when not even the tip's are.</summary>
        private static long InMemoryFrom(long tip)
        {
            var from = tip + 1;
            while (TxHashGuard.BlockTimes.ContainsKey(from - 1)) from--;
            return from;
        }

        /// <summary>The blocks that can hold a transaction of this time, as far as the chain goes; null when the store misses one this asks for.</summary>
        private static (long From, long Through)? BlocksOf(long time, long tip)
        {
            const long margin = LedgerIntegrityRules.BlockTimeMarginSeconds;
            return FirstFrom(time - Globals.MaxFutureSkewSeconds - margin, tip) is { } from && FirstFrom(time + Globals.MaxTxAgeSeconds + margin + 1, tip) is { } after
                ? (from, after - 1) : null;
        }

        /// <summary>The first block of this time or later (the times never fall with the height), one above the tip when there is none.</summary>
        private static long? FirstFrom(long time, long tip)
        {
            var (low, high) = (0L, tip + 1);
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (BlockchainData.StoredBlockTimeAt(middle) is not { } at) return null;
                if (at < time) low = middle + 1;
                else high = middle;
            }
            return low;
        }

        /// <summary>
        /// The last final block of this chain, -1 for none yet; null while finality is not active: what it finds before
        /// Globals.FinalityEnforceHeight is only recorded, and keeps no node from rolling back (Finality.RollbackRefusal).
        /// </summary>
        private static long? FinalHeight()
        {
            if ((Globals.LastBlock?.Height ?? 0) + 1 < Globals.FinalityEnforceHeight) return null;
            if (Finality.LastFinal() is not { } final) return -1;
            var height = FinalityVote.HeightOf(final.Epoch);
            return BlockchainData.StoredBlockHashAt(height) == final.Hash ? height : -1;
        }

        // ── What is said of it ───────────────────────────────────────────────────────────────────────────────────

        /// <summary>Null when the block found is no longer this chain's.</summary>
        private static Answer? Describe(string hash, Search search)
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            var final = FinalHeight();
            var known = Known.Of(hash);
            var answer = new Answer { Hash = hash, AsOfHeight = tip, LastFinalHeight = final >= 0 ? final : null, TransactionType = known.Type?.ToString(), WaitsInMempool = known.Waiting != null };
            if (known.Sent is { } sent)
            {
                (answer.SentAt, answer.HeardAt) = (sent.WhyNotSent == null ? sent.SentAt : null, sent.HeardAt == 0 ? null : sent.HeardAt);
                if (sent.HeardAt > 0)
                    (answer.PeersAccepted, answer.PeersRefused, answer.PeersSilent, answer.PushedToInbound, answer.PeersNotAsked) = (sent.Took, sent.Refused, sent.Unanswered, sent.PushedToInbound, sent.NotAsked);
            }

            if ((Globals.MemBlocks.TryGetValue(hash, out var recent) ? Of(recent, hash) : null) is { } inMemory) return InBlock(answer, inMemory, final);
            if (search.Found is { } found) return Of(found, hash) is { } there ? InBlock(answer, there, final) : null;

            (answer.SearchedFrom, answer.SearchedThrough, answer.ContinueFrom) = (search.From, search.Through, search.ContinueFrom);
            var status = NotInBlock(known, search);
            (answer.Status, answer.Success) = (status.ToString(), known.Anything);
            answer.Message = Says(status, known, search);
            return answer;
        }

        private static Statuses NotInBlock(Known known, Search search)
        {
            var waits = known.Waiting != null;
            if (known.Sent is { WhyNotSent: not null } && !waits) return Statuses.NotSent;
            if (search.NoBlockCan) return Statuses.Expired;
            return known.Sent?.Status switch
            {
                P2PClient.RelayAnswers.TakenByPeers => Statuses.TakenByPeers,
                // One that refused it may have kept it, and a block have taken it: while it waits here none has, else each block that could was searched.
                P2PClient.RelayAnswers.RefusedByAll when waits || search.NotWhole == null => Statuses.Refused,
                P2PClient.RelayAnswers.HeldHere when waits => Statuses.HeldHere,
                _ => Statuses.Unknown,
            };
        }

        private static Answer InBlock(Answer answer, (Block Block, Transaction Transaction) held, long? final)
        {
            var height = held.Block.Height;
            answer.IsInBlock = true;
            answer.IsFinal = final >= height;
            answer.Status = (answer.IsFinal ? Statuses.Final : Statuses.InBlock).ToString();
            (answer.Height, answer.BlockHash, answer.BlocksOnTop, answer.TransactionType) = (height, held.Block.Hash, answer.AsOfHeight - height, held.Transaction.TransactionType.ToString());
            answer.Outcome = Outcome(held.Transaction, height);
            answer.Message = (answer.IsFinal ? $"Block {height} holds it and is final."
                    : $"Block {height} holds it, with {answer.BlocksOnTop} block(s) on top, and can still be rolled back: "
                        + (final == null ? "finality is not active on this chain yet, so no block is called final." : final < 0 ? "no block of this chain is final yet." : $"the last final block is {final}."))
                + (answer.Outcome == null ? "" : " What it asked for goes on after that: see Outcome.");
            return answer;
        }

        private static string Says(Statuses status, Known known, Search search)
        {
            var waits = known.Waiting != null;
            var where = waits ? " It waits in this node's mempool, which sends it again: do not make another." : " It no longer waits in this node's mempool.";
            var over = search.NotWhole != null && known.Anything ? $" Not every block that could hold it was searched: {search.NotWhole}."
                : search.OverFor is { } blocks ? $" The time in which a block takes it ended {blocks} block(s) ago, and no block of this chain holds it. No final block is past that time yet, so this can still change." : "";
            const string check = " Check it again before you make another.";
            switch (status)
            {
                case Statuses.NotSent: return $"It was made on this node and not sent to anybody: {known.Sent!.WhyNotSent}.";
                case Statuses.Expired: return "No block holds it, and none can any more: the time in which a block takes it ended before the last final block. Nothing was done by it.";
                case Statuses.TakenByPeers: return "At least one peer took it. It was found in no block yet." + (waits ? " It waits in this node's mempool too." : where) + over + " Do not make another while a block can still take it.";
                case Statuses.HeldHere: return "No peer was connected when it was sent: only this node has it." + where + over;
                case Statuses.Refused: return "Each peer that was asked refused it. Peers give no reason, and one that refuses it may still keep it." + where + over + (waits ? "" : check);
            }
            if (known.Sent is { WhyNotSent: null } sent)
                return (sent.Asking ? "It was sent from here, and the peers' answers are not in (or were lost when this node stopped)." : sent.Status == P2PClient.RelayAnswers.HeldHere ? "No peer was connected when it was sent."
                    : sent.Status == P2PClient.RelayAnswers.RefusedByAll ? "Each peer that was asked refused it, and one that refuses it may still keep it."
                    : "It was sent from here, and it is not known whether a peer has it: not each of them answered.") + where + over + (waits ? "" : check);
            if (waits) return "It waits in this node's mempool. This node has no record of sending it itself, so what other nodes have of it is not known." + over + " Do not make another.";
            if (known.Wallet.Count > 0) return "This node's wallet lists it, with no record of what the peers answered, and it was found in no block." + over + check;
            return "This node knows nothing of it" + (search.ContinueFrom is { } next ? $", and has not searched all blocks yet: ask again with fromBlock={next}."
                : search.NotWhole != null ? $". Not every block that could hold it was searched: {search.NotWhole}.{check}"
                : $", and none of the blocks from {search.From} on holds it. If it may be in an older one, give a block from before it was sent (fromBlock). That it is not found does not say that it was not sent:{check.ToLowerInvariant()}");
        }

        // ── What became of what it asked for ─────────────────────────────────────────────────────────────────────

        private static object? Outcome(Transaction tx, long height)
        {
            if (SameBlockDebitGuard.IsReserveRecover(tx, height)) return OfRecovery(tx);
            if (tx.FromAddress?.StartsWith("xRBX", StringComparison.Ordinal) == true && tx.TransactionType != TransactionType.RESERVE) return OfReserveSend(tx);
            return tx.TransactionType switch
            {
                TransactionType.VBTC_V2_BRIDGE_LOCK => OfBridgeLock(tx),
                TransactionType.VBTC_V2_WITHDRAWAL_REQUEST => OfWithdrawal(tx),
                TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC => OfExit(tx),
                _ => null,
            };
        }

        private static object OfReserveSend(Transaction tx)
        {
            var row = ReserveTransactions.GetTransactions(tx.Hash);
            var (status, message) = row?.ReserveTransactionStatus switch
            {
                ReserveTransactionStatus.Pending => ("Pending", "It waits on the reserve account. Until it is paid its owner can call it back or recover the account."),
                ReserveTransactionStatus.Confirmed => ("Paid", "It was handed over to whom it was sent."),
                ReserveTransactionStatus.CalledBack => ("CalledBack", "It went back to the reserve account: its owner called it back, or it could not be handed over when it was due. Whom it was sent to did not get it."),
                ReserveTransactionStatus.Recovered => ("Recovered", "The reserve account was recovered first: it went to the recovery address. Whom it was sent to did not get it."),
                _ => ("Unknown", "This node has no record of what became of it."),
            };
            return new { Kind = "ReservePayment", Status = status, Message = message, DueAt = row?.ConfirmTimestamp };
        }

        private static object OfRecovery(Transaction tx)
        {
            var receipt = RecoveryReceipts.Find(tx.Hash, int.MaxValue) is { } found ? JObject.FromObject(found) : null; // (a page past the last: its lists are left to the route that pages them)
            return new
            {
                Kind = "Recovery",
                Status = (string?)receipt?["Status"] ?? nameof(RecoveryReceipts.Statuses.Unknown),
                Message = (string?)receipt?["Message"] ?? "This node did not follow this recovery. By the reserve's address GetRecoveryReceipt says whether one goes on.",
                Reserve = tx.FromAddress,
                Details = receipt == null ? null : $"GetRecoveryReceipt/{tx.Hash}",
            };
        }

        private static object OfBridgeLock(Transaction tx)
        {
            var lockId = DataOf(tx, "LockId")?.Trim() ?? "";
            var own = BridgeLockRecord.GetByLockId(lockId);
            if (own != null && !string.Equals(own.VfxLockTxHash, tx.Hash, StringComparison.OrdinalIgnoreCase)) own = null;
            var chain = VBTCBridgeLockState.GetByLockId(lockId);
            if (chain?.LockTxHash != tx.Hash) chain = null;
            // What failed of a lock the chain holds is its mint, or this node's wait for its block: the lock did not.
            var stopped = own?.Status == BridgeLockStatus.Failed && chain != null;
            return new
            {
                Kind = "BridgeToBase",
                // This node follows the mint on Base of its own locks alone; of another the chain knows that it is locked.
                Status = stopped ? nameof(BridgeLockStatus.Locked) : own?.Status.ToString() ?? (chain != null ? nameof(BridgeLockStatus.Locked) : "Unknown"),
                Message = stopped ? "The vBTC is locked, and its mint on Base has stopped. " + (own!.AutoRetryGaveUp || string.IsNullOrEmpty(own.MintContract) ? "Retry the mint of this same lock." : "This node takes it up again by itself.") + " Do not lock again for it."
                    : own != null ? "The bridge's own step, as this node follows it. The bridge has finished once it is minted on Base."
                    : chain != null ? "The vBTC is locked. Whether it was minted on Base is known to the node it was locked from, and on Base." : "This node has no record of this lock.",
                LockId = lockId,
                own?.BaseTxHash,
                LastError = own?.ErrorMessage,
            };
        }

        private const string Requested = "Requested", Fixed = "Fixed", Held = "Held", Releasing = "Releasing", Signed = "Signed", Confirmed = "Confirmed", Refunded = "Refunded", Closed = "Closed", Failed = "Failed";

        private static object OfWithdrawal(Transaction tx)
        {
            var rows = VBTCWithdrawalRequest.GetAllByTransactionHash(tx.Hash);
            var parts = rows.Select(r => BtcVaultView.Row(r.SmartContractUID, tx.Hash) is { } held
                ? PartOf(held)
                // A vault the chain does not watch: no report of it is ever made.
                : (Uid: r.SmartContractUID, State: r.Status == VBTCWithdrawalStatus.Cancelled ? Refunded : r.IsCompleted || r.Status == VBTCWithdrawalStatus.Completed ? Signed : Requested, Txid: r.BTCTxHash)).ToList();
            return Payout("Withdrawal", parts, BtcReportDelay.Withdrawal(rows.Select(r => r.SmartContractUID), tx.Hash));
        }

        private static object OfExit(Transaction tx)
        {
            var burn = DataOf(tx, "BaseBurnTxHash") ?? "";
            var exit = VBTCBridgeBtcExitState.GetByBurnHash(burn);
            if (exit?.ExitTxHash != tx.Hash) exit = null;
            var parts = exit == null ? new() : BtcWithdrawals.IsWatchedExit(exit)
                ? BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).Select(PartOf).ToList()
                : new() { (Uid: exit.SmartContractUID, State: exit.IsFailedRecord ? Failed : exit.IsComplete ? Signed : Requested, Txid: exit.IsFailedRecord ? null : exit.BtcTxHash) };
            return Payout("BridgeExit", parts, exit == null ? null : BtcReportDelay.Exit(burn), exit?.IsFailedRecord == true);
        }

        /// <summary>One vault's part, with the Bitcoin transaction that pays it: never one that returns its coins to the vault, nor one that can confirm no more.</summary>
        private static (string Uid, string State, string? Txid) PartOf(VaultWithdrawalRow row)
        {
            var newest = row.Pins.LastOrDefault(p => !p.Dead);
            var state = row.State switch
            {
                VaultWithdrawalState.Waiting => Requested,
                VaultWithdrawalState.Pinned => newest?.IsRelease == true ? Releasing : Fixed,
                VaultWithdrawalState.Held => Held,
                VaultWithdrawalState.Settled => Confirmed,
                _ => row.IsBridgeExit && row.ExitRefundedAtVfxHeight == 0 ? Closed : Refunded,
            };
            return (row.SmartContractUID, state, state == Fixed ? newest?.Txid : state == Confirmed ? row.SettledTxid : null);
        }

        /// <summary>A Bitcoin payout of one or more vaults: as far as the one that is furthest behind.</summary>
        private static object Payout(string kind, List<(string Uid, string State, string? Txid)> parts, BtcReportDelay.Answer? reporting, bool failed = false)
        {
            bool All(string state) => parts.All(p => p.State == state);
            var status = failed ? Failed : new[] { Requested, Held, Releasing, Fixed, Signed }.FirstOrDefault(s => parts.Any(p => p.State == s))
                ?? (parts.Count == 0 ? "Unknown" : All(Confirmed) ? Confirmed : All(Refunded) ? Refunded : parts.Any(p => p.State == Confirmed) ? "PartlyPaid" : Closed);
            return new
            {
                Kind = kind,
                Status = status,
                Message = status switch
                {
                    Requested => "No Bitcoin transaction is fixed for it yet, or not for each part.",
                    Held => "Another transaction took its coins. A payment signed for it may still confirm; if none does it is refunded.",
                    Releasing => "It is being given up by whoever asked for it: a Bitcoin transaction returns its coins to the vault, and once that is confirmed the vBTC is given back, less its fee. If a payment of it confirms first, it is paid instead.",
                    Fixed => "The chain has fixed its Bitcoin transaction, which the vault's signers sign and broadcast. No report of Bitcoin shows it confirmed yet. The chain does not record the signing by itself.",
                    Signed => "The chain has recorded its Bitcoin transaction. No report shows it confirmed: for this vault none is made. Look it up on Bitcoin.",
                    Confirmed => "A verified report of Bitcoin shows it paid.",
                    Refunded => "It was not paid on Bitcoin and was given back.",
                    "PartlyPaid" => "Part of it was paid on Bitcoin, by a verified report, and part was not: see Parts.",
                    Closed => "It was closed without a payment on Bitcoin, and not for each part is a refund recorded: see Parts.",
                    Failed => "The exit was closed without a payment on Bitcoin.",
                    _ => "This node has no record of what became of it.",
                },
                Parts = parts.Select(p => new { SmartContractUID = p.Uid, Status = p.State, BitcoinTxid = p.Txid }).ToList(),
                // Whether the reports it waits for are late, as this node sees Bitcoin: beside the chain's answer, not part of it.
                BitcoinReporting = reporting,
            };
        }

        private static string? DataOf(Transaction tx, string field)
        {
            try { return ConsensusData.ParseObjectNoDates(tx.Data)[field]?.ToObject<string?>(); }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException) { return null; }
        }
    }
}
