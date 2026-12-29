using VerifiedXCore.Extensions;
using VerifiedXCore.Data;
using VerifiedXCore.Models.SmartContracts;

namespace VerifiedXCore.Models
{
    /// <summary>
    /// A contract's state without its ledger (<see cref="SmartContractStateTrei.GetSmartContractHeader"/>). Read-only: no
    /// write takes it.
    /// </summary>
    public sealed record SmartContractHeader(long Id, string SmartContractUID, string? ContractData, string? MinterAddress, string? OwnerAddress, string? NextOwner, bool IsLocked)
    {
        /// <summary>A throwaway state carrying only the UID and the code, for the checks that read just those two.</summary>
        internal SmartContractStateTrei CodeOnly() => new() { Id = Id, SmartContractUID = SmartContractUID, ContractData = ContractData };

        /// <summary>A throwaway state carrying all the header has, for a view that shows a contract without its ledger.</summary>
        internal SmartContractStateTrei WithoutLedger() => new()
        {
            Id = Id, SmartContractUID = SmartContractUID, ContractData = ContractData, MinterAddress = MinterAddress,
            OwnerAddress = OwnerAddress, NextOwner = NextOwner, IsLocked = IsLocked,
        };
    }

    /// <summary>
    /// What a list of contracts goes by to pick those it shows (<see cref="SmartContractStateTrei.GetSmartContractHolding"/>). TimesTakenBack and
    /// AppliedThrough: those of the state (StateData), as they were before it was read.
    /// </summary>
    internal sealed record SmartContractHolding(string SmartContractUID, string OwnerAddress, string? NextOwner, bool? IsToken, long LastModifiedHeight, long TimesTakenBack, long AppliedThrough);

    public class SmartContractStateTrei
    {
        public long Id { get; set; }
        public string SmartContractUID { get; set; }
        public string ContractData { get; set; }
        public string MinterAddress { get; set; }
        public string OwnerAddress { get; set; }
        public string? NextOwner { get; set; }
        public bool IsLocked { get; set; }
        public string? Locators { get; set; }
        public long Nonce { get; set; }
        public bool KeyRevealed { get; set; }
        public bool? IsToken { get; set; }
        public string? MD5List { get; set; }
        public bool? MinterManaged { get; set; }
        public decimal? PurchaseAmount { get; set; } //Royalty is included in this.
        public List<string>? PurchaseKeys { get; set; }
        /// <summary>
        /// The purchase key of the sale in progress, recorded by Sale_Start from Globals.SaleListingKeyHeight and
        /// cleared when the sale completes or is cancelled. Null outside a sale and for a sale started below the height.
        /// </summary>
        public string? SaleKey { get; set; }
        /// <summary>
        /// Buyers of sales that had no recorded key (started below Globals.SaleListingKeyHeight) and were cancelled at
        /// or above it. The contract is not listed for sale to them again. Null when there are none.
        /// </summary>
        public List<string>? CancelledSaleBuyers { get; set; }
        public TokenDetails? TokenDetails { get; set; }
        public List<SmartContractStateTreiTokenizationTX>? SCStateTreiTokenizationTXes { get; set; }

        /// <summary>
        /// True once this contract's ledger is kept as entries of its own (from Globals.VaultLedgerHeight;
        /// Bitcoin.Attestation.VaultLedgerStore): its rows are then no longer in this document.
        /// </summary>
        public bool? LedgerMoved { get; set; }
        /// <summary>Moved ledger: how many holders hold a balance (not zero).</summary>
        public int? LedgerHolders { get; set; }
        /// <summary>Moved ledger: the sum of the holders' balances below zero.</summary>
        public decimal? LedgerNegative { get; set; }
        /// <summary>
        /// Moved ledger: rows added in this apply and not yet saved. Written into the entries with the contract, in one
        /// write (VaultLedgerStore.InOneWrite); never stored in the document.
        /// </summary>
        [LiteDB.BsonIgnore]
        public List<SmartContractStateTreiTokenizationTX>? PendingLedgerRows { get; set; }

        /// <summary>
        /// Block height at which this record was last inserted/updated. Stamped automatically by
        /// the typed overloads in <see cref="Extensions.StateTreiStampExtensions"/> and used by
        /// StateSnapshotService to diff-copy only changed records into snapshot slots.
        /// Legacy records without the field deserialize as 0 (always older than any snapshot).
        /// </summary>
        public long LastModifiedHeight { get; set; }

        public static LiteDB.ILiteCollection<SmartContractStateTrei> GetSCST()
        {
            var scs = DbContext.DB_SmartContractStateTrei.GetCollection<SmartContractStateTrei>(DbContext.RSRV_SCSTATE_TREI);
            return scs;
        }

        public static SmartContractStateTrei? GetSmartContractState(string smartContractUID)
        {
            var scs = GetSCST();
            if (scs != null)
            {
                // The oldest document of a UID, as the scan before the UID index read it: through a non-unique index the
                // first match depends on the index's random levels, which differ between nodes (fourth review, round 8).
                var sc = scs.Find(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id).FirstOrDefault();
                if (sc != null)
                {
                    return sc;
                }
            }

            return null;
        }

        /// <summary>Called with the UID each time a header is read (tests count reads).</summary>
        internal static Action<string>? HeaderReadForTests;

        internal sealed record ProposalFields(string Uid, string Owner, string Minter, string? NextOwner, bool Locked,
            bool IsToken, bool KeyRevealed, bool Moved, int? Holders, string? SaleKey);

        /// <summary>The same oldest row as verification uses, without contract code, ledger or lists.</summary>
        internal static ProposalFields? ProposalReference(string uid)
        {
            HeaderReadForTests?.Invoke(uid);
            var f = GetSCST().Query().Where(x => x.SmartContractUID == uid).OrderBy(x => x.Id)
                .Select(x => new { x.SmartContractUID, x.OwnerAddress, x.MinterAddress, x.NextOwner, x.IsLocked,
                    x.IsToken, x.KeyRevealed, x.LedgerMoved, x.LedgerHolders, x.SaleKey }).FirstOrDefault();
            return f == null ? null : new(f.SmartContractUID, f.OwnerAddress, f.MinterAddress, f.NextOwner, f.IsLocked,
                f.IsToken == true, f.KeyRevealed, f.LedgerMoved == true, f.LedgerHolders, f.SaleKey);
        }

        /// <summary>
        /// The contract's header: who holds it, whether it is changing hands, its code; not its ledger. A vault's ledger
        /// is a list inside its state document, one row a holder, and <see cref="GetSmartContractState"/> builds every row
        /// whatever the caller reads, so a rule that needed only the owner or the stored spelling of the UID cost as much as
        /// the vault had holders. The same document is read (the oldest for the UID); only the fields below are built. The
        /// header cannot be written back, so it cannot stand in for the state and wipe a ledger.
        /// </summary>
        public static SmartContractHeader? GetSmartContractHeader(string smartContractUID)
        {
            HeaderReadForTests?.Invoke(smartContractUID);
            var scs = GetSCST();
            if (scs == null || smartContractUID == null) return null;
            var h = scs.Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id)
                .Select(x => new { x.Id, x.SmartContractUID, x.ContractData, x.MinterAddress, x.OwnerAddress, x.NextOwner, x.IsLocked })
                .FirstOrDefault();
            return h == null ? null : new SmartContractHeader(h.Id, h.SmartContractUID, h.ContractData, h.MinterAddress, h.OwnerAddress, h.NextOwner, h.IsLocked);
        }

        /// <summary>
        /// Who holds the contract, who gets it next, whether it is a token and when it was last changed, of the same document as <see cref="GetSmartContractHeader"/>: for
        /// who goes over any number of contracts to pick a few. The code can be most of a megabyte, and is not built here.
        /// </summary>
        internal static SmartContractHolding? GetSmartContractHolding(string smartContractUID)
        {
            var scs = GetSCST();
            if (scs == null || smartContractUID == null) return null;
            var takenBack = StateData.TimesTakenBack; // before the row is read, and in this order
            var applied = StateData.StateAppliedThrough;
            var h = scs.Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id)
                .Select(x => new { x.SmartContractUID, x.OwnerAddress, x.NextOwner, x.IsToken, x.LastModifiedHeight }).FirstOrDefault();
            return h == null ? null : new SmartContractHolding(h.SmartContractUID, h.OwnerAddress, h.NextOwner, h.IsToken, h.LastModifiedHeight, takenBack, applied);
        }

        /// <summary>
        /// The indexes (name and expression) contracts are read by in the order they were last changed (<see cref="ChangeOrder"/>): an
        /// owner's, a token owner's, a minter's, and those that keep a ledger in their document.
        /// </summary>
        internal const string OwnerIndexName = "OwnedByChange";
        internal static readonly string OwnerIndexExpression = ChangeOrder.IndexBy("$.OwnerAddress", "FORMAT($._id, 'D19')");
        internal const string OwnerIdIndexName = "OwnedById";
        internal static readonly string OwnerIdIndexExpression = ChangeOrder.IndexById("$.OwnerAddress", "FORMAT($._id, 'D19')");
        internal const string TokenOwnerIndexName = "TokenOwnedByChange";
        internal static readonly string TokenOwnerIndexExpression = ChangeOrder.IndexBy("$.TokenDetails.ContractOwner", "FORMAT($._id, 'D19')");
        internal const string MinterIndexName = "MintedByChange";
        internal static readonly string MinterIndexExpression = ChangeOrder.IndexBy("$.MinterAddress", "FORMAT($._id, 'D19')");
        internal const string LedgerIndexName = "LedgerByChange";
        internal const string LedgerIndexExpression = "IIF($.SCStateTreiTokenizationTXes = null, '', '" + WithLedger + "|' + " + ChangeOrder.HeightExpression + " + '|' + FORMAT($._id, 'D19'))";
        internal const string WithLedger = "L";

        /// <summary>
        /// The index (name and expression) of the contracts that keep a ledger in their document by the addresses its rows name. One with
        /// more rows than <see cref="MostRowsNamed"/> has the key <see cref="ManyRows"/> instead, which is no address: a write compares each
        /// of a contract's keys with every other. A text that is no address has no key, as in <see cref="ChangeOrder.IndexBy"/>. The database
        /// reads the text of each index again at every look-up of a contract, and this one is the longest: one condition, not one each for the
        /// characters and the length. (The last of it keeps out a text that ends in a line break, which $ alone lets pass.)
        /// </summary>
        internal const string NamedIndexName = "NamedInItsLedger";
        internal static readonly string NamedIndexExpression = $"ITEMS(IIF(COUNT($.SCStateTreiTokenizationTXes[*]) > {MostRowsNamed}, ['{ManyRows}'], ARRAY(FILTER("
            + "CONCAT($.SCStateTreiTokenizationTXes[*].FromAddress, $.SCStateTreiTokenizationTXes[*].ToAddress) => IS_MATCH(@, '^[0-9A-Za-z]{1,128}(?![^0-9A-Za-z])$')))))";
        internal const string ManyRows = "+";
        internal const int MostRowsNamed = 16;

        /// <summary>The id of the contract made last, 0 when there is none.</summary>
        internal static long LastId() => GetSCST()?.Query().OrderByDescending(x => x.Id).Select(x => new { x.Id }).FirstOrDefault()?.Id ?? 0;

        /// <summary>
        /// The headers of the contracts made after the one with <paramref name="id"/>, in the order they were made, read a few at a time as
        /// they are asked for: who stops early has read no more.
        /// </summary>
        public static IEnumerable<SmartContractHeader> HeadersAfter(long id)
        {
            for (var more = true; more && GetSCST() is { } scs;)
            {
                more = false;
                var from = id;
                foreach (var h in ChangeOrder.AFew(scs.Query().Where(x => x.Id > from).OrderBy(x => x.Id)
                    .Select(x => new { x.Id, x.SmartContractUID, x.ContractData, x.MinterAddress, x.OwnerAddress, x.NextOwner, x.IsLocked })))
                {
                    (id, more) = (h.Id, true);
                    yield return new SmartContractHeader(h.Id, h.SmartContractUID, h.ContractData, h.MinterAddress, h.OwnerAddress, h.NextOwner, h.IsLocked);
                }
            }
        }

        /// <summary>The headers of <paramref name="owner"/>'s contracts by <see cref="ChangeOrder.After"/>, null for a contract that is another's.</summary>
        internal static IEnumerable<(string Place, SmartContractHeader? Contract)> OwnedByChange(string owner, string place) =>
            ChangeOrder.After(GetSCST, OwnerIndexExpression, owner, place,
                    q => q.Select(x => new { x.Id, x.SmartContractUID, x.ContractData, x.MinterAddress, x.OwnerAddress, x.NextOwner, x.IsLocked, x.LastModifiedHeight }),
                    h => ChangeOrder.Key(h.OwnerAddress, h.LastModifiedHeight, ChangeOrder.Number(h.Id)))
                .Select(r => (r.Place, r.Row.OwnerAddress == owner
                    ? new SmartContractHeader(r.Row.Id, r.Row.SmartContractUID, r.Row.ContractData, r.Row.MinterAddress, r.Row.OwnerAddress, r.Row.NextOwner, r.Row.IsLocked) : null));

        /// <summary>
        /// The contracts, whole and in the order they were made, that a query of the store for <c>OwnerAddress == owner</c> gives, for an
        /// address, read without the others. The store takes texts for equal that differ in letter case or in characters that are not seen,
        /// and what a block does to state goes by its answer, so they are compared here as it compares them, also those the index has no
        /// order for (<see cref="ChangeOrder.OfNoAddress"/>).
        /// </summary>
        internal static List<SmartContractStateTrei> OwnedInTheStoresEyes(string owner) => InTheStoresEyes(OwnerIndexExpression, owner, s => s.OwnerAddress);

        /// <summary>As <see cref="OwnedInTheStoresEyes"/>, for <c>TokenDetails.ContractOwner == owner</c>.</summary>
        internal static List<SmartContractStateTrei> TokensOwnedInTheStoresEyes(string owner) => InTheStoresEyes(TokenOwnerIndexExpression, owner, s => s.TokenDetails?.ContractOwner);

        /// <summary>
        /// The contracts a wallet restores for an address, whole and in the order they were made: as <see cref="OwnedInTheStoresEyes"/>, for
        /// <c>OwnerAddress == address || (MinterAddress == address &amp;&amp; MinterManaged == true)</c>.
        /// </summary>
        internal static List<SmartContractStateTrei> OwnedOrManagedInTheStoresEyes(string address) =>
            OwnedInTheStoresEyes(address).Concat(InTheStoresEyes(MinterIndexExpression, address, s => s.MinterAddress).Where(s => s.MinterManaged == true))
                .DistinctBy(s => s.Id).OrderBy(s => s.Id).ToList();

        /// <summary>
        /// Whether <see cref="OwnedOrManagedInTheStoresEyes"/> gives any: read up to the first, without code or ledger, for who asks it of one address
        /// after another.
        /// </summary>
        internal static bool OwnsOrManagesInTheStoresEyes(string address)
        {
            bool Same(string? text) => text != null && ChangeOrder.Compare(text, address) == 0;
            return Any(OwnerIndexExpression, c => Same(c.OwnerAddress)) || Any(MinterIndexExpression, c => c.MinterManaged == true && Same(c.MinterAddress));

            bool Any(string index, Func<(string? OwnerAddress, string? MinterAddress, bool? MinterManaged), bool> its) =>
                new[] { VerifiedXCore.Data.DbQuery.Between(index, ChangeOrder.Start(address), ChangeOrder.End(address)), VerifiedXCore.Data.DbQuery.EQ(index, "") }
                    .Any(which => GetSCST().Query().Where(which).Select(x => new { x.OwnerAddress, x.MinterAddress, x.MinterManaged }).ToEnumerable()
                        .Any(x => its((x.OwnerAddress, x.MinterAddress, x.MinterManaged))));
        }

        private static List<SmartContractStateTrei> InTheStoresEyes(string index, string owner, Func<SmartContractStateTrei, string?> ownerOf) =>
            ChangeOrder.All(GetSCST(), index, owner).Concat(ChangeOrder.OfNoAddress(GetSCST(), index))
                .Where(s => ownerOf(s) is { } text && ChangeOrder.Compare(text, owner) == 0).OrderBy(s => s.Id).ToList();

        /// <summary>The contracts that keep a ledger in their document, with it, by <see cref="ChangeOrder.After"/>.</summary>
        internal static IEnumerable<(string Place, SmartContractStateTrei Contract)> WithLedgerByChange(string place) =>
            ChangeOrder.After(GetSCST, LedgerIndexExpression, WithLedger, place, q => q, s => ChangeOrder.Key(WithLedger, s.LastModifiedHeight, ChangeOrder.Number(s.Id)));

        /// <summary>
        /// How many purchase keys the contract keeps (0 when there is no contract), read from the same document as
        /// <see cref="GetSmartContractHeader"/> without building its ledger.
        /// </summary>
        public static int GetPurchaseKeyCount(string smartContractUID)
        {
            var scs = GetSCST();
            if (scs == null || smartContractUID == null) return 0;
            var row = scs.Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id)
                .Select(x => new { x.PurchaseKeys }).FirstOrDefault();
            return row?.PurchaseKeys?.Count ?? 0;
        }

        /// <summary>Only the token rules of the oldest contract, without its code or ledger.</summary>
        internal static TokenDetails? ProposalToken(string smartContractUID)
        {
            var scs = GetSCST();
            if (scs == null || smartContractUID == null) return null;
            var row = scs.Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id)
                .Select(x => new { x.TokenDetails }).FirstOrDefault();
            return row?.TokenDetails;
        }

        /// <summary>Whom a contract is being sold to (null when no sale is in progress) and the purchase key of that sale, read without its ledger; null when there is no contract.</summary>
        internal static (string? Buyer, string? Key)? GetSale(string smartContractUID)
        {
            var scs = GetSCST();
            if (scs == null || smartContractUID == null) return null;
            var row = scs.Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id)
                .Select(x => new { x.IsLocked, x.NextOwner, x.SaleKey }).FirstOrDefault();
            if (row == null) return null;
            return row.IsLocked ? (row.NextOwner, row.SaleKey) : (null, null);
        }

        /// <summary>Where the contract's files are and their checksums (nulls when there is no contract), read without its ledger.</summary>
        public static (string? Locators, string? MD5List) GetAssetSources(string smartContractUID)
        {
            var scs = GetSCST();
            if (scs == null || smartContractUID == null) return default;
            var row = scs.Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id)
                .Select(x => new { x.Locators, x.MD5List }).FirstOrDefault();
            return (row?.Locators, row?.MD5List);
        }

        /// <summary>The token a contract keeps (null when it keeps none, or there is no contract), read from the same document without its ledger.</summary>
        public static TokenDetails? GetTokenDetails(string smartContractUID)
        {
            var scs = GetSCST();
            if (scs == null || smartContractUID == null) return null;
            return scs.Query().Where(x => x.SmartContractUID == smartContractUID).OrderBy(x => x.Id)
                .Select(x => new { x.TokenDetails }).FirstOrDefault()?.TokenDetails;
        }

        /// <summary>The address's contracts in the order they were made, null when it has none: found by its index, and read by <see cref="OneByOne"/>.</summary>
        public static IEnumerable<SmartContractStateTrei>? GetSmartContractsOwnedByAddress(string address)
        {
            var owned = OwnedBy(address);
            return owned.Count > 0 ? OneByOne(owned).Where(contract => contract.OwnerAddress == address) : null; // not one that has changed hands since
        }

        /// <summary>Read at most one page of the owner's contracts. The ordered index supplies only ids ahead of those reads.</summary>
        internal static IEnumerable<SmartContractStateTrei> GetSmartContractsOwnedByAddress(string address, long after, out long? next)
        {
            // Resume in id order even when an earlier row has changed more recently.
            var from = after > 0 ? ChangeOrder.Start(address) + ChangeOrder.Number(after) : "";
            var ids = ChangeOrder.After(GetSCST, OwnerIdIndexExpression, address, from,
                    q => q.Select(x => new { x.Id, x.OwnerAddress }), c => ChangeOrder.Start(c.OwnerAddress) + ChangeOrder.Number(c.Id))
                .Where(c => c.Row.OwnerAddress == address && c.Row.Id > after)
                .Select(c => c.Row.Id).Take(WalletRecordPage.Size + 1).ToList();
            next = null;
            if (ids.Count > WalletRecordPage.Size)
            {
                ids.RemoveAt(WalletRecordPage.Size);
                next = ids[^1];
            }
            return OneByOne(ids).Where(contract => contract.OwnerAddress == address);
        }

        /// <summary>
        /// The address's contracts and those whose ledger names it, in the order they were made: an answer that ends before the last goes on
        /// in a later one, with the id of the contract it got to as <paramref name="after"/>. Only the ids are found ahead. Each contract is read
        /// when it is asked for, and those up to <paramref name="after"/> not again. Null for one that turns out to be neither, so that the
        /// caller can end its answer there too.
        /// </summary>
        public static IEnumerable<(long Id, SmartContractStateTrei? Contract)> GetvBTCSmartContracts(string address, long after = 0) =>
            OwnedBy(address).Concat(MayNameInDocument(address)).Concat(MovedNaming(address)).Distinct().Where(id => id > after).OrderBy(id => id).ToList()
                .Select(id => (id, GetSCST()?.FindById(id) is { } c && (c.OwnerAddress == address || VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Names(c, address)) ? c : null));

        /// <summary>The ids of the contracts <paramref name="address"/> owns.</summary>
        private static List<long> OwnedBy(string address) => OwnedIds(address).Distinct().OrderBy(id => id).ToList();

        private static IEnumerable<long> OwnedIds(string address) =>
            ChangeOrder.After(GetSCST, OwnerIndexExpression, address, "", q => q.Select(x => new { x.Id, x.OwnerAddress, x.LastModifiedHeight }),
                    c => ChangeOrder.Key(c.OwnerAddress, c.LastModifiedHeight, ChangeOrder.Number(c.Id)))
                .Where(c => c.Row.OwnerAddress == address).Select(c => c.Row.Id);

        /// <summary>
        /// The ids of the contracts whose ledger names <paramref name="address"/>, found by the index of the holders, and, until all ledgers have
        /// moved to the holders' entries, by that of the addresses in the ledgers kept in documents (<see cref="NamedIndexExpression"/>: of
        /// those, the ones with many rows are gone over). Those move one after another: the documents are read first, so one that moves
        /// meanwhile is found in the entries. No query is open while another is asked: each request had two then, and the store has a limited
        /// number.
        /// </summary>
        internal static List<long> WithLedgerNaming(string address) =>
            OneByOne(MayNameInDocument(address)).Where(c => VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Names(c, address)).Select(c => c.Id)
                .Concat(MovedNaming(address)).Distinct().OrderBy(id => id).ToList();

        /// <summary>The ids of the contracts that may name <paramref name="address"/> in the ledger of their document: by the index, and those with many rows.</summary>
        private static List<long> MayNameInDocument(string address) =>
            VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.MovedInThisState() ? new() : new[] { address, ManyRows }
                .SelectMany(key => GetSCST()?.Query().Where(VerifiedXCore.Data.DbQuery.AnyEQ(NamedIndexExpression, key)).Select(x => new { x.Id }).ToList() ?? new())
                .Select(x => x.Id).Distinct().ToList();

        /// <summary>The ids of the contracts whose moved ledger names <paramref name="address"/>: of a UID's documents the oldest, as <see cref="GetSmartContractHeader"/>.</summary>
        private static IEnumerable<long> MovedNaming(string address) =>
            VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.MovedLedgersNaming(address, "").Where(c => c.ContractUid != null)
                .Select(c => GetSCST()?.Query().Where(x => x.SmartContractUID == c.ContractUid).OrderBy(x => x.Id).Select(x => new { x.Id }).FirstOrDefault()?.Id ?? 0)
                .Where(id => id > 0);

        /// <summary>
        /// The contracts with these ids, each read as it is asked for. For who reads their code, or waits, between them: a query of the
        /// state left open meanwhile holds up a block that waits for all of them (DbContext.CheckPoint), and a store has a limited number.
        /// </summary>
        internal static IEnumerable<SmartContractStateTrei> OneByOne(IEnumerable<long> ids) =>
            ids.Select(id => GetSCST()?.FindById(id)).Where(contract => contract != null).Select(contract => contract!);

        /// <summary>Every contract, by <see cref="OneByOne"/>.</summary>
        internal static IEnumerable<SmartContractStateTrei> All() =>
            OneByOne(GetSCST()?.Query().Select(x => new { x.Id }).ToEnumerable().Select(x => x.Id).ToList() ?? new List<long>());

        public static void SaveSmartContract(SmartContractStateTrei scMain)
        {

            var scs = GetSCST();

            var exist = scs.FindOne(x => x.SmartContractUID == scMain.SmartContractUID);

            if(exist == null)
            {
                var savesLedger = scMain.PendingLedgerRows is { Count: > 0 };
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.InOneWrite(scMain, () =>
                {
                    var inserted = scs.InsertSafe(scMain);
                    if (savesLedger && (inserted == null || inserted.IsNull))
                        throw new InvalidOperationException($"Contract {scMain.SmartContractUID} was not written with its ledger.");
                });
            }
        }
        public static void UpdateSmartContract(SmartContractStateTrei scMain)
        {
            var scs = GetSCST();
            if (scMain == null)
            {
                scs.UpdateSafe(scMain);
                return;
            }

            // A moved ledger's unsaved rows are written with the contract, in one write; a write that fails is thrown.
            var savesLedger = scMain.PendingLedgerRows is { Count: > 0 };
            VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.InOneWrite(scMain, () =>
            {
                // A vault the chain watches: its ledger is kept within what one document holds, and a write that fails is
                // thrown, never dropped; a dropped ledger write left a withdrawal paid with no debit (fourth review, round 5).
                if (savesLedger || VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(scMain.SmartContractUID))
                {
                    VerifiedXCore.Bitcoin.Attestation.BtcVaultLedger.CompactWatched(scMain);
                    if (!scs.UpdateOrThrow(scMain))
                        throw new InvalidOperationException($"Vault {scMain.SmartContractUID}'s state is not in the state trie; it was not written.");
                    return;
                }

                scs.UpdateSafe(scMain);
            });
        }

        public static void DeleteSmartContract(SmartContractStateTrei scMain)
        {
            var scs = GetSCST();

            scs.DeleteManySafe(x => x.SmartContractUID == scMain.SmartContractUID);
            if (scMain.LedgerMoved == true)
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.ClearEntriesOf(scMain.SmartContractUID);

            // Snapshot diff queries can't see deletions — record a tombstone so
            // StateSnapshotService propagates the delete into snapshot slots.
            StateTombstone.Record(StateTombstone.COLL_SCSTATE, scMain.SmartContractUID);
            // The checkpoint commitment's set hash takes the removal in at the next checkpoint.
            VerifiedXCore.Services.CheckpointAccumulator.NoteRemoved("scstate", scMain.SmartContractUID);
        }
    }
}
