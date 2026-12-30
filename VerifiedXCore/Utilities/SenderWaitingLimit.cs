using System.Collections.Concurrent;
using System.Text;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Utilities
{
    /// <summary>Room in this node's pool. A proposal and a block do not ask this question.</summary>
    internal static class SenderWaitingLimit
    {
        internal const int Places = 150;
        internal const int VotePlaces = 50;
        // Even a full vault creation using three UTF-8 bytes per character fits by itself.
        internal const int MaximumBytes = 3 * Globals.MaxVbtcVaultTxSizeBytes;

        private enum Kind { Separate, Ordinary, Vote }

        private static Kind Room(Transaction tx) => tx.TransactionType switch
        {
            TransactionType.VOTE or TransactionType.VOTE_TOPIC or TransactionType.VBTC_V2_WITHDRAWAL_VOTE => Kind.Vote,
            TransactionType.VFX_UNSHIELD or TransactionType.VFX_PRIVATE_TRANSFER
                or TransactionType.VBTC_V2_UNSHIELD or TransactionType.VBTC_V2_PRIVATE_TRANSFER
                or TransactionType.VBTC_V2_VALIDATOR_REGISTER or TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT
                or TransactionType.VBTC_V2_VALIDATOR_EXIT or TransactionType.VALIDATOR_EVIDENCE => Kind.Separate,
            _ when BtcAttestTx.IsAttestationType(tx.TransactionType) || MempoolSizeUtility.IsCasterBridgeTransaction(tx) => Kind.Separate,
            _ => Kind.Ordinary,
        };

        // Only a row's size is kept. The sender's membership comes from the store on every pass,
        // including after a block, expiry, restore or restart. A new copy has its own row id.
        private static readonly ConcurrentDictionary<string, (ObjectId Id, int Bytes)> Sizes = new(StringComparer.Ordinal);
        internal static int Measure(Transaction tx)
        {
            // LiteDB reads empty text as null. Charge the stored form even before insertion,
            // without changing the transaction the caller will verify or send.
            var carried = TransactionValidatorService.AsCarriedInABlock(tx);
            if (carried.DataLength == 0) carried.Data = null;
            if (carried.ToAddress == "") carried.ToAddress = null!;
            if (carried.Signature == "") carried.Signature = null!;
            return Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(carried));
        }

        internal static void Remember(Transaction tx)
        {
            if (!string.IsNullOrEmpty(tx.Hash) && tx.Id != null && Room(tx) == Kind.Ordinary)
                Sizes[tx.Hash] = (tx.Id, Measure(tx));
        }

        internal static void Forget(string hash) => Sizes.TryRemove(hash, out _);

        internal static void KeepOnly(ICollection<string> live)
        {
            foreach (var hash in Sizes.Keys)
                if (!live.Contains(hash)) Forget(hash);
        }

        private static long _wholeReads;
        internal static long WholeReadsForTests => Interlocked.Read(ref _wholeReads);

        private static int WaitingBytes(ILiteCollection<Transaction> pool, Transaction row)
        {
            if (row.Hash != null && Sizes.TryGetValue(row.Hash, out var held) && held.Id.Equals(row.Id))
                return held.Bytes;

            Interlocked.Increment(ref _wholeReads);
            if (pool.FindById(row.Id) is not { } stored) return 0;
            var bytes = Measure(stored);
            if (!string.IsNullOrEmpty(stored.Hash)) Sizes[stored.Hash] = (stored.Id, bytes);
            return bytes;
        }

        /// <summary>For grouped plain transfers, entering includes tx and omits copies already in the pool.</summary>
        internal static string? Refusal(Transaction tx, ILiteCollection<Transaction> pool, IReadOnlyList<Transaction>? entering = null)
        {
            if (string.IsNullOrEmpty(tx.FromAddress) || pool == null) return null;
            var kind = Room(tx);
            // What saves a reserve is not kept out by what whoever has its key sends. One Recover() of it waits, and one CallBack() of each payment on its way.
            if (kind == Kind.Separate || SameBlockDebitGuard.IsReserveRecover(tx) || MempoolSizeUtility.ReserveCallOf(tx) == "CallBack()") return null;

            var places = kind == Kind.Vote ? VotePlaces : Places;
            var left = places - (entering?.Count ?? 1);
            var waiting = new List<Transaction>();
            if (left >= 0)
            {
                foreach (var row in TransactionData.WaitingFields(pool, x => x.FromAddress == tx.FromAddress))
                {
                    // The database's string index also finds addresses differing only in case.
                    if (row.FromAddress != tx.FromAddress || Room(row) != kind) continue;
                    if (--left < 0) break;
                    if (kind == Kind.Ordinary) waiting.Add(row);
                }
            }

            // Close the sender query before reading any missing size or the record of a held request.
            if (left < 0)
                return SignedRequestCarry.HoldsRequest(tx) ? null :
                    $"This address would have more than {places} {(kind == Kind.Vote ? "votes" : "transactions")} waiting to be mined. Send more once they are in a block.";
            if (kind == Kind.Vote) return null;

            long bytes = entering == null ? Measure(tx) : entering.Sum(t => (long)Measure(t));
            foreach (var row in waiting)
            {
                if (bytes > MaximumBytes) break;
                bytes += WaitingBytes(pool, row);
            }
            return bytes <= MaximumBytes || SignedRequestCarry.HoldsRequest(tx) ? null :
                $"This address would have more than {MaximumBytes} bytes waiting to be mined. Send more once they are in a block.";
        }
    }
}
