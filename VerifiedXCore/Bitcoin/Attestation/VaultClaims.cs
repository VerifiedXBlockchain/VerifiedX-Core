using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The holder limit's count kept in state, from <see cref="Globals.VaultFiguresHeight"/> (<see cref="VaultFigures"/>). A
    /// credit to an address a vault's ledger does not name counts the vault's holders: the addresses with a balance, and those
    /// at zero that an open withdrawal or bridge lock of the vault may still credit (<see cref="BtcVaultLedger.OpenClaimants"/>).
    /// That read loaded every open withdrawal and lock of the vault and one ledger entry per claimant, on every such credit, in
    /// validation: anyone with many locks open made every transfer to a new address slow on every node.
    ///
    /// Here each (vault, address) that holds an open claim keeps a count of its claims, moved where withdrawal rows and lock
    /// rows are written (each at one place); and each vault keeps how many of its claimants have a ledger entry at zero,
    /// moved with those counts and with the entries' balances. A claim is exactly what OpenClaimants reads: a withdrawal
    /// waiting, pinned or held, or settled with a share still owed back, that is no sweep or exit and names a requester; a lock
    /// neither unlocked nor blacklisted that names an owner. Its vault is the contract a reader finds for the row's UID.
    /// </summary>
    public static class VaultClaims
    {
        public const string CollectionName = "rsrv_vault_claims";

        public sealed class ClaimRow
        {
            [BsonId] public string Id { get; set; } = "";
            public string ContractUid { get; set; } = "";
            public string Address { get; set; } = "";
            /// <summary>Open claims of the address on the vault; for a vault's own row, its claimants with an entry at zero.</summary>
            public int Count { get; set; }
            public long LastModifiedHeight { get; set; }
        }

        private static ILiteCollection<ClaimRow> Rows() =>
            DbContext.DB_SmartContractStateTrei.GetCollection<ClaimRow>(CollectionName);

        /// <summary>The id of a vault's own row (its claimants at zero): no entry id starts with '#'.</summary>
        private static string ZeroId(string contractUid) => "#zero|" + VaultLedgerStore.EntryId(contractUid, "");

        private static bool Active => DbContext.DB_SmartContractStateTrei != null && VaultFigures.Built();

        /// <summary>Whether an open claim names <paramref name="address"/> on the vault (once built; false before).</summary>
        public static bool IsClaimant(string contractUid, string address) =>
            Rows().FindById(VaultLedgerStore.EntryId(contractUid, address))?.Count > 0;

        /// <summary>How many of the vault's claimants have a ledger entry at zero.</summary>
        public static int ClaimantsAtZero(string contractUid) => Rows().FindById(ZeroId(contractUid))?.Count ?? 0;

        /// <summary>Whether the counts are kept (from the height's block start on): the readers use them only then.</summary>
        public static bool Kept => Active;

        // ── What a row claims ─────────────────────────────────────────────────────────────────────────────

        private static string? VaultOf(string? uid) =>
            string.IsNullOrEmpty(uid) ? null : SmartContractStateTrei.GetSmartContractHeader(uid)?.SmartContractUID; // the document every reader reads for the UID (the oldest), without its ledger rows

        private static (string Uid, string Address)? ClaimOf(VaultWithdrawalRow? r)
        {
            if (r == null || r.IsSweep || r.IsBridgeExit || string.IsNullOrEmpty(r.Requester)) return null;
            var open = r.State == VaultWithdrawalState.Waiting || r.State == VaultWithdrawalState.Pinned || r.State == VaultWithdrawalState.Held
                || (r.State == VaultWithdrawalState.Settled && r.ShareReturnDueBitcoinHeight > 0 && r.ShareReturnSats > 0 && r.ShareReturnedAtVfxHeight == 0);
            return open && VaultOf(r.SmartContractUID) is { } uid ? (uid, r.Requester) : null;
        }

        private static (string Uid, string Address)? ClaimOf(VBTCBridgeLockState? l)
        {
            if (l == null || l.IsUnlocked || l.IsBlacklisted || string.IsNullOrEmpty(l.OwnerAddress)) return null;
            return VaultOf(l.SmartContractUID) is { } uid ? (uid, l.OwnerAddress) : null;
        }

        // ── Writes ────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Called by BtcAttestStore.SaveWithdrawal, the one place withdrawal rows are written.</summary>
        internal static void OnWithdrawalSaved(VaultWithdrawalRow? before, VaultWithdrawalRow after)
        {
            if (!Active) return;
            Move(ClaimOf(before), ClaimOf(after));
        }

        /// <summary>Called where a lock row is written (VBTCBridgeLockState).</summary>
        internal static void OnLockSaved(VBTCBridgeLockState? before, VBTCBridgeLockState after)
        {
            if (!Active) return;
            Move(ClaimOf(before), ClaimOf(after));
        }

        private static void Move((string Uid, string Address)? from, (string Uid, string Address)? to)
        {
            if (from == to) return;
            if (from is { } f) Add(f.Uid, f.Address, -1);
            if (to is { } t) Add(t.Uid, t.Address, +1);
        }

        private static void Add(string uid, string address, int delta)
        {
            var rows = Rows();
            var id = VaultLedgerStore.EntryId(uid, address);
            var row = rows.FindById(id) ?? new ClaimRow { Id = id, ContractUid = uid, Address = address };
            var wasClaimant = row.Count > 0;
            row.Count += delta;
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            rows.Upsert(row);
            if (wasClaimant == row.Count > 0) return;
            var entry = VaultLedgerStore.Entries().FindById(id);
            if (entry != null && entry.Balance == 0M) AddAtZero(uid, row.Count > 0 ? 1 : -1);
        }

        private static void AddAtZero(string uid, int delta)
        {
            var rows = Rows();
            var row = rows.FindById(ZeroId(uid)) ?? new ClaimRow { Id = ZeroId(uid), ContractUid = uid };
            row.Count += delta;
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            rows.Upsert(row);
        }

        /// <summary>
        /// A ledger entry was written: <paramref name="atZeroBefore"/> whether it existed at zero before, <paramref name="atZeroAfter"/>
        /// whether it is at zero now. A claimant's entry crossing zero moves the vault's count of claimants at zero.
        /// </summary>
        internal static void OnEntryWritten(string uid, string address, bool atZeroBefore, bool atZeroAfter)
        {
            if (atZeroBefore == atZeroAfter || !Active || !IsClaimant(uid, address)) return;
            AddAtZero(uid, atZeroAfter ? 1 : -1);
        }

        // ── Built once, at the height's block start ───────────────────────────────────────────────────────

        internal static void Build(LiteDatabase? attestDb)
        {
            var rows = Rows();
            rows.DeleteAll();
            var stamp = StateWriteContext.WriteHeight;
            var counts = new Dictionary<(string Uid, string Address), int>();
            void Count((string Uid, string Address)? claim)
            {
                if (claim is { } c) counts[c] = (counts.TryGetValue(c, out var n) ? n : 0) + 1;
            }
            foreach (var w in (attestDb ?? BtcAttestStore.Db).GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindAll())
                Count(ClaimOf(w));
            foreach (var l in VBTCBridgeLockState.GetCollection().Find(x => !x.IsUnlocked && !x.IsBlacklisted))
                Count(ClaimOf(l));
            var atZero = new Dictionary<string, int>(StringComparer.Ordinal);
            var entries = VaultLedgerStore.Entries();
            foreach (var ((uid, address), n) in counts)
            {
                var id = VaultLedgerStore.EntryId(uid, address);
                rows.Insert(new ClaimRow { Id = id, ContractUid = uid, Address = address, Count = n, LastModifiedHeight = stamp });
                if (entries.FindById(id) is { Balance: 0M })
                    atZero[uid] = (atZero.TryGetValue(uid, out var z) ? z : 0) + 1;
            }
            foreach (var (uid, n) in atZero)
                rows.Insert(new ClaimRow { Id = ZeroId(uid), ContractUid = uid, Count = n, LastModifiedHeight = stamp });
        }

        /// <summary>Whether a row was written by a block above <paramref name="vfxHeight"/> (BtcAttestStore.ChangedAbove).</summary>
        public static bool ChangedAbove(long vfxHeight) =>
            DbContext.DB_SmartContractStateTrei != null && Rows().Exists(x => x.LastModifiedHeight > vfxHeight);
    }
}
