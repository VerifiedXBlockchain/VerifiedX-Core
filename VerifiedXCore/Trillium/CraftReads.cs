using System;
using System.Collections.Concurrent;
using System.Threading;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// What a producer reads of contract code while it makes one block, kept from its pass over the pool to its choice of the block's
    /// transactions and its own check of the block (BlockchainData.CraftBlock_V5). Each of the three judges the same transactions as of the
    /// same block, so each read the same code to the same answer, and a block that takes every other node one reading of its code took its
    /// producer three. What is taken from here counts as the read did, so each of them sums the block as it would have.
    ///
    /// Open only on the flow that makes the block: a block that arrives is judged without it. Kept by the code, the block's time and
    /// height and the chain height code is handed, and only where text counts (Globals.ContractTextReadCountHeight), from which on the
    /// pass over the pool counts and refuses as the block's judgement does.
    /// </summary>
    internal sealed class CraftReads : IDisposable
    {
        /// <summary>What a judged read of a stored body gave: the contract, or why it failed other than by a limit; what it counted; and whether the code was handed the chain height.</summary>
        internal sealed record StoredRead(SmartContractMain? Read, string? Why, ContractReadUnits Units, bool HeightHanded);

        private static readonly AsyncLocal<CraftReads?> Current = new();

        private readonly ConcurrentDictionary<string, StoredRead> _stored = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, long> _allowed = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ContractReadWork.CarriedRead> _carried = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, string> _faultyPacked = new(StringComparer.Ordinal);

        private volatile bool _disposed;

        private CraftReads() { }

        /// <summary>The reads of the block being made on this flow; none for work begun in it that outlives it.</summary>
        private static CraftReads? Live => Current.Value is { _disposed: false } reads ? reads : null;

        /// <summary>Keeps what is read of contract code on this flow until disposed.</summary>
        public static CraftReads Open() => Current.Value = new CraftReads();

        /// <summary>The key of <paramref name="text"/> as it is read on this flow for the block at <paramref name="height"/>; null where nothing is kept.</summary>
        internal static string? KeyOf(string? text, long height) =>
            Live == null || string.IsNullOrEmpty(text) || !ContractClock.IsSet || height < Globals.ContractTextReadCountHeight ? null
                : $"{LedgerIntegrityRules.BodyDigest(text)}|{ContractClock.BlockTime}|{ContractClock.HeightNow()}|{height}";

        /// <summary>What a read of the stored body with this key gave before; null for none.</summary>
        internal static StoredRead? Stored(string? key) => key != null && Live is { } reads && reads._stored.TryGetValue(key, out var read) ? read : null;

        internal static void Keep(string? key, StoredRead read) { if (key != null && Live is { } reads) reads._stored[key] = read; }

        /// <summary>The units the bodies counted that the transaction data with this key carries, once the contract-body rule has allowed them; null before.</summary>
        internal static long? Allowed(string? key) => key != null && Live is { } reads && reads._allowed.TryGetValue(key, out var units) ? units : null;

        internal static void KeepAllowed(string? key, long units) { if (key != null && Live is { } reads) reads._allowed[key] = units; }

        /// <summary>As <see cref="ContractReadWork.Carried"/>, from an earlier pass.</summary>
        internal static ContractReadWork.CarriedRead? Carried(string digest) => Live is { } reads && reads._carried.TryGetValue(digest, out var read) ? read : null;

        internal static void KeepCarried(string digest, ContractReadWork.CarriedRead read) { if (Live is { } reads) reads._carried[digest] = read; }

        /// <summary>As <see cref="ContractReadWork.FaultOfPacked"/>, from an earlier pass.</summary>
        internal static string? FaultOfPacked(string body) =>
            Live is { _faultyPacked.IsEmpty: false } reads && reads._faultyPacked.TryGetValue(LedgerIntegrityRules.BodyDigest(body), out var fault) ? fault : null;

        internal static void KeepFaultyPacked(string body, string fault) { if (Live is { } reads) reads._faultyPacked[LedgerIntegrityRules.BodyDigest(body)] = fault; }

        public void Dispose()
        {
            _disposed = true;
            if (ReferenceEquals(Current.Value, this)) Current.Value = null;
        }
    }
}
