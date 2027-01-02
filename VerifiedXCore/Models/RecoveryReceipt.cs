using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Models
{
    /// <summary>One thing a reserve's Recover() came to, and what became of it: in the preview what would, in the receipt what the blocks did.</summary>
    public class RecoveryItem
    {
        public enum Kinds
        {
            Vfx,
            /// <summary>A delayed payment or transfer of the reserve that was still waiting. <see cref="Id"/>: its hash; <see cref="Amount"/>: the VFX it held.</summary>
            WaitingPayment,
            /// <summary>An NFT, a token's contract or a vault, by its contract id.</summary>
            Contract,
            /// <summary>A balance of a token.</summary>
            Token,
            /// <summary>The ownership of a token: the right to pause it, mint it or hand it on.</summary>
            TokenOwnership,
            /// <summary>A balance of a vault's vBTC.</summary>
            Vbtc,
            /// <summary>A whole part of the recovery, when it failed.</summary>
            Part,
            /// <summary>A domain name (VFX or Bitcoin) that was handed to the reserve.</summary>
            DomainName,
        }

        public enum Outcomes
        {
            /// <summary>It is the recovery address's.</summary>
            Moved,
            /// <summary>It is still on the reserve.</summary>
            Stayed,
            /// <summary>A vault, locked to the recovery address, that changes hands once its young deposits are buried.</summary>
            WaitsForHandover,
            /// <summary>A payment that was due before the Recover(): it goes to whom it was sent.</summary>
            ToPayee,
            /// <summary>A token of the recovery address that changed places with one of the reserve, as the Recover() named it.</summary>
            ToReserve,
        }

        /// <summary>
        /// NotAtThatHeight: before the path-audit rules a recovery moved no token. Stopped: the recovery ended before it came to this.
        /// NeverMoves: no transaction takes it off a reserve.
        /// </summary>
        public enum Reasons { None, RecoveryAddressFull, SumTooLarge, NamedToLeave, SameAddress, Failed, NotAtThatHeight, Stopped, NeverMoves }

        public Kinds Kind { get; set; }
        public string Id { get => _id; set => _id = value ?? ""; } // (the database gives an empty text back as null)
        private string _id = "";
        public string? Name { get; set; }
        public string? Ticker { get; set; }
        public decimal Amount { get; set; }
        public Outcomes Outcome { get; set; }
        public Reasons Reason { get; set; }

        /// <summary>A token's name has any length where it was deployed before names had a limit.</summary>
        private static string? Cut(string? text) => text is { Length: > 64 } ? text[..64] : text;

        internal static RecoveryItem Of(Kinds kind, string? id, decimal amount = 0M, Outcomes outcome = Outcomes.Moved, Reasons reason = Reasons.None, string? name = null, string? ticker = null) =>
            new() { Kind = kind, Id = id ?? "", Amount = amount, Outcome = outcome, Reason = reason, Name = Cut(name), Ticker = Cut(ticker) };

        /// <summary>A delayed send of the reserve: the VFX it holds, or the kind of transfer it is.</summary>
        internal static RecoveryItem Of(ReserveTransactions send) => send.TransactionType == TransactionType.TX
            ? Of(Kinds.WaitingPayment, send.Hash, send.Amount) : Of(Kinds.WaitingPayment, send.Hash, name: send.TransactionType.ToString());

        internal RecoveryItem As(Outcomes outcome, Reasons reason = Reasons.None) => Of(Kind, Id, Amount, outcome, reason, Name, Ticker);
    }

    /// <summary>
    /// This node's own record of a reserve's Recover(): which it was, and the block that carried it. What moved is in its parts
    /// (<see cref="RecoveryReceiptPart"/>). Not chain state: kept for the reserves of this wallet and for those one was sent for through this
    /// node, written once a block is applied in full, in no snapshot, and read by no rule.
    /// </summary>
    public class RecoveryReceipt
    {
        public const string CollectionName = "rsrv_recovery_receipts";
        /// <summary>How many receipts of a reserve that is not this wallet's are kept.</summary>
        internal const int KeptOfOthers = 10;

        /// <summary>The Recover()'s transaction hash.</summary>
        [BsonId] public string Id { get; set; } = "";
        public string Reserve { get; set; } = "";
        public string Recovery { get => _recovery; set => _recovery = value ?? ""; }
        /// <summary>The block that carried it and that block's hash; 0 and empty while it was only sent.</summary>
        public long Height { get; set; }
        public string BlockHash { get => _blockHash; set => _blockHash = value ?? ""; }
        private string _recovery = "", _blockHash = "";
        /// <summary>The reserve's nonce in the state before it was sent from here: while it is the same, no block has taken anything of the reserve's since.</summary>
        public long NonceBefore { get; set; }
        /// <summary>The reserve's nonce in the state after the block that carried it, 0 when that is not known.</summary>
        public long NonceAfter { get; set; }
        /// <summary>Of one that was sent and is in no block: the blocks above this height were taken back after it was sent (the lowest such height), null when none were.</summary>
        public long? TakenBackTo { get; set; }
        /// <summary>When it was sent through this node, 0 when it was seen in a block only; and the time of its recovery signature.</summary>
        public long SentAt { get; set; }
        public long SignedAt { get; set; }
        /// <summary>Why the last block did not take it further, when something holds it up.</summary>
        public Holds HeldUpBy { get; set; }

        public enum Holds { Nothing, PaymentsDueFirst, AFault }

        /// <summary>Headers are read and written again by the block apply and by who sends one.</summary>
        private static readonly object _write = new();

        private static ILiteCollection<RecoveryReceipt> Rows(LiteDatabase? db = null) => (db ?? DbContext.DB_Reserve).GetCollection<RecoveryReceipt>(CollectionName);

        internal static void EnsureIndexes(LiteDatabase db)
        {
            var rows = Rows(db);
            rows.EnsureIndex(nameof(Reserve), "$.Reserve");
            rows.EnsureIndex(nameof(Height), "$.Height");
            RecoveryReceiptPart.Rows(db).EnsureIndex(nameof(RecoveryReceiptPart.Height), "$.Height");
        }

        internal static RecoveryReceipt? Of(string hash) => Rows().FindById(hash);

        /// <summary>Whether this one moved the nonce on from where it was when <paramref name="sent"/> was sent from here.</summary>
        internal bool MovedTheNonceSince(RecoveryReceipt sent) => Height > 0 && NonceAfter > sent.NonceBefore;

        /// <summary>
        /// Whether a block took this one after <paramref name="sent"/> was sent from here: whoever sent that one did not know of it. By the
        /// nonce; and where blocks were taken back since, which had moved the nonce too, by the height. Not by the time: a block's is its maker's.
        /// </summary>
        internal bool TakenSince(RecoveryReceipt sent) => MovedTheNonceSince(sent) || (Height > 0 && Height > sent.TakenBackTo);

        /// <summary>Those of one reserve, the latest first, one not in a block yet before all. (The database takes two addresses that differ in letter case alone for one.)</summary>
        internal static List<RecoveryReceipt> OfReserve(string reserve) => Rows().Find(DbQuery.EQ(nameof(Reserve), reserve))
            .Where(r => r.Reserve == reserve).OrderByDescending(r => r.Height == 0 ? long.MaxValue : r.Height).ThenByDescending(r => r.SentAt).ToList();

        /// <summary>Notes that <paramref name="hash"/> was sent through this node. Those of the reserve that no block took while it could are let go.</summary>
        internal static void Sent(string hash, string reserve, string recovery, long nonceBefore, long signedAt, long now, long deadBefore)
        {
            lock (_write)
            {
                foreach (var dead in OfReserve(reserve).Where(r => r.Height == 0 && r.SignedAt < deadBefore && r.Id != hash)) Rows().Delete(dead.Id);
                var row = Of(hash) ?? new RecoveryReceipt { Id = hash, Reserve = reserve, Recovery = recovery };
                if (row.SentAt > 0) return; // sent again
                (row.NonceBefore, row.SentAt, row.SignedAt) = (nonceBefore, now, signedAt);
                Rows().Upsert(row);
            }
        }

        /// <summary>Notes the block that carried it.</summary>
        internal static void InBlock(string hash, string reserve, string recovery, long height, string blockHash, long signedAt, bool ownReserve, long nonceAfter)
        {
            lock (_write)
            {
                var row = Of(hash) ?? new RecoveryReceipt { Id = hash };
                (row.Reserve, row.Recovery, row.Height, row.BlockHash, row.SignedAt, row.NonceAfter, row.HeldUpBy) = (reserve, recovery, height, blockHash, signedAt, nonceAfter, Holds.Nothing);
                Rows().Upsert(row);
                if (ownReserve) return;
                foreach (var old in OfReserve(reserve).Where(r => r.Height > 0).Skip(KeptOfOthers))
                {
                    RecoveryReceiptPart.Drop(old.Id, 0);
                    Rows().Delete(old.Id);
                }
            }
        }

        internal static void HeldUp(string hash, Holds by)
        {
            lock (_write)
            {
                if (Of(hash) is not { } row || row.HeldUpBy == by) return;
                row.HeldUpBy = by;
                Rows().Upsert(row);
            }
        }

        /// <summary>The blocks above <paramref name="height"/> are taken back: so is what was noted of them. One sent through this node is again not in a block.</summary>
        internal static void ForgetAbove(long height)
        {
            lock (_write)
            {
                RecoveryReceiptPart.Rows().DeleteMany(DbQuery.GT(nameof(Height), height));
                foreach (var row in Rows().Find(DbQuery.GT(nameof(Height), height)).ToList())
                {
                    if (row.SentAt == 0) { Rows().Delete(row.Id); continue; }
                    (row.Height, row.BlockHash, row.NonceAfter, row.HeldUpBy) = (0, "", 0, Holds.Nothing);
                    Rows().Upsert(row);
                }
                foreach (var sent in Rows().Find(DbQuery.EQ(nameof(Height), 0L)).ToList())
                {
                    sent.TakenBackTo = Math.Min(sent.TakenBackTo ?? height, height);
                    Rows().Upsert(sent);
                }
            }
        }
    }

    /// <summary>What one block moved of a recovery, from where it had come to (<see cref="From"/>) to where the block left it (<see cref="To"/>): a missing one shows.</summary>
    public class RecoveryReceiptPart
    {
        public const string CollectionName = "rsrv_recovery_receipt_parts";
        /// <summary>A document holds so many things at most: a recovery of one block has no limit of its own.</summary>
        internal const int ItemsADocument = 1_000;

        /// <summary>The receipt, the height and the number among its block's.</summary>
        [BsonId] public string Id { get; set; } = "";
        public long Height { get; set; }
        public string BlockHash { get => _blockHash; set => _blockHash = value ?? ""; }
        public string From { get => _from; set => _from = value ?? ""; }
        public string To { get => _to; set => _to = value ?? ""; }
        private string _blockHash = "", _from = "", _to = "";
        /// <summary>How many documents its block's part has, this one with them: a missing one shows.</summary>
        public int Documents { get; set; }
        public List<RecoveryItem> Items { get; set; } = new();

        internal static ILiteCollection<RecoveryReceiptPart> Rows(LiteDatabase? db = null) => (db ?? DbContext.DB_Reserve).GetCollection<RecoveryReceiptPart>(CollectionName);

        private static string Key(string receipt, long height, int number) => $"{receipt}|{ChangeOrder.Number(height)}|{number:D9}";
        private static BsonExpression FromHeight(string receipt, long height) => DbQuery.Between("$._id", Key(receipt, height, 0), Key(receipt, long.MaxValue, 999_999_999));

        /// <summary>All of a receipt's, in order, read one by one.</summary>
        internal static IEnumerable<RecoveryReceiptPart> Of(string receipt) => Rows().Query().Where(FromHeight(receipt, 0)).OrderBy(BsonExpression.Create("$._id")).ToEnumerable();

        internal static void Drop(string receipt, long fromHeight) => Rows().DeleteMany(FromHeight(receipt, fromHeight));

        /// <summary>Writes a block's part, in one write. What is kept of it and of the blocks after it, from before they are applied again, makes way.</summary>
        internal static void Keep(string receipt, long height, string blockHash, string from, string to, List<RecoveryItem> items)
        {
            Drop(receipt, height);
            Rows().InsertBulk(items.Chunk(ItemsADocument).DefaultIfEmpty(Array.Empty<RecoveryItem>()).Select((some, i) => new RecoveryReceiptPart
            {
                Id = Key(receipt, height, i), Height = height, BlockHash = blockHash, From = from, To = to, Documents = Math.Max(1, (items.Count + ItemsADocument - 1) / ItemsADocument), Items = some.ToList(),
            }));
        }
    }
}
