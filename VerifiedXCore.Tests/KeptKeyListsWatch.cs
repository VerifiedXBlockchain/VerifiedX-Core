using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// While it is held, the lists that an operation keeps of its vaults' keys are compared with a fresh reading right after the rows of a
    /// vault's keys are written, in the writer's own transaction, whatever wrote them. A list is kept however few keys the vault has. Two of
    /// three writes are compared, so that a list also follows several writes at once.
    /// </summary>
    internal sealed class KeptKeyListsWatch : IDisposable
    {
        private readonly long _followed = BtcAttestStore.KeyListsFollowedForTests;
        private int _writes;
        private string? _different;
        /// <summary>The writes compared, inside an operation, and how many of those lists had a row.</summary>
        public int Compared { get; private set; }
        public int WithKeys { get; private set; }
        /// <summary>How often a list that was kept has been given.</summary>
        public long Followed => BtcAttestStore.KeyListsFollowedForTests - _followed;

        public KeptKeyListsWatch()
        {
            BtcAttestStore.LeastKeptKeysForTests = 1;
            BtcAttestStore.VaultMarkedForTests = Compare;
        }

        private void Compare(LiteDatabase db, string vault)
        {
            if (VaultFigureReads.KeyLists == null || ++_writes % 3 == 0) return;
            var kept = Text(BtcAttestStore.CoinsByKey(vault, db));
            var fresh = Text(BtcAttestStore.ReadCoinsByKey(vault, db));
            Compared++;
            if (fresh != "") WithKeys++;
            if (kept != fresh) _different ??= $"write {_writes} of {vault}\nkept:\n{kept}\nin the store:\n{fresh}\n{Environment.StackTrace}";
        }

        /// <summary>Everything a row says.</summary>
        public static string Text(IEnumerable<BtcAttestStore.KeyCoinRow> rows) => string.Join("\n", rows.Select(r => string.Join(" ", r.ScriptHex, r.Vault, r.Generation, r.Sibling,
            r.Retired, r.Stranded, r.Due, r.FreeCount, r.FreeSats, r.HeldCount, r.FreeMark, r.NamedMark, r.EarlyMark, r.Id, r.KeyLookup, r.SweepOrder)));

        public void Check() => Assert.True(_different == null, _different);

        public void Dispose()
        {
            BtcAttestStore.VaultMarkedForTests = null;
            BtcAttestStore.LeastKeptKeysForTests = null;
        }
    }
}
