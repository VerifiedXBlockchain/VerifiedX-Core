using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Payment attribution, from the VREE height (<see cref="BtcAttestRules.PaysByDestination"/>). A withdrawal or exit part
    /// was paid only as the exact Bitcoin transaction state had fixed for it. After a deep VFX rewind the chain the node is
    /// on has not seen the request, so the transaction its signers already signed (T) is unknown to it; the request mined
    /// again is fixed on whatever coins are free then (T'). When T confirmed it was a foreign spend: the request was voided
    /// and refunded, or left stuck, and the vault had paid for nothing recorded.
    ///
    /// Only the vault's key can spend its coins, so a transaction that spends them and pays an open withdrawal's or exit
    /// part's destination the amount it owes, less the fee the transaction itself paid, was signed by the vault's
    /// threshold for that payment. It settles the payment, as the fixed transaction would have: the coin's holder first,
    /// otherwise the oldest open one on the vault; one transaction pays one. Its transaction goes on the row as a pin and
    /// the coins it spent are written as held by the row, so a Bitcoin rewind that drops its block reopens the payment the
    /// way it reopens any other. A payment nothing was open for is kept (<see cref="VaultPaymentRow"/>) and claimed by the
    /// request or exit part applied later for that destination and amount, instead of fixing a second transaction.
    /// </summary>
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// The output of a transaction that pays this row, or null. The script is the row's destination; the amount is the
        /// row's less the fee the transaction paid, read from the transaction (every input of a vault-key transaction is a
        /// recorded vault coin), allowing the dust top-up the builder takes out of the payout, and never above the amount.
        /// Every attribution of a payment to a row asks here, and an output to the row's own vault is never its payment
        /// (<see cref="PaysOwnVault"/>). <paramref name="atLeastItsOwn"/> false: a payout below the row's own transactions'
        /// (<see cref="PaysAtLeastItsOwn"/>) is its payment too, for a payment whose fee is judged by what the requester signed; an
        /// exit part's is still at least its share of the holder's least payout.
        /// </summary>
        /// <remarks>
        /// Every output looked at pays the row's destination, so whether it pays the row's own vault is the same for all of them:
        /// checked after the amount, looking up just that destination unless the report or caller has the scripts in
        /// <paramref name="ownScripts"/>. Before, every key row of the vault was read again for each such output.
        /// </remarks>
        internal static BtcTxOutput? PaidOutput(VaultWithdrawalRow row, IReadOnlyList<BtcTxOutput>? outputs, long inputSats, long vfxHeight, LiteDatabase? db,
            HashSet<string>? ownScripts = null, bool atLeastItsOwn = true)
        {
            if (outputs == null || outputs.Count == 0 || row.IsSweep || string.IsNullOrEmpty(row.DestinationScriptHex)) return null;
            if (!PaymentIndexOffForTests) return PaymentOutputs.Of(outputs, inputSats).Paid(row, outputs, vfxHeight, db, ownScripts, atLeastItsOwn);
            var feeSats = inputSats - outputs.Sum(o => o.Sats);
            if (feeSats < 0) return null; // not every input is a coin this layer knows: the fee cannot be read
            bool? toOwnVault = null;
            foreach (var output in outputs)
            {
                OutputsLookedAtForTests++;
                if (!string.Equals(output.ScriptHex, row.DestinationScriptHex, StringComparison.OrdinalIgnoreCase) || output.Sats < BtcCanonicalWithdrawal.DustSats) continue;
                var amount = output.Sats + feeSats;
                if (amount > OwedSats(row) || amount < PayableSats(row) - BtcCanonicalWithdrawal.DustSats) continue; // first: it reads nothing
                if (toOwnVault ??= PaysOwnVault(row, output.ScriptHex, vfxHeight, db, ownScripts)) continue;
                if (atLeastItsOwn ? PaysAtLeastItsOwn(row, output.Sats, vfxHeight) : output.Sats >= row.MinPayoutShareSats) return output;
            }
            return null;
        }

        /// <summary>Tests only: payments are matched output by output, as before they were worked out once (<see cref="PaymentOutputs"/>).</summary>
        internal static bool PaymentIndexOffForTests;
        [ThreadStatic] internal static Action<int>? ReportHoldsForTests;
        /// <summary>Tests only: outputs looked at to match payments to rows, on this thread.</summary>
        [ThreadStatic] internal static long OutputsLookedAtForTests;

        /// <summary>
        /// What a Bitcoin transaction's outputs say for matching it to rows, worked out once for the transaction: the fee it paid
        /// (its inputs less its outputs), and for each destination it pays at least dust, those outputs by value. Matched output by
        /// output, every waiting request walked every output of every kept payment of its vault at every retry, and every coin a
        /// payment spent walked them again for each open row it could pay. A row's payment is the first output, in the
        /// transaction's order, to its destination whose amount (with the fee) lies between what the row is owed and what it is
        /// paid less dust and that pays at least its own transactions (<see cref="PaidOutput"/>): the outputs to that destination
        /// in that range are the same, so the first of them is too. The outputs and what the inputs held never change; what is
        /// kept of the vault's own scripts (<see cref="LeftTheVault"/>) is kept with the set it was worked out from.
        /// </summary>
        internal sealed class PaymentOutputs
        {
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<BtcTxOutput>, PaymentOutputs> _ofOutputs = new();
            private long _inputSats;
            private long _outputSats;
            private long _fee;
            private Dictionary<string, (long Sats, int Index)[]> _byDestination = new(StringComparer.OrdinalIgnoreCase);
            private sealed record LeftOf(HashSet<string> Scripts, long Sats);
            private volatile LeftOf? _leftTheVault; // one reference, written whole

            /// <summary>The outputs' figures, kept with the outputs (a report's spends of one transaction share them, as kept payments do their row).</summary>
            public static PaymentOutputs Of(IReadOnlyList<BtcTxOutput> outputs, long inputSats)
            {
                if (_ofOutputs.TryGetValue(outputs, out var known))
                {
                    if (known._inputSats == inputSats) return known;
                    // The same outputs with what other inputs held: only the fee differs.
                    var again = new PaymentOutputs { _inputSats = inputSats, _outputSats = known._outputSats, _fee = inputSats - known._outputSats, _byDestination = known._byDestination };
                    _ofOutputs.AddOrUpdate(outputs, again);
                    return again;
                }
                var made = new PaymentOutputs { _inputSats = inputSats, _outputSats = outputs.Sum(o => o.Sats) };
                made._fee = inputSats - made._outputSats;
                var byDestination = new Dictionary<string, List<(long Sats, int Index)>>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < outputs.Count; i++)
                {
                    var output = outputs[i];
                    if (output.ScriptHex == null || output.Sats < BtcCanonicalWithdrawal.DustSats) continue; // never a payment (CouldPay)
                    if (!byDestination.TryGetValue(output.ScriptHex, out var list)) byDestination[output.ScriptHex] = list = new List<(long, int)>();
                    list.Add((output.Sats, i));
                }
                made._byDestination = byDestination.ToDictionary(e => e.Key, e => e.Value.OrderBy(o => o.Sats).ThenBy(o => o.Index).ToArray(), StringComparer.OrdinalIgnoreCase);
                _ofOutputs.AddOrUpdate(outputs, made);
                return made;
            }

            /// <summary><see cref="CouldPay"/>: an output pays the row's destination at least dust.</summary>
            public bool CouldPay(VaultWithdrawalRow row) => !string.IsNullOrEmpty(row.DestinationScriptHex) && _byDestination.ContainsKey(row.DestinationScriptHex);

            /// <summary>What it pays <paramref name="destination"/> in outputs of at least dust, each with the fee (none when the fee cannot be read), and the output.</summary>
            public IEnumerable<(long Amount, int Index)> AmountsTo(string destination) =>
                _fee < 0 || !_byDestination.TryGetValue(destination, out var byValue) ? Enumerable.Empty<(long, int)>() : byValue.Select(o => (o.Sats + _fee, o.Index));

            /// <summary>The destinations it pays at least dust (<see cref="ReportOpenRows.ThoseItCouldPay"/>).</summary>
            public IEnumerable<string> Destinations => _byDestination.Keys;

            /// <summary>The destinations these outputs pay at least dust, whatever the inputs held.</summary>
            public static IEnumerable<string> DestinationsOf(IReadOnlyList<BtcTxOutput> outputs) =>
                (_ofOutputs.TryGetValue(outputs, out var known) ? known : Of(outputs, 0)).Destinations;

            /// <summary><see cref="LeftTheVault"/> on the vault's scripts <paramref name="scripts"/>, kept with them.</summary>
            public long LeftTheVault(IReadOnlyList<BtcTxOutput> outputs, HashSet<string> scripts)
            {
                if (_leftTheVault is { } kept && ReferenceEquals(kept.Scripts, scripts)) return kept.Sats;
                var sats = Math.Max(0, _inputSats - outputs.Where(o => scripts.Contains(o.ScriptHex ?? "")).Sum(o => o.Sats));
                _leftTheVault = new LeftOf(scripts, sats);
                return sats;
            }

            /// <summary><see cref="PaidOutput"/> on these outputs.</summary>
            public BtcTxOutput? Paid(VaultWithdrawalRow row, IReadOnlyList<BtcTxOutput> outputs, long vfxHeight, LiteDatabase? db, HashSet<string>? ownScripts, bool atLeastItsOwn = true)
            {
                if (_fee < 0) return null; // not every input is a coin this layer knows: the fee cannot be read
                if (!_byDestination.TryGetValue(row.DestinationScriptHex!, out var byValue)) return null;
                // A vouched fee can replace the floor from the row's own transactions. The exit holder's minimum still applies.
                var floor = atLeastItsOwn ? PayoutFloor(row, vfxHeight) : row.MinPayoutShareSats;
                long lowest = Math.Max(PayableSats(row) - BtcCanonicalWithdrawal.DustSats - _fee, floor), highest = OwedSats(row) - _fee;
                int from = 0, to = byValue.Length; // the first of at least the lowest
                while (from < to)
                {
                    var middle = (from + to) / 2;
                    if (byValue[middle].Sats < lowest) from = middle + 1; else to = middle;
                }
                var first = -1;
                for (var i = from; i < byValue.Length && byValue[i].Sats <= highest; i++, OutputsLookedAtForTests++)
                    if ((first < 0 || byValue[i].Index < first) && (!atLeastItsOwn || PaysAtLeastItsOwn(row, byValue[i].Sats, vfxHeight))) first = byValue[i].Index;
                // A destination needs a key lookup only if some output pays the right amount.
                if (first < 0 || PaysOwnVault(row, outputs[byValue[0].Index].ScriptHex, vfxHeight, db, ownScripts)) return null;
                return outputs[first];
            }
        }

        /// <summary>
        /// From <see cref="Globals.TakeoverPayoutBoundHeight"/>: whether <paramref name="paidSats"/> to the row's destination is
        /// at least what the row's own fixed transactions pay it (the least of them, its most raised) and, for an exit part, at
        /// least its share of the holder's minimum payout. The fee of a transaction the chain did not fix for the row was
        /// bounded only by the row's amount: a withdrawal that took a stuck withdrawal's coin, asking for its amount to its
        /// address at a far higher fee rate, settled it with a payout almost all spent on miner fees, and was itself refunded.
        /// Refused here, the stuck row's transactions die with its coin and it is refunded in full; the taker is paid by its
        /// own transaction. A row never fixed (paid by a transaction signed for it before a rewind) has nothing to hold to.
        /// </summary>
        /// <summary>
        /// The least <see cref="PaysAtLeastItsOwn"/> takes: every amount from it up passes, every one below fails. 0 below the height
        /// or with nothing to hold to.
        /// </summary>
        private static long PayoutFloor(VaultWithdrawalRow row, long vfxHeight)
        {
            if (vfxHeight < Globals.TakeoverPayoutBoundHeight) return 0;
            long floor = row.IsBridgeExit && row.MinPayoutShareSats > 0 ? row.MinPayoutShareSats : 0;
            var own = row.Pins.Where(p => !p.IsRelease && p.DestinationSats > 0).Select(p => p.DestinationSats).ToList();
            return own.Count == 0 ? floor : Math.Max(floor, own.Min());
        }

        private static bool PaysAtLeastItsOwn(VaultWithdrawalRow row, long paidSats, long vfxHeight)
        {
            if (vfxHeight < Globals.TakeoverPayoutBoundHeight) return true;
            if (row.IsBridgeExit && row.MinPayoutShareSats > 0 && paidSats < row.MinPayoutShareSats) return false;
            var own = row.Pins.Where(p => !p.IsRelease && p.DestinationSats > 0).Select(p => p.DestinationSats).ToList();
            return own.Count == 0 || paidSats >= own.Min();
        }

        /// <summary>
        /// Whether a script is one of the row's own vault, under any key the vault has had: an output to it leaves the
        /// Bitcoin in the vault, so it pays nobody. From <see cref="Globals.WithdrawalOwnScriptAttributionHeight"/> such an
        /// output is never the row's payment, neither attributed to it (<see cref="PaidOutput"/>) nor, when it is the row's
        /// own fixed transaction, settling it (<see cref="Settle"/>). A re-key can make a withdrawal's destination the vault's
        /// own after it was mined or fixed, and every release and sweep pays the vault's current key: matched by script,
        /// one of them settled that withdrawal while nothing reached its requester. False below the height.
        /// </summary>
        /// <remarks>A single destination needs only the script index. Reuse the set when matching many outputs.</remarks>
        private static bool PaysOwnVault(VaultWithdrawalRow row, string? scriptHex, long vfxHeight, LiteDatabase? db, HashSet<string>? ownScripts = null)
        {
            if (vfxHeight < Globals.WithdrawalOwnScriptAttributionHeight || string.IsNullOrEmpty(scriptHex)) return false;
            ownScripts ??= KnownScripts(row.SmartContractUID, db);
            if (ownScripts != null) return ownScripts.Contains(scriptHex);
            MatchKeyLookupsForTests++;
            return OwnOutput(row.SmartContractUID, scriptHex, db ?? BtcAttestStore.Db);
        }

        /// <summary>Tests only. Individual destination lookups made while matching a payment.</summary>
        [ThreadStatic] internal static long MatchKeyLookupsForTests;

        /// <summary>Whether a transaction already settled a row of the vault: one transaction pays one, whichever of its coins is looked at.</summary>
        /// The transaction that settled a row is always among its pins (a pin is never removed), so the rows read are those
        /// the pin index finds for it, not every settled row the vault has ever had, once for each coin.
        private static bool PaidAlready(string vault, string txid, LiteDatabase? db) =>
            RowsPinnedBy(vault, txid, db).Any(r => r.State == VaultWithdrawalState.Settled && r.SettledTxid == txid);

        /// <summary>The spends of one transaction in a report's effects: the vault coins it spent, and what they held.</summary>
        private static (List<string> Inputs, long Sats) SpendsOf(string txid, string vault, IReadOnlyList<BtcCoinEffect> effects)
        {
            var spends = effects.Where(e => e.IsSpend && e.Txid == txid && e.SmartContractUID == vault).ToList();
            return (spends.Select(s => s.Outpoint).Distinct(StringComparer.Ordinal).ToList(), spends.Sum(s => s.Sats));
        }

        /// <summary>
        /// What the spends of one Bitcoin report that the chain had not fixed read of a vault, once for the report: its key scripts,
        /// and its open rows (waiting or pinned) by the destination each is paid at. Each such spend read and sorted every open row
        /// of the vault again. No key of a vault is written while a report's spends are applied. Every withdrawal row saved meanwhile
        /// (a settlement, a void, an exit part fixed again) is put in as it was saved, a copy made as the store makes it, and taken
        /// out once it is no longer open (<see cref="NoteRowSaved"/>); rows written any other way make all of it be read again
        /// (<see cref="NoteRowsWritten"/>). So the rows a spend is matched to are those a read now would give, in the same order
        /// (oldest first, then by reference). The one thing matching changes on a row without saving it is the share it would be
        /// fixed with (<see cref="ShareOfWaiting"/>, worked out again before every use): it is put back as saved before each spend.
        /// </summary>
        internal sealed partial class ReportOpenRows
        {
            private readonly string _vault;
            private readonly LiteDatabase _db;
            private Dictionary<string, (VaultWithdrawalRow Row, long Share)>? _open;
            /// <summary>The waiting open rows by destination, and the fixed ones apart: each found without walking the other.</summary>
            private Dictionary<string, HashSet<string>>? _byDestination;
            private Dictionary<string, HashSet<string>>? _fixedByDestination;
            // Retained payments belong to this report even if its view of the rows has to be rebuilt.
            private SortedSet<string>? _keptDestinations;
            private Dictionary<string, SortedSet<string>>? _waitingExits;
            /// <summary>The fixed ones again, at each destination by the amounts each accepts (<see cref="FixedByAmount"/>).</summary>
            private Dictionary<string, FixedByAmount>? _fixedByAmount;
            // A withdrawal held for booking may still be settled by its payment. It is neither
            // a waiting request that can be deferred nor a pin in the fixed-amount search.
            private readonly Dictionary<string, HashSet<string>> _heldByDestination = new(StringComparer.OrdinalIgnoreCase);
            // A later coin of the same spend must see holds written by earlier coins.
            private readonly SortedDictionary<string, VaultWithdrawalRow> _held = new(StringComparer.Ordinal);
            public IReadOnlyCollection<VaultWithdrawalRow> HeldForShortfall()
            {
                EnsureRead();
                ReportHoldsForTests?.Invoke(_held.Count);
                return _held.Values;
            }
            private HashSet<string>? _ownScripts;
            private long _scriptsAt;
            public HashSet<string>? KnownScripts => _scriptsAt == BtcAttestStore.ScriptsVersion ? _ownScripts : null;
            public HashSet<string> OwnScripts
            {
                get
                {
                    if (KnownScripts is { } known) return known;
                    _scriptsAt = BtcAttestStore.ScriptsVersion;
                    return _ownScripts = BtcAttestStore.ScriptRowsForVault(_vault, _db)
                        .Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
            }

            // A spend may come up once per input. Only this transaction can use a partial set.
            private (IReadOnlyList<BtcTxOutput> Outputs, long Version, HashSet<string> Scripts)? _lastSpend;
            public HashSet<string> ScriptsFor(IReadOnlyList<BtcTxOutput> outputs)
            {
                if (KnownScripts is { } all) return all;
                var version = BtcAttestStore.ScriptsVersion;
                if (_lastSpend is { } last && ReferenceEquals(outputs, last.Outputs) && last.Version == version) return last.Scripts;
                var scripts = OutputScripts(_vault, outputs, _db);
                _lastSpend = (outputs, version, scripts);
                return scripts;
            }

            /// <summary>The height of the report being applied: what a fixed row's floor is worked out at (<see cref="FixedByAmount"/>).</summary>
            private readonly long _vfxHeight;

            public ReportOpenRows(string vault, LiteDatabase? db, long vfxHeight)
            {
                (_vault, _db, _vfxHeight) = (vault, db ?? BtcAttestStore.Db, vfxHeight);
            }

            /// <summary>Whether this is what the report read of <paramref name="db"/>.</summary>
            public bool Of(LiteDatabase? db) => ReferenceEquals(db ?? BtcAttestStore.Db, _db);

            private Dictionary<string, VaultWithdrawalRow>? _fixed; // the fixed ones alone, while the others are not read
            /// <summary>Tests only: a report looks its coins' holders up here from the first on, not only once it has read many.</summary>
            internal static bool FixedReadTogetherForTests;

            /// <summary>
            /// The vault's fixed row at a reference, as saved, not to be changed; null when there is none by this very reference. All are read
            /// together the first time: a report whose coins are held for thousands read each of them by itself.
            /// </summary>
            public VaultWithdrawalRow? Fixed(string reference)
            {
                if (Read) return _open!.TryGetValue(reference, out var open) && open.Row.State == VaultWithdrawalState.Pinned ? open.Row : null;
                _fixed ??= BtcAttestStore.WithdrawalsOf(_vault, VaultWithdrawalState.Pinned, _db).ToDictionary(r => r.Ref, StringComparer.Ordinal);
                return _fixed.GetValueOrDefault(reference);
            }

            /// <summary>Everything kept is read again when next needed.</summary>
            public void Drop()
            {
                (_fixed, _open, _byDestination, _fixedByDestination, _fixedByAmount, _bookings) = (null, null, null, null, null, null);
                _extendable = null;
                _byPayment = null;
                _paymentOf.Clear();
                Generation++;
            }

            /// <summary>Moves on each time what is kept is dropped (<see cref="Drop"/>): a stamp of <see cref="Stamp"/> holds within one generation.</summary>
            public int Generation { get; private set; }
            /// <summary>Moves on with each row saved since the rows were read (<see cref="RowSaved"/>).</summary>
            public long Stamp { get; private set; }
            private readonly List<(long Stamp, string Ref)> _changed = new();

            /// <summary>The rows saved after <paramref name="stamp"/> in this generation.</summary>
            public HashSet<string> SavedSince(long stamp)
            {
                var refs = new HashSet<string>(StringComparer.Ordinal);
                for (var i = _changed.Count - 1; i >= 0 && _changed[i].Stamp > stamp; i--) refs.Add(_changed[i].Ref);
                return refs;
            }

            /// <summary>Whether the rows are read (a stamp taken now holds for them).</summary>
            public bool Read => _open != null && _byDestination != null;

            /// <summary>
            /// A withdrawal row was saved to <paramref name="db"/> as <paramref name="row"/> stands: what is kept of it is replaced by a
            /// copy of it as saved, or dropped once it is not an open row of this vault (as <see cref="BtcAttestStore.WithdrawalsOf"/>
            /// compares vaults).
            /// </summary>
            public void RowSaved(VaultWithdrawalRow row, LiteDatabase? db)
            {
                RowsOfferedForTests++;
                if (_fixed != null)
                {
                    if (!ReferenceEquals(db ?? BtcAttestStore.Db, _db)) _fixed = null;
                    else if (row.State != VaultWithdrawalState.Pinned || !IsOfVault(row)) _fixed.Remove(row.Ref);
                    else _fixed[row.Ref] = _db.Mapper.ToObject<VaultWithdrawalRow>(_db.Mapper.ToDocument(row));
                }
                if (_open == null || _byDestination == null) return;
                if (!ReferenceEquals(db ?? BtcAttestStore.Db, _db)) { Drop(); return; }
                if (_held.Remove(row.Ref))
                {
                    _bookings = null;
                    ForgetOwner(row.Ref);
                }
                if (_open.Remove(row.Ref, out var was) && !string.IsNullOrEmpty(was.Row.DestinationScriptHex))
                {
                    if (_byDestination.TryGetValue(was.Row.DestinationScriptHex, out var wasAt)) wasAt.Remove(row.Ref);
                    if (_heldByDestination.TryGetValue(was.Row.DestinationScriptHex, out var held)) held.Remove(row.Ref);
                    if (_extendable != null && _extendable.TryGetValue(was.Row.DestinationScriptHex, out var due)) due.Remove(row.Ref);
                    if (_waitingExits!.TryGetValue(was.Row.DestinationScriptHex, out var exits)) exits.Remove(row.Ref);
                    if (_fixedByDestination!.TryGetValue(was.Row.DestinationScriptHex, out var wasFixedAt)) wasFixedAt.Remove(row.Ref);
                    if (_fixedByAmount!.TryGetValue(was.Row.DestinationScriptHex, out var wasByAmount)) wasByAmount.Remove(row.Ref);
                }
                if (IsOfVault(row) && (row.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned
                    || row.State == VaultWithdrawalState.Held && _vfxHeight >= Globals.SignedPaymentSettlesHeight))
                    Put(_db.Mapper.ToObject<VaultWithdrawalRow>(_db.Mapper.ToDocument(row)));
                _changed.Add((++Stamp, row.Ref));
            }

            private bool IsOfVault(VaultWithdrawalRow row) => !string.IsNullOrEmpty(row.SmartContractUID) && _db.Collation.Compare(row.SmartContractUID, _vault) == 0;

            private void EnsureRead()
            {
                if (_open != null && _byDestination != null) return;
                _fixed = null; // they are among those read now
                (_open, _byDestination) = (new Dictionary<string, (VaultWithdrawalRow, long)>(StringComparer.Ordinal), new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase));
                _waitingExits = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
                _fixedByDestination = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                _fixedByAmount = new Dictionary<string, FixedByAmount>(StringComparer.OrdinalIgnoreCase);
                _heldByDestination.Clear();
                _held.Clear();
                foreach (var row in BtcAttestStore.WithdrawalsOf(_vault, VaultWithdrawalState.Waiting, _db)
                             .Concat(BtcAttestStore.WithdrawalsOf(_vault, VaultWithdrawalState.Pinned, _db))
                             .Concat(HeldRows(_vault, _vfxHeight, _db)))
                    Put(row);
            }

            /// <summary>
            /// Whether these outputs could pay any open row (<see cref="ThoseItCouldPay"/> would give one); with
            /// <paramref name="fixedOnly"/>, any fixed one.
            /// </summary>
            public bool AnyItCouldPay(IReadOnlyList<BtcTxOutput> outputs, bool fixedOnly)
            {
                EnsureRead();
                foreach (var destination in PaymentOutputs.DestinationsOf(outputs))
                    if (_fixedByDestination!.TryGetValue(destination, out var fixedAt) && fixedAt.Count > 0
                        || _heldByDestination.TryGetValue(destination, out var held) && held.Count > 0
                        || !fixedOnly && _byDestination!.TryGetValue(destination, out var at) && at.Count > 0)
                        return true;
                return false;
            }

            public void NoteKept(IReadOnlyList<BtcTxOutput> outputs) =>
                (_keptDestinations ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(PaymentOutputs.DestinationsOf(outputs));

            // The two sorted sets give ordinal address and reference order without sorting a whole
            // destination again to take its first few parts. Ordinary requests are in neither set.
            public IEnumerable<string> WaitingExitsAtKeptDestinations()
            {
                if (_keptDestinations == null) yield break;
                EnsureRead();
                foreach (var address in _keptDestinations)
                    if (_waitingExits!.TryGetValue(address, out var exits))
                        foreach (var reference in exits) yield return reference;
            }

            private void Put(VaultWithdrawalRow row)
            {
                _open![row.Ref] = (row, row.ShortfallShareSats);
                if (row.State == VaultWithdrawalState.Held)
                {
                    _held[row.Ref] = row;
                    RememberWait(row);
                    RememberOwner(row);
                    _bookings?.Added.Add(row);
                }
                if (string.IsNullOrEmpty(row.DestinationScriptHex)) return; // never paid by any (CouldPay)
                var map = row.State switch
                {
                    VaultWithdrawalState.Pinned => _fixedByDestination!,
                    VaultWithdrawalState.Held => _heldByDestination,
                    _ => _byDestination!,
                };
                if (!map.TryGetValue(row.DestinationScriptHex, out var at)) map[row.DestinationScriptHex] = at = new HashSet<string>(StringComparer.Ordinal);
                at.Add(row.Ref);
                if (row.IsBridgeExit && row.State == VaultWithdrawalState.Waiting)
                {
                    if (!_waitingExits!.TryGetValue(row.DestinationScriptHex, out var exits))
                        _waitingExits[row.DestinationScriptHex] = exits = new SortedSet<string>(StringComparer.Ordinal);
                    exits.Add(row.Ref);
                }
                if (row.State != VaultWithdrawalState.Pinned) return;
                if (!_fixedByAmount!.TryGetValue(row.DestinationScriptHex, out var byAmount)) _fixedByAmount[row.DestinationScriptHex] = byAmount = new FixedByAmount(_vfxHeight);
                byAmount.Add(row);
            }

            /// <summary>
            /// The open rows these outputs could pay (an output to their destination of at least dust), oldest first; with
            /// <paramref name="only"/>, those of them only.
            /// </summary>
            /// <remarks>
            /// With <paramref name="figures"/> (the transaction's, <see cref="PaymentOutputs"/>), of all the fixed rows at a destination
            /// only those that accept an amount the transaction pays there (<see cref="FixedByAmount"/>): the others are not paid by it.
            /// </remarks>
            public List<VaultWithdrawalRow> ThoseItCouldPay(IReadOnlyList<BtcTxOutput> outputs, HashSet<string>? only = null, PaymentOutputs? figures = null, Func<bool>? replaces = null) =>
                Collect(outputs, waiting: true, waitingAmong: only, fixedAmong: only, figures, replaces);

            /// <summary>
            /// The fixed rows these outputs could pay, oldest first; with <paramref name="only"/>, those of them only. Walks the
            /// fixed rows at each destination, never the waiting ones.
            /// </summary>
            public List<VaultWithdrawalRow> FixedItCouldPay(IReadOnlyList<BtcTxOutput> outputs, HashSet<string>? only = null, PaymentOutputs? figures = null, Func<bool>? replaces = null) =>
                Collect(outputs, waiting: false, waitingAmong: null, fixedAmong: only, figures, replaces);

            /// <summary>
            /// Every waiting row these outputs could pay, and of the fixed ones those in <paramref name="fixedAmong"/> only: the rows
            /// to ask again once the vault's figures have moved (a fixed row's answer does not move with them).
            /// </summary>
            public List<VaultWithdrawalRow> WaitingAndFixedAmong(IReadOnlyList<BtcTxOutput> outputs, HashSet<string> fixedAmong) =>
                Collect(outputs, waiting: true, waitingAmong: null, fixedAmong: fixedAmong);

            // A replacement used to try all fixed rows at each destination in request order.
            // Keep that charge up to each budget decision even when the amount search skipped them.
            public int FixedCount(PaymentOutputs figures, VaultWithdrawalRow? before)
            {
                var count = 0;
                foreach (var destination in figures.Destinations)
                    if (_fixedByAmount!.TryGetValue(destination, out var at))
                        count += before == null ? at.Count : at.CountBefore(before.RequestVfxHeight, before.Ref);
                return count;
            }

            // One that is only still to be closed (IsAsClosed) is as gone: it stays so for the rest of the report.
            private string? OldestAccepting(FixedByAmount byAmount, long amount, long output, Func<bool>? replaces)
            {
                while (true)
                {
                    var reference = byAmount.OldestAccepting(amount, output, replaces);
                    if (reference == null || !IsAsClosed(_open![reference].Row, _vfxHeight, _db)) return reference;
                    byAmount.Remove(reference);
                }
            }

            private List<VaultWithdrawalRow> Collect(IReadOnlyList<BtcTxOutput> outputs, bool waiting, HashSet<string>? waitingAmong, HashSet<string>? fixedAmong,
                PaymentOutputs? figures = null, Func<bool>? replaces = null)
            {
                EnsureRead();
                var paid = new HashSet<string>(StringComparer.Ordinal);
                // Each destination once, however many outputs pay it (PaymentOutputs): those that pay at least dust.
                foreach (var destination in PaymentOutputs.DestinationsOf(outputs))
                {
                    if (waiting && _byDestination!.TryGetValue(destination, out var at))
                    {
                        RowsWalkedForTests += waitingAmong?.Count ?? at.Count;
                        if (waitingAmong == null) paid.UnionWith(at);
                        else foreach (var reference in waitingAmong) if (at.Contains(reference)) paid.Add(reference);
                    }
                    if (_heldByDestination.TryGetValue(destination, out var held))
                    {
                        RowsWalkedForTests += fixedAmong?.Count ?? held.Count;
                        if (fixedAmong == null) paid.UnionWith(held);
                        else foreach (var reference in fixedAmong) if (held.Contains(reference)) paid.Add(reference);
                    }
                    if (!_fixedByDestination!.TryGetValue(destination, out var fixedAt)) continue;
                    if (fixedAmong == null && figures != null && _fixedByAmount!.TryGetValue(destination, out var byAmount))
                    {
                        // Of the fixed rows here, the oldest that an output of the transaction pays (FixedByAmount): matched in age order,
                        // it is the first fixed row the transaction pays, and no younger fixed row is paid before it.
                        string? oldest = null;
                        long oldestHeight = 0;
                        foreach (var (amount, index) in figures.AmountsTo(destination))
                            if (OldestAccepting(byAmount, amount, outputs[index].Sats, replaces) is { } reference && _open![reference].Row is var candidate
                                && (oldest == null || candidate.RequestVfxHeight < oldestHeight || candidate.RequestVfxHeight == oldestHeight && string.CompareOrdinal(reference, oldest) < 0))
                                (oldest, oldestHeight) = (reference, candidate.RequestVfxHeight);
                        if (oldest != null) paid.Add(oldest);
                        continue;
                    }
                    RowsWalkedForTests += fixedAmong?.Count ?? fixedAt.Count;
                    if (fixedAmong == null) paid.UnionWith(fixedAt);
                    else foreach (var reference in fixedAmong) if (fixedAt.Contains(reference)) paid.Add(reference);
                }
                var rows = new List<VaultWithdrawalRow>(paid.Count);
                foreach (var reference in paid)
                {
                    var (row, share) = _open[reference];
                    if (IsAsClosed(row, _vfxHeight, _db)) continue;
                    row.ShortfallShareSats = share; // as saved: a match before this one may have worked another out
                    rows.Add(row);
                }
                return rows.OrderBy(r => r.RequestVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal).ToList();
            }
        }

        /// <summary>
        /// The fixed rows at one destination, by what each accepts as its payment. A fixed row keeps the share it was fixed with, so what
        /// pays it does not move: an output of a transaction pays it only when the output with the transaction's fee lies between what
        /// the row is paid less dust and what it is owed, and the output itself is at least the row's floor (its own transactions'
        /// payout, an exit part's least share: <see cref="PaidOutput"/>, <see cref="PayoutFloor"/>). A sweep is paid by none. For one
        /// output, the oldest row that accepts it is found in a tree over those three figures (a k-d tree, each span keeping their
        /// bounds and its oldest live row), not by trying every fixed row at the address: a report's payments were each tried on all
        /// of them, and rows alike only in part (amounts a sat apart, other fee rates) all overlapped.
        /// </summary>
        internal sealed class FixedByAmount
        {
            private sealed class Point
            {
                public string Ref = "";
                public long Height;
                public long Lowest, Highest, Floor, ReplacementFloor; // (output + fee) from Lowest to Highest, and the output at least Floor
                public bool Live = true;
                public int At = -1; // its place in the tree, -1 while it waits for the next build
                public int Rank; // its age among the points of the last build
            }

            private readonly long _vfxHeight;
            private readonly Dictionary<string, Point> _byRef = new(StringComparer.Ordinal);
            private readonly List<Point> _since = new(); // added since the tree was built: looked at one by one
            private Point[] _tree = Array.Empty<Point>();
            private long[] _minLowest = Array.Empty<long>(), _maxLowest = Array.Empty<long>(), _minHighest = Array.Empty<long>(),
                _maxHighest = Array.Empty<long>(), _minFloor = Array.Empty<long>(), _maxFloor = Array.Empty<long>();
            private long[] _minReplacement = Array.Empty<long>(), _maxReplacement = Array.Empty<long>();
            private int[] _oldest = Array.Empty<int>(); // of each span, the place of its oldest live point, -1 for none

            // Held rows are booked by reference alone and have no floor beyond their least share.
            private readonly bool _booking, _byWait; // the oldest is the one first by reference, or the one whose wait ends first
            public FixedByAmount(long vfxHeight, bool booking = false, bool byWait = false) => (_vfxHeight, _booking, _byWait) = (vfxHeight, booking, byWait);

            public void Add(VaultWithdrawalRow row)
            {
                Remove(row.Ref);
                var point = new Point
                {
                    Ref = row.Ref, Height = _byWait ? row.HeldUntilVfxHeight ?? 0 : _booking ? 0 : row.RequestVfxHeight,
                    Lowest = PayableSats(row) - BtcCanonicalWithdrawal.DustSats, Highest = OwedSats(row),
                    Floor = _booking ? row.MinPayoutShareSats : PayoutFloor(row, _vfxHeight),
                };
                // A sweep counts in the ordered walk but has no acceptable amount.
                if (row.IsSweep) (point.Lowest, point.Highest) = (long.MaxValue, long.MinValue);
                // A replacement can also pay below the fixed payout. An exit still needs its least share.
                point.ReplacementFloor = row.IsBridgeExit && !ExitsSettleBySignedPayment(_vfxHeight)
                    ? point.Floor : Math.Min(point.Floor, row.MinPayoutShareSats);
                _byRef[row.Ref] = point;
                _since.Add(point); // built into the tree at the next query (OldestAccepting), all the rows read first at once
            }

            public void Remove(string reference)
            {
                if (!_byRef.Remove(reference, out var point)) return;
                if (point.At < 0) _since.Remove(point);
                if (point.Live) TakeOut(point);
                else _taken.Remove(point); // and not put back
            }

            /// <summary>The points out of the running until <see cref="PutBack"/>.</summary>
            private readonly HashSet<Point> _taken = new();

            /// <summary>Takes a row out of the running until <see cref="PutBack"/>: a match gives each row one payment, and is made again and again over the same rows.</summary>
            public void Take(string reference)
            {
                if (!_byRef.TryGetValue(reference, out var point) || !point.Live) return;
                TakeOut(point);
                _taken.Add(point);
            }

            private void TakeOut(Point point)
            {
                point.Live = false;
                if (point.At < 0) return; // looked at one by one
                Update(0, _tree.Length, point.At);
                if (_live != null)
                    for (int i = point.Rank + 1; i < _live.Length; i += i & -i) _live[i]--;
            }

            /// <summary>Puts every row taken with <see cref="Take"/> back in the running.</summary>
            public void PutBack()
            {
                if (_taken.Count == 0) return;
                foreach (var point in _taken) point.Live = true;
                _taken.Clear();
                UpdateAll(0, _tree.Length);
                if (_live != null) CountLive();
            }

            // Allocate the reference order and its live prefix counts only for searches
            // that also have to reproduce the charge of the ordered walk.
            private Point[]? _ordered;
            private int[]? _live;
            public int Count => _byRef.Count - _taken.Count;

            public int CountBefore(long height, string reference)
            {
                if (!_built || _since.Count * _since.Count > _tree.Length + 64) Build();
                if (_ordered == null)
                {
                    _ordered = new Point[_tree.Length];
                    _live = new int[_tree.Length + 1];
                    foreach (var point in _tree) _ordered[point.Rank] = point;
                    CountLive();
                }
                bool Before(Point point) => point.Height != height ? point.Height < height : string.CompareOrdinal(point.Ref, reference) < 0;
                int lo = 0, hi = _ordered.Length;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (Before(_ordered[mid])) lo = mid + 1;
                    else hi = mid;
                }
                var count = 0;
                for (; lo > 0; lo -= lo & -lo) count += _live![lo];
                foreach (var added in _since) if (added.Live && Before(added)) count++;
                return count;
            }

            private void CountLive()
            {
                Array.Clear(_live!, 0, _live!.Length);
                for (int i = 1; i < _live.Length; i++)
                {
                    if (_ordered![i - 1].Live) _live[i]++;
                    var parent = i + (i & -i);
                    if (parent < _live.Length) _live[parent] += _live[i];
                }
            }

            private static bool Older(Point a, Point b) =>
                a.Height != b.Height ? a.Height < b.Height : string.CompareOrdinal(a.Ref, b.Ref) < 0;

            private bool _built;

            /// <summary>Tests only: how many times a tree was built, on this thread.</summary>
            [ThreadStatic] internal static long BuildsForTests;

            private void Build()
            {
                BuildsForTests++;
                _built = true;
                _ordered = null;
                _live = null;
                var points = _byRef.Values.ToList();
                points.Sort((a, b) => a.Height != b.Height ? a.Height.CompareTo(b.Height) : string.CompareOrdinal(a.Ref, b.Ref));
                for (var i = 0; i < points.Count; i++) points[i].Rank = i;
                _tree = points.ToArray();
                var n = _tree.Length;
                (_minLowest, _maxLowest, _minHighest, _maxHighest, _minFloor, _maxFloor) = (new long[n], new long[n], new long[n], new long[n], new long[n], new long[n]);
                _minReplacement = new long[n];
                _maxReplacement = new long[n];
                _oldest = new int[n];
                _since.Clear();
                Split(0, n, 0);
            }

            private static long Key(Point p, int axis) => axis == 0 ? p.Lowest : axis == 1 ? p.Highest : p.Floor;

            private void Split(int from, int to, int depth)
            {
                if (from >= to) return;
                var axis = depth % 3;
                Array.Sort(_tree, from, to - from, Comparer<Point>.Create((a, b) => Key(a, axis) != Key(b, axis) ? Key(a, axis).CompareTo(Key(b, axis)) : a.Rank.CompareTo(b.Rank)));
                var middle = (from + to) / 2;
                Split(from, middle, depth + 1);
                Split(middle + 1, to, depth + 1);
                _tree[middle].At = middle;
                Gather(from, to, middle);
            }

            /// <summary>Works a span's bounds and oldest live point out again from its point and its two halves.</summary>
            private void Gather(int from, int to, int middle)
            {
                var p = _tree[middle];
                (_minLowest[middle], _maxLowest[middle], _minHighest[middle], _maxHighest[middle], _minFloor[middle], _maxFloor[middle]) =
                    (p.Lowest, p.Lowest, p.Highest, p.Highest, p.Floor, p.Floor);
                _minReplacement[middle] = _maxReplacement[middle] = p.ReplacementFloor;
                foreach (var (lo, hi) in new[] { (from, middle), (middle + 1, to) })
                {
                    if (lo >= hi) continue;
                    var c = (lo + hi) / 2;
                    _minLowest[middle] = Math.Min(_minLowest[middle], _minLowest[c]); _maxLowest[middle] = Math.Max(_maxLowest[middle], _maxLowest[c]);
                    _minHighest[middle] = Math.Min(_minHighest[middle], _minHighest[c]); _maxHighest[middle] = Math.Max(_maxHighest[middle], _maxHighest[c]);
                    _minFloor[middle] = Math.Min(_minFloor[middle], _minFloor[c]); _maxFloor[middle] = Math.Max(_maxFloor[middle], _maxFloor[c]);
                    _minReplacement[middle] = Math.Min(_minReplacement[middle], _minReplacement[c]);
                    _maxReplacement[middle] = Math.Max(_maxReplacement[middle], _maxReplacement[c]);
                }
                GatherOldest(from, to, middle);
            }

            /// <summary>Its oldest live point alone: the bounds are of all its points, live or not.</summary>
            private void GatherOldest(int from, int to, int middle)
            {
                var oldest = _tree[middle].Live ? middle : -1;
                if (from < middle) oldest = OlderOf(oldest, _oldest[(from + middle) / 2]);
                if (middle + 1 < to) oldest = OlderOf(oldest, _oldest[(middle + 1 + to) / 2]);
                _oldest[middle] = oldest;
            }

            private int OlderOf(int a, int b) => b >= 0 && (a < 0 || _tree[b].Rank < _tree[a].Rank) ? b : a;

            private void Update(int from, int to, int at)
            {
                if (from >= to) return;
                var middle = (from + to) / 2;
                if (at < middle) Update(from, middle, at);
                else if (at > middle) Update(middle + 1, to, at);
                GatherOldest(from, to, middle);
            }

            private void UpdateAll(int from, int to)
            {
                if (from >= to) return;
                var middle = (from + to) / 2;
                UpdateAll(from, middle);
                UpdateAll(middle + 1, to);
                GatherOldest(from, to, middle);
            }

            /// <summary>The oldest live row that accepts an output of <paramref name="output"/> sats paid with a fee that makes it <paramref name="amount"/>; null for none.</summary>
            public string? OldestAccepting(long amount, long output, Func<bool>? replaces = null)
            {
                // Only ask about a replacement if the oldest possible row needs it. Otherwise the ordinary
                // answer is the same, including when the amount cannot pay any row here.
                if (replaces != null)
                {
                    var candidate = OldestAccepting(amount, output, replacement: true);
                    if (candidate == null || candidate.Floor <= output || replaces()) return candidate?.Ref;
                }
                return OldestAccepting(amount, output, replacement: false)?.Ref;
            }

            private Point? OldestAccepting(long amount, long output, bool replacement)
            {
                // Built once at the first query, with every row the report read; again only when rows added since are so many that
                // looking at them one by one would cost more (each a settlement or a fix of the report, counted).
                if (!_built || _since.Count * _since.Count > _tree.Length + 64) Build();
                Point? best = null;
                foreach (var p in _since)
                {
                    RowsWalkedForTests++;
                    if (p.Live && p.Lowest <= amount && amount <= p.Highest && (replacement ? p.ReplacementFloor : p.Floor) <= output && (best == null || Older(p, best))) best = p;
                }
                var found = -1;
                Find(0, _tree.Length, amount, output, replacement, ref found);
                if (found >= 0 && (best == null || Older(_tree[found], best))) best = _tree[found];
                return best;
            }

            private void Find(int from, int to, long amount, long output, bool replacement, ref int found)
            {
                if (from >= to) return;
                var m = (from + to) / 2;
                RowsWalkedForTests++;
                if (_oldest[m] < 0 || found >= 0 && _tree[_oldest[m]].Rank >= _tree[found].Rank) return; // nothing older left in it
                if (_minLowest[m] > amount || _maxHighest[m] < amount || (replacement ? _minReplacement : _minFloor)[m] > output) return; // nothing in it accepts
                if (_maxLowest[m] <= amount && _minHighest[m] >= amount && (replacement ? _maxReplacement : _maxFloor)[m] <= output) { found = _oldest[m]; return; } // all of it accepts
                var p = _tree[m];
                if (p.Live && p.Lowest <= amount && amount <= p.Highest && (replacement ? p.ReplacementFloor : p.Floor) <= output && (found < 0 || p.Rank < _tree[found].Rank)) found = m;
                // The half with the older oldest first: the other is often passed over then.
                int lc = m > from ? (from + m) / 2 : -1, rc = m + 1 < to ? (m + 1 + to) / 2 : -1;
                var leftFirst = rc < 0 || _oldest[rc] < 0 || lc >= 0 && _oldest[lc] >= 0 && _tree[_oldest[lc]].Rank <= _tree[_oldest[rc]].Rank;
                if (leftFirst) { Find(from, m, amount, output, replacement, ref found); Find(m + 1, to, amount, output, replacement, ref found); }
                else { Find(m + 1, to, amount, output, replacement, ref found); Find(from, m, amount, output, replacement, ref found); }
            }
        }

        /// <summary>
        /// What one transaction of the report being applied was matched against with no row taking it (<see cref="AttributeSpend"/>):
        /// the vault's open rows as they stood (their generation and stamp), the figures used by waiting rows, if any, and whether it is kept, and
        /// open, as a payment. Each coin of the transaction it spends asks again, after the coin's holder is voided.
        /// </summary>
        private sealed record ReportMatch(int Generation, long Stamp, VaultShortfall? Figure, bool KeptOpen);

        /// <summary>The report's <see cref="ReportMatch"/> of each vault and transaction; null outside a report.</summary>
        [ThreadStatic] private static Dictionary<string, ReportMatch>? _reportMatches;
        /// <summary>The report's spends of each vault and transaction (<see cref="SpendsOf"/>), worked out once; null outside a report.</summary>
        [ThreadStatic] private static Dictionary<string, (List<string> Inputs, long Sats)>? _reportSpends;
        /// <summary>The report's transactions (vault and transaction) kept as payments, or found kept and open, by an earlier coin; null outside a report.</summary>
        [ThreadStatic] private static HashSet<string>? _reportKept;
        /// <summary>
        /// Payments of the report that nothing was open for, to be written together (<see cref="BtcAttestStore.NewPayments"/>); null outside a
        /// report. They are written before anything that could read one of them: before a further coin of one of their vaults that is
        /// not the same transaction's, before a coin a withdrawal holds, and before any row or payment is written or matched.
        /// </summary>
        [ThreadStatic] private static BtcAttestStore.NewPayments? _reportNewPayments;

        /// <summary>Whether a payment still to be written is of this vault, unless it is this very transaction: a further coin of it finds it kept (<see cref="_reportKept"/>).</summary>
        private static bool IsOfANewPayment(string vault, string txid) =>
            _reportNewPayments is { Any: true } payments && payments.Of(vault) && _reportKept?.Contains(vault + "|" + txid) != true;

        private static void WriteNewPayments() => _reportNewPayments?.Write();

        /// <summary>To take off the store's count of writes, for the count as if each new payment of the report were written as it is found (<see cref="BtcAttestStore.NewPayments.NotedAgain"/>).</summary>
        private static long NotedAgain => _reportNewPayments?.NotedAgain ?? 0;
        /// <summary>
        /// The report's transactions (vault and transaction) that settled a row which is the only one with a pin of the transaction, and
        /// the row; null outside a report. A further coin of such a transaction held by that row alone changes nothing
        /// (<see cref="SettledAloneEarlier"/>).
        /// </summary>
        [ThreadStatic] private static Dictionary<string, string>? _reportSettledAlone;
        /// <summary><see cref="_reportSettledAlone"/> by row: its key and the transaction.</summary>
        [ThreadStatic] private static Dictionary<string, (string Key, string Txid)>? _reportSettledAloneByRef;

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: the work one Bitcoin report's coin changes may do matching transactions to the
        /// open rows of their vaults and settling rows by transactions the chain had not fixed, as much as a block's
        /// (<see cref="PinCoinReadBudget"/>). Matching counts <see cref="PinMatchCharge"/> and one for each open row a transaction is
        /// tried on; a settlement counts as a fix (<see cref="PinFixCharge"/>, <see cref="PinCoinWriteCharge"/> for each coin). Once
        /// it is spent, a transaction no row holds is matched to the vault's fixed rows only (and fixed exit parts), still counted,
        /// and otherwise kept as a payment: the passes after it match it to the waiting rows (counted by the block's budget), and a
        /// fixed row it pays would be paid again by its own transaction. A transaction that spends a held coin is still matched to the
        /// coin's holders, which would otherwise be voided though it paid them.
        /// </summary>
        private sealed class ReportBudget
        {
            public LiteDatabase? Db;
            public long Height;
            public long Used;
            public long BookingSteps;
            public long AwaitedPayments;
        }
        [ThreadStatic] private static ReportBudget? _reportBudget;
        /// <summary>Tests only: a smaller report budget.</summary>
        internal static int? ReportBudgetForTests;
        /// <summary>Tests only: the work the last report's coin changes counted (<see cref="ReportBudget"/>), on this thread.</summary>
        [ThreadStatic] internal static long ReportBudgetUsedForTests;

        [ThreadStatic] internal static (long Steps, long Payments, long Units) ReportFiguresForTests;

        private static ReportBudget? OpenReportBudget(long vfxHeight, LiteDatabase? db) =>
            vfxHeight >= Globals.WithdrawalMatchBudgetHeight && vfxHeight >= Globals.CoinsInValueOrderHeight && vfxHeight >= Globals.VaultPinBudgetHeight
                ? new ReportBudget { Db = db, Height = vfxHeight } : null;

        private static bool ReportBudgeted(long vfxHeight, LiteDatabase? db) =>
            _reportBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db);

        private static bool ReportBudgetSpent(long vfxHeight, LiteDatabase? db) =>
            ReportBudgeted(vfxHeight, db) && _reportBudget!.Used >= (ReportBudgetForTests ?? PinCoinReadBudget);

        // Count two assignment steps or payments per unit across the report, carrying
        // the odd item forward. Finish the current figure at the coin that needs it.
        private static void ChargeFigure(ReportBudget budget, long steps = 0, int payments = 0)
        {
            var before = (budget.BookingSteps + budget.AwaitedPayments) / 2;
            budget.BookingSteps += steps;
            budget.AwaitedPayments += payments;
            var units = (budget.BookingSteps + budget.AwaitedPayments) / 2;
            ChargeReport(budget.Height, budget.Db, units - before);
            ReportFiguresForTests = (budget.BookingSteps, budget.AwaitedPayments, units);
        }

        private static void ChargeReport(long vfxHeight, LiteDatabase? db, long units)
        {
            if (!ReportBudgeted(vfxHeight, db)) return;
            _reportBudget!.Used += units;
            ReportBudgetUsedForTests = _reportBudget.Used;
        }

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight a settlement by a transaction the chain had not fixed counts as a fix does, for the
        /// coins it writes: in a report for its budget, in a pass of a block's apply for the block's, and outside one (an exit's own
        /// routes) for the block's too, without holding anything back.
        /// </summary>
        private static void ChargeSettlement(string vault, int coins, long vfxHeight, LiteDatabase? db, int keyLookups = 0)
        {
            var units = PinFixCharge + PinCoinWriteCharge * coins + (vfxHeight >= Globals.WithdrawalMatchBudgetHeight ? keyLookups : 0);
            if (_partCharges != null) { _partCharges += units; return; } // a large vault's part: counted against its own share
            if (_chargingCloses && _pinBudget != null) { _pinBudget.Closes.Count(vault, units); return; } // a close matched first, settled
            if (ReportBudgeted(vfxHeight, db)) ChargeReport(vfxHeight, db, units);
            else if (MatchBudgeted(vfxHeight, db)) ChargePinWork(vfxHeight, units);
            else if (MatchCountedOutsidePass(vfxHeight, db)) _pinBudget!.Used += units;
        }

        /// <summary>
        /// A further coin of a transaction of the report being applied that settled a row, the only one with a pin of the
        /// transaction, held by that row alone: as it is not a holder any more (settled), and the transaction settled it, nothing
        /// is written for the coin, so the row is not read again for it (once as its holder, and once for each state a row can be
        /// in, all the coins and the whole transaction with it).
        /// </summary>
        private static bool SettledAloneEarlier(VaultCoinRow coin, BtcCoinEffect spend)
        {
            if (SettledAloneOffForTests || _reportSettledAlone == null || coin.PinnedToRef == null || coin.AlsoPinnedTo is { Count: > 0 } also && also.Any(r => r != coin.PinnedToRef)) return false;
            return _reportSettledAlone.TryGetValue(SpendKey(coin.SmartContractUID, spend.Txid), out var settled) && settled == coin.PinnedToRef;
        }

        /// <summary>
        /// The row a transaction of the report being applied settled, the only one with a pin of it, when it is written on this coin
        /// beside other holders; null otherwise. It is no holder of the coin (settled), and for the coin nothing is written of it: a
        /// read of it as a holder, and the walk of the rows with a pin of the transaction (it, once for each state), find nothing.
        /// </summary>
        private static string? SettledAloneOn(VaultCoinRow coin, BtcCoinEffect spend)
        {
            if (SettledAloneOffForTests || _reportSettledAlone == null || coin.PinnedToRef == null
                || !_reportSettledAlone.TryGetValue(SpendKey(coin.SmartContractUID, spend.Txid), out var settled)) return null;
            return RefsOn(coin).Contains(settled, StringComparer.Ordinal) ? settled : null;
        }

        /// <summary>Tests only: each report's first fixed row paid is found both by amount and one by one, and a difference noted.</summary>
        internal static bool CheckFixedByAmountForTests;
        internal static readonly List<string> FixedByAmountMismatchesForTests = new();
        [ThreadStatic] internal static long FixedByAmountChecksForTests;

        /// <summary>Tests only: every coin is looked at as before (<see cref="SettledAloneEarlier"/> never answers).</summary>
        internal static bool SettledAloneOffForTests;

        /// <summary>After a row was settled by <paramref name="txid"/> in the report being applied: noted when it is the only row with a pin of it.</summary>
        private static void NoteSettledInReport(VaultWithdrawalRow row, string? vault, string txid, LiteDatabase? db)
        {
            if (_reportSettledAlone == null || row.State != VaultWithdrawalState.Settled || row.SettledTxid != txid) return;
            var pinnedBy = BtcAttestStore.WithdrawalsPinnedBy(vault ?? "", txid, db);
            if (pinnedBy.Count != 1 || pinnedBy[0].Ref != row.Ref) return;
            var key = SpendKey(vault, txid);
            _reportSettledAlone[key] = row.Ref;
            if (_reportSettledAloneByRef != null) _reportSettledAloneByRef[row.Ref] = (key, txid);
        }

        private static void MarkKeptOpen(string key)
        {
            if (_reportMatches != null && _reportMatches.TryGetValue(key, out var match)) _reportMatches[key] = match with { KeptOpen = true };
        }

        /// <summary><see cref="SpendsOf"/>, once per vault and transaction of the report being applied: its effects do not change.</summary>
        private static (List<string> Inputs, long Sats) ReportSpendsOf(string txid, string vault, IReadOnlyList<BtcCoinEffect> effects)
        {
            if (_reportSpends == null) return SpendsOf(txid, vault, effects);
            // Every vault's and transaction's at once, the first time: worked out for each, a report spending a coin of each of many
            // vaults went through all its effects once per vault. The same inputs, in the same order, and the same sum.
            if (_reportSpends.Count == 0)
                foreach (var group in effects.Where(e => e.IsSpend).GroupBy(e => SpendKey(e.SmartContractUID, e.Txid), StringComparer.Ordinal))
                    _reportSpends[group.Key] = (group.Select(s => s.Outpoint).Distinct(StringComparer.Ordinal).ToList(), group.Sum(s => s.Sats));
            return _reportSpends.TryGetValue(SpendKey(vault, txid), out var spends) ? spends : (new List<string>(), 0); // callers copy the inputs before keeping them
        }

        private static string SpendKey(string? vault, string txid) => $"{vault?.Length ?? -1}:{vault}{txid}";

        /// <summary>The vault's key scripts, read once for the report being applied (<see cref="ReportOpenRows"/>); null outside one.</summary>
        private static HashSet<string>? ReportOwnScripts(string vault, LiteDatabase? db, IReadOnlyList<BtcTxOutput>? outputs = null)
        {
            if (_reportOpenRows == null || string.IsNullOrEmpty(vault)) return null;
            var ofVault = ReportOpenRowsOf(vault, db);
            if (!ofVault.Of(db)) return null;
            return outputs == null ? ofVault.OwnScripts : ofVault.ScriptsFor(outputs);
        }

        /// <summary>The height of the report being applied (<see cref="OnCoinsChanged"/>).</summary>
        [ThreadStatic] private static long _reportHeight;

        /// <summary>The open rows of each vault the report being applied has read (<see cref="OnCoinsChanged"/>); null otherwise.</summary>
        [ThreadStatic] private static Dictionary<string, ReportOpenRows>? _reportOpenRows;

        /// <summary>A withdrawal row was saved whole (<see cref="BtcAttestStore.SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?, bool)"/>): the open rows the report being applied keeps take it as saved.</summary>
        internal static void NoteRowSaved(VaultWithdrawalRow row, LiteDatabase? db)
        {
            // A row noted as settled alone and saved otherwise is not (SettledAloneEarlier).
            if (_reportSettledAloneByRef is { Count: > 0 } byRef && byRef.TryGetValue(row.Ref, out var noted)
                && !(row.State == VaultWithdrawalState.Settled && row.SettledTxid == noted.Txid))
            {
                byRef.Remove(row.Ref);
                _reportSettledAlone?.Remove(noted.Key);
            }
            // Nor is a row alone with a pin of a transaction once another row saved has one.
            if (_reportSettledAlone is { Count: > 0 } alone)
                foreach (var pin in row.Pins)
                    if (alone.TryGetValue(SpendKey(row.SmartContractUID, pin.Txid), out var settledRef) && settledRef != row.Ref)
                    {
                        alone.Remove(SpendKey(row.SmartContractUID, pin.Txid));
                        _reportSettledAloneByRef?.Remove(settledRef);
                    }
            if (_reportOpenRows == null || _reportOpenRowsByVault == null || _reportOpenRows.Count == 0) return;
            // Only to the vault the row is of, as the store matches vaults (its collation): offered to every vault read so far, each
            // save of a report spending coins of many vaults cost every one of them. A row of another vault is in none of its rows
            // (a vault's are those the store matches to it), and a row saved to another database changes none of them.
            if ((db ?? BtcAttestStore.Db) is not { } store || string.IsNullOrEmpty(row.SmartContractUID)
                || !_reportOpenRowsByVault.TryGetValue(VaultKeyOf(store, row.SmartContractUID), out var ofVault)) return;
            foreach (var open in ofVault) open.RowSaved(row, db);
        }

        /// <summary>The open rows the report being applied keeps for this vault, read when first needed.</summary>
        private static ReportOpenRows ReportOpenRowsOf(string vault, LiteDatabase? db)
        {
            if (_reportOpenRows!.TryGetValue(vault, out var ofVault)) return ofVault;
            _reportOpenRows[vault] = ofVault = new ReportOpenRows(vault, db, _reportHeight);
            if (_reportOpenRowsByVault != null && (db ?? BtcAttestStore.Db) is { } store)
            {
                var key = VaultKeyOf(store, vault);
                if (!_reportOpenRowsByVault.TryGetValue(key, out var same)) _reportOpenRowsByVault[key] = same = new List<ReportOpenRows>();
                same.Add(ofVault);
            }
            return ofVault;
        }

        /// <summary>The same for every spelling the store takes for one vault (its collation: equal sort keys, equal UIDs).</summary>
        private static string VaultKeyOf(LiteDatabase store, string uid) =>
            Convert.ToBase64String(store.Collation.Culture.CompareInfo.GetSortKey(uid, store.Collation.SortOptions).KeyData);

        /// <summary><see cref="_reportOpenRows"/> by <see cref="VaultKeyOf"/>.</summary>
        [ThreadStatic] private static Dictionary<string, List<ReportOpenRows>>? _reportOpenRowsByVault;

        /// <summary>Withdrawal rows were written some other way (<see cref="BtcAttestStore.SaveWaitingReasons"/>): the open rows the report being applied keeps are read again.</summary>
        internal static void NoteRowsWritten()
        {
            _reportSettledAlone?.Clear();
            _reportSettledAloneByRef?.Clear();
            if (_reportOpenRows == null) return;
            foreach (var open in _reportOpenRows.Values) open.Drop();
        }

        /// <summary>
        /// A spend the chain had not fixed, of a vault's coin, that no pinned transaction answers: it pays the open
        /// withdrawal or exit part of the vault it matches, the oldest first and those held for their own last, or is kept for one that comes later. True when
        /// it settled one. Nothing happens below the height, for a spend-only event (no outputs to read), or for a transaction that
        /// spends coins of several vaults (<see cref="ReportCloses.IsOfSeveralVaults"/>).
        /// </summary>
        /// <paramref name="unmatched"/>: the transactions of this report an earlier coin matched to no open row, each with the
        /// store's write count after it was kept. A later coin of one of them, with nothing
        /// written since, would match the same rows to the same outputs and find the same kept payment, so it is not matched
        /// again: each coin of a release used to read and sort every open withdrawal of its vault once more.
        private static bool AttributeSpend(VaultCoinRow coin, BtcCoinEffect spend, IReadOnlyList<BtcCoinEffect> effects, Transaction report, long vfxHeight, LiteDatabase? db,
            Dictionary<string, long>? unmatched = null)
        {
            if (!BtcAttestRules.PaysByDestination(vfxHeight) || spend.Outputs == null || _reportCloses?.IsOfSeveralVaults(spend.Txid, effects) == true) return false;
            var vault = coin.SmartContractUID;
            // One transaction pays one: an earlier coin of this transaction settled a row already.
            if (PaidAlready(vault, spend.Txid, db)) return true;
            var key = vault + "|" + spend.Txid;
            // The report applies synchronously. A rollback elsewhere must not make a
            // second coin pay to match the same transaction again.
            long Writes() => (ReportBudgeted(vfxHeight, db) ? BtcAttestStore.WritesOnThisThread : BtcAttestStore.WritesVersion) - NotedAgain;
            if (unmatched != null && unmatched.TryGetValue(key, out var keptAt) && keptAt == Writes()) return false;
            var (inputs, inputSats) = ReportSpendsOf(spend.Txid, vault, effects);
            bool? inPlaceOfAnother = null;
            IEnumerable<VaultWithdrawalRow> open;
            HashSet<string>? ownScripts = null;
            ReportOpenRows? rowsOfVault = null;
            ReportMatch? before = null;
            VaultShortfall? figure = null;
            // From Globals.WithdrawalMatchBudgetHeight, once the report's budget is spent the transaction is matched to the vault's
            // fixed rows only (and exit parts), counted still: a waiting row it pays is settled by the passes after the report, which
            // match it to the kept payment (ReportBudget), but a fixed one would be paid again by its own transaction.
            var fixedOnly = ReportBudgetSpent(vfxHeight, db);
            var figures = PaymentIndexOffForTests ? null : PaymentOutputs.Of(spend.Outputs, inputSats); // worked out once for the transaction
            // No open row it could pay: nothing is matched, and the vault's figures are not read for it.
            var noneItCouldPay = false;
            if (_reportOpenRows == null)
                open = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Waiting, db).Concat(BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned, db))
                    .Concat(HeldRows(vault, vfxHeight, db)).Where(r => !IsAsClosed(r, vfxHeight, db))
                    .OrderBy(r => r.RequestVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal);
            else
            {
                // The vault's open rows and scripts, read once for the report (ReportOpenRows).
                rowsOfVault = ReportOpenRowsOf(vault, db);
                if (!PaymentAmountsOffForTests && !PaymentIndexOffForTests && !rowsOfVault.AnyItCouldPay(spend.Outputs, fixedOnly))
                {
                    noneItCouldPay = true;
                    open = Array.Empty<VaultWithdrawalRow>();
                }
                else
                {
                    WriteNewPayments();
                    // Matched before in this report to every row it could pay, and none took it: of those rows only the ones saved since
                    // can answer otherwise now, as long as the vault's figures are as they were (a waiting row's share is worked out from
                    // them). A fixed row keeps the share it was fixed with, so its answer does not move with the figures: when they have
                    // moved, every waiting row is matched again but of the fixed ones only those saved since. Once the budget is spent it
                    // stays spent for the report, and only fixed rows are matched: the figures are not read for them.
                    bool Replaces() => inPlaceOfAnother ??= ReplacesPayment(vault, spend.Txid, vfxHeight, db);
                    Func<bool>? replaces = vfxHeight >= Globals.SignedPaymentSettlesHeight ? Replaces : null;
                    ReportMatch? sameRows = null;
                    if (!PaymentAmountsOffForTests && !PaymentIndexOffForTests && _reportMatches != null && _reportMatches.TryGetValue(key, out var earlier) && rowsOfVault.Read
                        && earlier.Generation == rowsOfVault.Generation && replaces?.Invoke() != true)
                        sameRows = earlier;
                    if (sameRows == null)
                    {
                        open = fixedOnly ? rowsOfVault.FixedItCouldPay(spend.Outputs, null, figures, replaces)
                            : rowsOfVault.ThoseItCouldPay(spend.Outputs, null, figures, replaces);
                        if (CheckFixedByAmountForTests && figures != null)
                        {
                            // The first fixed row paid, found by amount and by trying every fixed row at the address: the same, or noted.
                            string? FirstPaid(IEnumerable<VaultWithdrawalRow> rows) =>
                                rows.Where(r => r.State == VaultWithdrawalState.Pinned).FirstOrDefault(r =>
                                    PaidOutput(r, spend.Outputs, inputSats, vfxHeight, db, ownScripts) != null
                                    || PaidInPlaceOfAnother(r, spend.Txid, spend.Outputs, inputSats, vfxHeight, db, ownScripts, ref inPlaceOfAnother) != null)?.Ref;
                            var byAmount = FirstPaid(open);
                            var walkedBefore = RowsWalkedForTests;
                            var oneByOne = FirstPaid(rowsOfVault.FixedItCouldPay(spend.Outputs));
                            RowsWalkedForTests = walkedBefore; // the check's own walk is not the report's
                            FixedByAmountChecksForTests++;
                            if (byAmount != oneByOne) FixedByAmountMismatchesForTests.Add($"{spend.Txid}: {byAmount} by amount, {oneByOne} one by one");
                        }
                    }
                    else
                    {
                        var savedSince = rowsOfVault.SavedSince(sameRows.Stamp);
                        if (fixedOnly)
                        {
                            before = sameRows;
                            open = rowsOfVault.FixedItCouldPay(spend.Outputs, savedSince);
                        }
                        // Only a waiting row can change its answer with the shortfall. If none used it,
                        // only saved rows can now need it. Otherwise include the latest holds before
                        // comparing, including which payments they await, and reuse that figure below.
                        else if (sameRows.Figure == null || sameRows.Figure == (figure = ShortfallOf(vault, vfxHeight, db)))
                        {
                            before = sameRows;
                            open = rowsOfVault.ThoseItCouldPay(spend.Outputs, savedSince);
                        }
                        else open = rowsOfVault.WaitingAndFixedAmong(spend.Outputs, savedSince);
                    }
                }
            }
            int countedFixed = 0;
            int? totalFixed = null;
            // A hold can name this very spend. Keep that one answer until the decision to save it.
            (VaultPaymentRow? Row, long Version)? current = null;
            Func<VaultWithdrawalRow, VaultPaymentRow?>? readForHold = null;
            VaultPaymentRow? ReadForHold(VaultWithdrawalRow held)
            {
                var version = BtcAttestStore.WritesVersion;
                var payment = BtcAttestStore.Payment(held.HeldForTxid ?? "", held.SmartContractUID, db);
                if (held.HeldForTxid == spend.Txid && held.SmartContractUID == vault) current = (payment, version);
                return payment;
            }

            bool HasPayment(VaultWithdrawalRow candidate) =>
                rowsOfVault != null && !PaymentIndexOffForTests && rowsOfVault.Of(db)
                    ? rowsOfVault.HasOwnPayment(candidate, readForHold ??= ReadForHold) : ItsPaymentIsKept(candidate, vfxHeight, db);

            void CountSkippedBefore(VaultWithdrawalRow? row, bool deciding = false)
            {
                if (noneItCouldPay || figures == null || rowsOfVault == null || vfxHeight < Globals.SignedPaymentSettlesHeight
                    || !ReportBudgeted(vfxHeight, db) || inPlaceOfAnother == false) return;
                var total = totalFixed ??= rowsOfVault.FixedCount(figures, null);
                if (total == countedFixed) return;
                // Away from the boundary a full count can wait until a row is paid or the search ends.
                if (deciding && _reportBudget!.Used + (long)total - countedFixed < (ReportBudgetForTests ?? PinCoinReadBudget)) return;
                if (row != null && HasPayment(row)) row = null; // these come after all fixed rows
                var through = row == null ? total : rowsOfVault.FixedCount(figures, row);
                if (through == countedFixed || !(inPlaceOfAnother ??= ReplacesPayment(vault, spend.Txid, vfxHeight, db))) return;
                ChargeReport(vfxHeight, db, through - countedFixed);
                countedFixed = through;
            }

            long? leftTheVault = null; // read for the first row the transaction could pay
            if (!noneItCouldPay) ChargeReport(vfxHeight, db, PinMatchCharge);
            // Keep request order within each group. A held row with its own payment comes last.
            if (vfxHeight >= Globals.SignedPaymentSettlesHeight)
                open = open.OrderBy(HasPayment);
            foreach (var row in open)
            {
                // The report may run out of room within a payment. A fixed or held row must still be tried.
                if (row.State == VaultWithdrawalState.Waiting)
                {
                    if (ReportBudgetSpent(vfxHeight, db)) continue;
                    CountSkippedBefore(row, deciding: true);
                    if (ReportBudgetSpent(vfxHeight, db)) continue;
                }
                ChargeReport(vfxHeight, db, 1); // each open row it is tried on
                // A row whose destination the transaction does not pay is never matched: its share is not worked out (the
                // row is not saved, so the share it would have had is nowhere).
                if (!(figures?.CouldPay(row) ?? CouldPay(row, spend.Outputs))) continue;
                RowsMatchedForTests++;
                ownScripts ??= rowsOfVault?.ScriptsFor(spend.Outputs);
                if (SharesShortfall(row, vfxHeight))
                    ShareOfWaiting(row, leftTheVault ??= CountedAsLost(vault, spend.Txid, inputSats, spend.Outputs, vfxHeight, db, ownScripts, figures), vfxHeight, db, ref figure);
                var paid = PaidOutput(row, spend.Outputs, inputSats, vfxHeight, db, ownScripts)
                    ?? PaidInPlaceOfAnother(row, spend.Txid, spend.Outputs, inputSats, vfxHeight, db, ownScripts, ref inPlaceOfAnother);
                if (paid == null)
                {
                    if (row.State == VaultWithdrawalState.Pinned) countedFixed++;
                    continue;
                }
                CountSkippedBefore(row);
                _reportMatches?.Remove(key);
                SettleByPayment(row, spend.Txid, spend.TxHex ?? "", inputs.ToList(), inputSats, spend.Outputs, paid, report, vfxHeight, db);
                NoteSettledInReport(row, vault, spend.Txid, db);
                return true;
            }
            CountSkippedBefore(null);
            // No row took it: what it was matched against, for a later coin of it in this report.
            var keptAlready = before?.KeptOpen == true;
            if (!noneItCouldPay && rowsOfVault is { Read: true } && _reportMatches != null)
                _reportMatches[key] = new ReportMatch(rowsOfVault.Generation, rowsOfVault.Stamp, figure, keptAlready);
            if (keptAlready)
            {
                // Kept, and open, since an earlier coin of it in this report: as reading it again would find it.
                if (unmatched != null) unmatched[key] = Writes();
                return false;
            }

            // Kept, or found kept and open, by an earlier coin of it in this report: reading it again (the whole transaction) would find
            // it so. With the vault's figures changed since (a void on a short vault) the match memo above does not answer.
            if (_reportKept != null && _reportKept.Contains(key))
            {
                MarkKeptOpen(key);
                if (unmatched != null) unmatched[key] = Writes();
                return false;
            }
            _reportKept?.Add(key); // kept below, or found kept and open
            if (ReportBudgeted(vfxHeight, db)) rowsOfVault?.NoteKept(spend.Outputs);
            var kept = current is { } read && read.Version == BtcAttestStore.WritesVersion
                ? read.Row : BtcAttestStore.Payment(spend.Txid, vault, db);
            if (kept != null)
            {
                // Confirmed again after a Bitcoin rewind dropped it: claimable again, as of this confirmation.
                if (!kept.Dropped)
                {
                    MarkKeptOpen(key);
                    if (unmatched != null) unmatched[key] = Writes();
                    return false;
                }
                WriteNewPayments();
                var wasSeenAt = kept.SeenAtVfxHeight;
                kept.Dropped = false;
                // What had claimed it was settled by another payment since, or this one would have settled that again: it is free for whom it was signed for.
                if (vfxHeight >= Globals.PaymentsOnOtherCoinsHeight) kept.ClaimedByRef = null;
                kept.BitcoinHeight = spend.BitcoinHeight;
                kept.SeenAtVfxHeight = vfxHeight;
                kept.ReportHash = report?.Hash;
                kept.ReportTimestamp = report?.Timestamp ?? 0;
                BtcAttestStore.SavePayment(kept, db, new BtcAttestStore.PaymentWas(false, wasSeenAt));
                HoldOnFor(kept, vfxHeight, db);
                MarkKeptOpen(key);
                if (unmatched != null) unmatched[key] = Writes();
                return false;
            }
            ChargeReport(vfxHeight, db, 1 + spend.Outputs.Count + inputs.Count); // from Globals.WithdrawalMatchBudgetHeight, its size (SizeOf)
            kept = new VaultPaymentRow
            {
                Txid = spend.Txid, SmartContractUID = vault, TxHex = spend.TxHex ?? "", Inputs = inputs.ToList(), InputSats = inputSats,
                Outputs = spend.Outputs.Select(o => new BtcTxOutput { ScriptHex = o.ScriptHex, Sats = o.Sats }).ToList(),
                BitcoinHeight = spend.BitcoinHeight, SeenAtVfxHeight = vfxHeight, ReportHash = report?.Hash, ReportTimestamp = report?.Timestamp ?? 0,
            };
            // None was kept (read above).
            if (_reportNewPayments is { } together)
            {
                together.Add(kept);
                if (together.Full) WriteNewPayments();
            }
            else BtcAttestStore.SavePayment(kept, db, new BtcAttestStore.PaymentWas(true, 0));
            HoldOnFor(kept, vfxHeight, db);
            MarkKeptOpen(key);
            if (unmatched != null) unmatched[key] = Writes();
            SCLogUtility.Log($"Vault {vault}: Bitcoin transaction {spend.Txid} spent its coins and paid nothing open on it; kept for a request or exit part for what it paid, for {BtcAttestRules.RememberedPaymentBlocks} blocks.", "BtcWithdrawals.AttributeSpend()");
            return false;
        }

        /// <summary>
        /// From <see cref="Globals.VaultShortfallSharedFromStartHeight"/>, a waiting row is matched to a payment with the
        /// share of its vault's shortfall it has now, as it would be fixed: nothing has worked its share out yet, and
        /// held to its whole amount it would not take the payment made for it, and would be fixed and paid again. A
        /// fixed row keeps the share it was fixed with. Below the height nothing changes. The payment being matched has
        /// left the vault and settled nothing yet (<paramref name="leftTheVaultSats"/>): it is not counted as part of the
        /// shortfall, or a payment smaller than the row is owed would look like enough.
        /// </summary>
        /// <paramref name="figure"/> is the vault's figures, read on the first row that needs them and kept by the caller for
        /// the rows after it: the same as reading them for each row, as nothing is written in between.
        private static void ShareOfWaiting(VaultWithdrawalRow row, long leftTheVaultSats, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure)
        {
            if (SharesShortfall(row, vfxHeight))
                row.ShortfallShareSats = ShareLeftUnpaid(row, figure ??= ShortfallOf(row.SmartContractUID, vfxHeight, db), leftTheVaultSats);
        }

        private static bool SharesShortfall(VaultWithdrawalRow row, long vfxHeight) =>
            vfxHeight >= Globals.VaultShortfallSharedFromStartHeight && row.State == VaultWithdrawalState.Waiting && !row.IsSweep;

        /// <summary>What a transaction took out of a vault: the coins it spent less what it paid back to an address of the vault.</summary>
        internal static long LeftTheVault(string vault, long inputSats, IReadOnlyList<BtcTxOutput>? outputs, LiteDatabase? db, HashSet<string>? ownScripts = null)
        {
            if (outputs == null || outputs.Count == 0) return Math.Max(0, inputSats);
            if (outputs.Count == 1 && ownScripts == null)
                return Math.Max(0, inputSats - (OwnOutput(vault, outputs[0].ScriptHex, db ?? BtcAttestStore.Db) ? outputs[0].Sats : 0));
            var scripts = ownScripts ?? OutputScripts(vault, outputs, db);
            return Math.Max(0, inputSats - outputs.Where(o => scripts.Contains(o.ScriptHex ?? "")).Sum(o => o.Sats));
        }

        /// <summary>
        /// A waiting row takes the payment a transaction already made for its destination and amount, if the vault has one
        /// kept and still claimable: settled by it, nothing fixed. True when it did.
        /// </summary>
        /// <remarks><paramref name="evenIfSpent"/>: matched though the block's budget is spent (still counted), for the parts of an exit tried in full (TryPinExit).</remarks>
        private static bool ClaimRememberedPayment(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, ref VaultShortfall? figure, bool evenIfSpent = false)
        {
            if (!BtcAttestRules.PaysByDestination(vfxHeight) || row.State != VaultWithdrawalState.Waiting || row.IsSweep || string.IsNullOrEmpty(row.DestinationScriptHex)) return false;
            // The vault's figures are read once (the caller keeps them): nothing is written until a payment pays the row.
            // A payment none of whose outputs pays the row's destination is never matched to it, and its share against the
            // payment is not worked out; the share the row is left with is the one the last payment looked at gives it.
            // From Globals.WithdrawalMatchBudgetHeight matching counts for the block's budget, and once it is spent none is matched
            // (the caller holds the row back: MatchHeldBack).
            var budgeted = MatchBudgeted(vfxHeight, db);
            if (budgeted && !evenIfSpent && MatchSpent(row.SmartContractUID, vfxHeight, db)) return false;
            if (budgeted) ClaimsMatchedForTests++;
            if (_chargingCloses && (budgeted || MatchCountedOutsidePass(vfxHeight, db)))
            {
                // The same rule for expiry, cancellation and each waiting part of a cancelled exit.
                // No payment in the window means no match to build and no key history to read.
                if (!HasRememberedPayment(row, vfxHeight, db))
                {
                    ChargeMatch(row.SmartContractUID, PinMatchCharge);
                    return false;
                }
                ChargeVaultKeys(row.SmartContractUID, vfxHeight, db);
            }
            // A large vault's row: matched at its vault's turn, and between turns to the payments written since (from the height).
            if (IsLargeVault(row.SmartContractUID, vfxHeight, db)) return ClaimOnLargeVault(row, vfxHeight, db, ref figure, budgeted || MatchCountedOutsidePass(vfxHeight, db));
            var set = PaymentsSeenSince(row.SmartContractUID, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, vfxHeight, db);
            // What matching this row reads of them: the views of its destination (KeptPaymentsCache.Reduced), the same answers as whole ones.
            var ownScripts = set.PaymentCount == 0 ? null : OwnScriptsOf(row.SmartContractUID, db);
            var kept = ownScripts == null ? new List<VaultPaymentRow>()
                : KeptPaymentsCache.Reduced(set, row.DestinationScriptHex!, ownScripts);
            if (CheckKeptAgainstStoreForTests) CheckKeptAgainstStore(row, kept, vfxHeight, db);
            if (budgeted || MatchCountedOutsidePass(vfxHeight, db))
            {
                // A close shares the window across passes and ordinary cancels in the same block.
                var seenFrom = vfxHeight - BtcAttestRules.RememberedPaymentBlocks;
                ChargePaymentsRead(row.SmartContractUID, $"{seenFrom}|{row.SmartContractUID}", SizeOf(set), budgeted);
                ChargeMatch(row.SmartContractUID, PinMatchCharge + OpenPaymentsCharge(row, kept, db));
            }
            if (!PaymentIndexOffForTests) return ClaimRememberedPaymentIndexed(row, kept, vfxHeight, db, ownScripts, ref figure);
            VaultPaymentRow? lastPassedOver = null;
            foreach (var payment in kept
                         .Where(p => p.ClaimedByRef == null && !p.Dropped)
                         .OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal))
            {
                PaymentsLookedAtForTests++;
                if (!CouldPay(row, payment.Outputs)) { lastPassedOver = payment; continue; }
                lastPassedOver = null;
                ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db), vfxHeight, db, ref figure);
                var paid = PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db);
                if (paid == null || !ClaimableNow(payment, row, vfxHeight, db)) continue;
                var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
                // The row is settled: what a retry pass kept of its vault is not read again (of other vaults, see SettleInPass).
                SettleInPass(row, db, () =>
                {
                    ClaimKept(row, payment, paid, report, vfxHeight, db);
                });
                return true;
            }
            if (lastPassedOver != null)
                ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, lastPassedOver.Txid, lastPassedOver.InputSats, lastPassedOver.Outputs, vfxHeight, db), vfxHeight, db, ref figure);
            return false;
        }

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: what matching one waiting row to the vault's kept payments counts for the block's
        /// budget besides one for each open kept payment to its address (<see cref="OpenPaymentsTo"/>), the payments matching it may
        /// go through one by one. The same on every node, whichever way a node finds the payment.
        /// </summary>
        public const int PinMatchCharge = 4;

        /// <summary>Whether matching counts for the block's budget now: from the height, with the block's budget open, in a pass of its apply.</summary>
        private static bool MatchBudgeted(long vfxHeight, LiteDatabase? db) =>
            vfxHeight >= Globals.WithdrawalMatchBudgetHeight && vfxHeight >= Globals.CoinsInValueOrderHeight && vfxHeight >= Globals.VaultPinBudgetHeight
            && _retryReads != null && _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db);

        /// <summary>From Globals.WithdrawalMatchBudgetHeight, outside a pass with the block's budget open (an exit's own routes): matching counts, without holding back.</summary>
        private static bool MatchCountedOutsidePass(long vfxHeight, LiteDatabase? db) =>
            vfxHeight >= Globals.WithdrawalMatchBudgetHeight && vfxHeight >= Globals.CoinsInValueOrderHeight && vfxHeight >= Globals.VaultPinBudgetHeight
            && _retryReads == null && _pinBudget is { } budget && budget.Height == vfxHeight && ReferenceEquals(budget.Db, db);

        /// <summary>
        /// Whether a waiting row is held back before it is matched to the vault's kept payments (from Globals.WithdrawalMatchBudgetHeight,
        /// the block's budget spent): it waits with <see cref="PinBudgetWaitingReason"/> and is tried first at the next block's start.
        /// </summary>
        private static bool MatchHeldBack(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db) =>
            MatchBudgeted(vfxHeight, db) && MatchSpent(row.SmartContractUID, vfxHeight, db) && BtcAttestRules.PaysByDestination(vfxHeight)
            && row.State == VaultWithdrawalState.Waiting && !row.IsSweep && !string.IsNullOrEmpty(row.DestinationScriptHex)
            || HeldForVaultTurn(row, vfxHeight, db); // a large vault's row without a standing mark: at its vault's turn

        /// <summary>
        /// A waiting row takes a kept payment that pays it: the payment is claimed by it and settles it. One matched as a view
        /// (KeptPaymentsCache) is read whole again first: what is written, and what the settlement records, is the payment whole.
        /// </summary>
        private static void ClaimKept(VaultWithdrawalRow row, VaultPaymentRow payment, BtcTxOutput paid, Transaction? report, long vfxHeight, LiteDatabase? db)
        {
            var whole = payment;
            if (payment.IsMatchingView)
            {
                whole = BtcAttestStore.Payment(payment.Txid, payment.SmartContractUID, db)
                    ?? throw new System.IO.IOException($"Kept payment {payment.Id} matched to withdrawal {row.Ref} is gone from the store.");
                paid = KeptPaymentsCache.WholeOutputOf(payment, whole, paid);
            }
            whole.ClaimedByRef = row.Ref;
            // Read whole from the store just now when matched as a view; otherwise as read: its sizes and when it was seen are as stored.
            BtcAttestStore.SavePayment(whole, db, payment.IsMatchingView ? new BtcAttestStore.PaymentWas(false, whole.SeenAtVfxHeight) : null);
            if (payment.IsMatchingView)
            {
                // SavePayment charges the growth against the old reference. Then update the pass's view and any detached copy.
                payment.ClaimedByRef = row.Ref;
                KeptPaymentsCache.NoteClaimed(payment);
            }
            SettleByPayment(row, whole.Txid, whole.TxHex, whole.Inputs, whole.InputSats, whole.Outputs, paid, report, vfxHeight, db);
        }

        /// <summary>
        /// What reading a vault's kept payments counts for the vault's share of the block's budget (<see cref="ChargeMatch"/>): one for
        /// each payment, and one for each <see cref="OutputsPerUnit"/> items (the larger of the item and transaction-byte counts), however
        /// many. A read larger than the share spends it, and the vault's rows after it wait for the next block (MatchHeldBack);
        /// the block counts the full read even when it exceeds the vault's share.
        /// </summary>
        private static int SizeOf(KeptPaymentsCache.KeptSet kept) =>
            (int)Math.Min(kept.PaymentCount + (kept.Items + OutputsPerUnit - 1) / OutputsPerUnit, int.MaxValue); // as read whole

        /// <summary>
        /// How many outputs (or coins) of kept payments read count as one unit of the block's budget (<see cref="SizeOf"/>). Measured in
        /// a Release build with nothing kept in memory, a vault's kept payments are read from the store at about 2.5 µs an output: at
        /// 16 outputs a unit, the block's whole budget stands for about 800,000 outputs, some 2 s of reads, when every vault's read is
        /// within its share. A vault's read larger than its share is still made once in the block (its first row is tried in full).
        /// </summary>
        public const int OutputsPerUnit = 16;

        /// <summary>The open kept payments that pay the row's destination at least dust: what the budget counts for matching it.</summary>
        private static int OpenPaymentsTo(VaultWithdrawalRow row, List<VaultPaymentRow> kept, LiteDatabase? db)
        {
            if (PaymentIndexOffForTests) return kept.Count(p => p.ClaimedByRef == null && !p.Dropped && CouldPay(row, p.Outputs));
            return IndexOf(kept, RetryReadsOf(row.SmartContractUID, db)).OpenTo(row.DestinationScriptHex!);
        }

        /// <summary>
        /// The vault's kept payments in the order a row is matched to them (Bitcoin height, then transaction), and those of each
        /// destination they pay at least dust (<see cref="PaymentOutputs"/>): worked out once for the list read (once per pass).
        /// </summary>
        /// <summary>
        /// The kept payments put by destination (<see cref="KeptPaymentsByDestination"/>) for <paramref name="kept"/>: the pass's, or the
        /// one made for this same list while no kept payment has been written since (KeptPaymentsCache.WritesVersion), or made now. A
        /// block's matching gets one list a vault (KeptPaymentsCache), so the rows closed at a vault's turn, each a write that starts
        /// the pass's reads again, put its payments by destination once, not once a row. Every claim through it is a write, after
        /// which it is made again; what it answers is what one made now answers.
        /// </summary>
        private static KeptPaymentsByDestination IndexOf(List<VaultPaymentRow> kept, VaultReads? reads)
        {
            if (reads?.PaymentsByDestination is { } known && ReferenceEquals(known.Source, kept)) return known;
            var version = KeptPaymentsCache.WritesVersion;
            var indexes = _indexes ??= new System.Runtime.CompilerServices.ConditionalWeakTable<List<VaultPaymentRow>, KeptPaymentsByDestination>();
            if (!indexes.TryGetValue(kept, out var index) || index.Version != version)
            {
                index = KeptPaymentsByDestination.Of(kept);
                index.Version = version;
                indexes.AddOrUpdate(kept, index);
                IndexBuildsForTests++;
            }
            if (reads != null) reads.PaymentsByDestination = index;
            return index;
        }

        /// <summary>Of this thread (what is made is filled in as it is asked), held weakly by the list.</summary>
        [ThreadStatic] private static System.Runtime.CompilerServices.ConditionalWeakTable<List<VaultPaymentRow>, KeptPaymentsByDestination>? _indexes;

        /// <summary>Tests only: how many times kept payments were put by destination, on this thread.</summary>
        [ThreadStatic] internal static long IndexBuildsForTests;

        private sealed class KeptPaymentsByDestination
        {
            public long Version;
            public IReadOnlyList<VaultPaymentRow> Source = Array.Empty<VaultPaymentRow>();
            public List<VaultPaymentRow> Ordered = new();
            public Dictionary<string, List<int>> ByDestination = new(StringComparer.OrdinalIgnoreCase);

            public static KeptPaymentsByDestination Of(List<VaultPaymentRow> kept)
            {
                var made = new KeptPaymentsByDestination { Source = kept };
                made.Ordered = kept.Where(p => p.ClaimedByRef == null && !p.Dropped).OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal).ToList();
                for (var i = 0; i < made.Ordered.Count; i++)
                {
                    var payment = made.Ordered[i];
                    if (payment.Outputs == null || payment.Outputs.Count == 0) continue;
                    foreach (var destination in PaymentOutputs.Of(payment.Outputs, payment.InputSats).Destinations)
                    {
                        if (!made.ByDestination.TryGetValue(destination, out var at)) made.ByDestination[destination] = at = new List<int>();
                        at.Add(i);
                    }
                }
                return made;
            }

            private readonly Dictionary<string, AmountsAt> _amounts = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, int> _claimedTo = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>The open payments that pay <paramref name="destination"/> at least dust: those put here, less those claimed since through it.</summary>
            public int OpenTo(string destination) =>
                (ByDestination.TryGetValue(destination, out var at) ? at.Count : 0) - _claimedTo.GetValueOrDefault(destination);

            /// <summary>A payment put here was claimed (every claim in a pass goes through here: <see cref="ClaimRememberedPayment"/>).</summary>
            public void Claimed(VaultPaymentRow payment)
            {
                if (payment.Outputs == null || payment.Outputs.Count == 0) return;
                foreach (var destination in PaymentOutputs.Of(payment.Outputs, payment.InputSats).Destinations)
                    _claimedTo[destination] = _claimedTo.GetValueOrDefault(destination) + 1;
            }

            /// <summary>What the payments to one destination pay it (<see cref="AmountsAt"/>), worked out the first time it is asked.</summary>
            public AmountsAt AmountsTo(string destination)
            {
                if (_amounts.TryGetValue(destination, out var known)) return known;
                return _amounts[destination] = AmountsAt.Of(this, destination);
            }
        }

        /// <summary>
        /// The outputs the kept payments pay one destination at least dust with, by amount paid (the output and the payment's fee,
        /// what <see cref="PaidOutput"/> holds against a row's amount), and for any range of amounts the first payment, in matching
        /// order, that pays one in it. A payment with a fee that cannot be read pays nobody and is left out. A payment found claimed
        /// since is taken out.
        /// </summary>
        private sealed class AmountsAt
        {
            private long[] _amount = Array.Empty<long>();
            private int[] _payment = Array.Empty<int>();
            private int[] _tree = Array.Empty<int>(); // the least payment of each span of amounts
            private int _size;
            private readonly Dictionary<int, List<int>> _ofPayment = new();

            public static AmountsAt Of(KeptPaymentsByDestination kept, string destination)
            {
                var made = new AmountsAt();
                var points = new List<(long Amount, int Payment)>();
                if (kept.ByDestination.TryGetValue(destination, out var positions))
                    foreach (var at in positions)
                    {
                        var payment = kept.Ordered[at];
                        foreach (var (amount, _) in PaymentOutputs.Of(payment.Outputs, payment.InputSats).AmountsTo(destination)) points.Add((amount, at));
                    }
                points.Sort((a, b) => a.Amount != b.Amount ? a.Amount.CompareTo(b.Amount) : a.Payment.CompareTo(b.Payment));
                made._amount = points.Select(p => p.Amount).ToArray();
                made._payment = points.Select(p => p.Payment).ToArray();
                for (var i = 0; i < points.Count; i++)
                {
                    if (!made._ofPayment.TryGetValue(points[i].Payment, out var list)) made._ofPayment[points[i].Payment] = list = new List<int>();
                    list.Add(i);
                }
                made._size = 1;
                while (made._size < Math.Max(1, points.Count)) made._size <<= 1;
                made._tree = Enumerable.Repeat(int.MaxValue, 2 * made._size).ToArray();
                for (var i = 0; i < points.Count; i++) made._tree[made._size + i] = points[i].Payment;
                for (var i = made._size - 1; i > 0; i--) made._tree[i] = Math.Min(made._tree[2 * i], made._tree[2 * i + 1]);
                return made;
            }

            /// <summary>The first payment that pays an amount from <paramref name="lowest"/> to <paramref name="highest"/>, or -1.</summary>
            public int FirstPaying(long lowest, long highest)
            {
                int from = LowerBound(lowest), to = LowerBound(highest == long.MaxValue ? long.MaxValue : highest + 1); // [from, to)
                var best = int.MaxValue;
                for (int l = from + _size, r = to + _size; l < r; l >>= 1, r >>= 1)
                {
                    if ((l & 1) == 1) best = Math.Min(best, _tree[l++]);
                    if ((r & 1) == 1) best = Math.Min(best, _tree[--r]);
                }
                return best == int.MaxValue ? -1 : best;
            }

            /// <summary>A payment claimed since: none of its amounts is found again.</summary>
            public void TakeOut(int payment)
            {
                if (!_ofPayment.Remove(payment, out var points)) return;
                foreach (var point in points)
                    for (var i = point + _size; i > 0; i >>= 1)
                        _tree[i] = i >= _size ? int.MaxValue : Math.Min(_tree[2 * i], _tree[2 * i + 1]);
            }

            private int LowerBound(long amount)
            {
                int from = 0, to = _amount.Length;
                while (from < to)
                {
                    var middle = (from + to) / 2;
                    if (_amount[middle] < amount) from = middle + 1; else to = middle;
                }
                return from;
            }
        }

        /// <summary>
        /// <see cref="ClaimRememberedPayment"/> on the vault's kept payments put by destination once (<see cref="KeptPaymentsByDestination"/>):
        /// only those that pay the row's destination are matched to it, in the same order, and its share is worked out against each
        /// as before; one that pays its destination nothing was passed over with no work, but for its share when it is the last
        /// of all, which is worked out against it as before. Matched to every kept payment and each of its outputs, every waiting
        /// request cost the vault's payments times their outputs at every retry. Not counted for the block's budget, as before.
        /// </summary>
        private static bool ClaimRememberedPaymentIndexed(VaultWithdrawalRow row, List<VaultPaymentRow> kept, long vfxHeight, LiteDatabase? db,
            HashSet<string>? ownScripts, ref VaultShortfall? figure)
        {
            var reads = RetryReadsOf(row.SmartContractUID, db);
            var index = IndexOf(kept, reads);
            static bool Open(VaultPaymentRow p) => p.ClaimedByRef == null && !p.Dropped;
            if (!PaymentAmountsOffForTests && ClaimByAmount(row, index, vfxHeight, db, ownScripts, ref figure) is { } byAmount) return byAmount;
            if (index.ByDestination.TryGetValue(row.DestinationScriptHex!, out var positions))
                foreach (var at in positions)
                {
                    var payment = index.Ordered[at];
                    if (!Open(payment)) continue;
                    PaymentsLookedAtForTests++;
                    var outputs = PaymentOutputs.Of(payment.Outputs!, payment.InputSats);
                    ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db, ownScripts, outputs), vfxHeight, db, ref figure);
                    var paid = outputs.Paid(row, payment.Outputs!, vfxHeight, db, ownScripts);
                    if (paid == null) continue;
                    if (!ClaimableNow(payment, row, vfxHeight, db)) { index.Claimed(payment); continue; }
                    var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
                    index.Claimed(payment);
                    SettleInPass(row, db, () =>
                    {
                        ClaimKept(row, payment, paid, report, vfxHeight, db);
                    });
                    return true;
                }
            // The share the row is left with is the one the last payment gives it: worked out already when that one pays its destination.
            var last = index.Ordered.LastOrDefault(Open);
            if (last != null && !PaymentOutputs.Of(last.Outputs ?? new List<BtcTxOutput>(), last.InputSats).CouldPay(row))
                ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, last.Txid, last.InputSats, last.Outputs, vfxHeight, db, ownScripts), vfxHeight, db, ref figure);
            return false;
        }

        /// <summary>
        /// Tests only: every answer of <see cref="ClaimByAmount"/> is compared with going through the payments one by one, each with
        /// the share it gives the row and output by output, as before; the row is left as it was. Never on a node.
        /// </summary>
        internal static bool CheckClaimByAmountForTests;
        internal static int ClaimByAmountChecksForTests;
        internal static readonly List<string> ClaimByAmountMismatchesForTests = new();

        private static void CheckClaimByAmount(VaultWithdrawalRow row, KeptPaymentsByDestination index, long vfxHeight, LiteDatabase? db, VaultPaymentRow? chose, BtcTxOutput? output)
        {
            var share = row.ShortfallShareSats;
            VaultShortfall? figure = null;
            (VaultPaymentRow Payment, BtcTxOutput Output)? first = null;
            try
            {
                foreach (var payment in index.Ordered.Where(p => p.ClaimedByRef == null && !p.Dropped))
                {
                    if (!CouldPay(row, payment.Outputs)) continue;
                    ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db), vfxHeight, db, ref figure);
                    var paid = OutputByOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db);
                    if (paid != null) { first = (payment, paid); break; }
                }
            }
            finally { row.ShortfallShareSats = share; }
            ClaimByAmountChecksForTests++;
            if (!ReferenceEquals(first?.Payment, chose) || !ReferenceEquals(first?.Output, output))
                ClaimByAmountMismatchesForTests.Add($"{row.Ref}: by amount {chose?.Txid}/{output?.Sats}, one by one {first?.Payment.Txid}/{first?.Output.Sats}");
        }

        /// <summary>
        /// Tests only: the first kept payment of the row's vault in the window (read from the store) that would settle it now, as
        /// matching one by one finds it, the row left as it was; null when none would. Never on a node.
        /// </summary>
        internal static string? KeptPaymentThatPaysForTests(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db = null)
        {
            if (!BtcAttestRules.PaysByDestination(vfxHeight) || row.State != VaultWithdrawalState.Waiting || row.IsSweep || string.IsNullOrEmpty(row.DestinationScriptHex)) return null;
            var share = row.ShortfallShareSats;
            VaultShortfall? figure = null;
            try
            {
                foreach (var payment in BtcAttestStore.PaymentsOfSeenSince(row.SmartContractUID, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, db)
                             .Where(p => p.ClaimedByRef == null && !p.Dropped).OrderBy(p => p.BitcoinHeight).ThenBy(p => p.Txid, StringComparer.Ordinal))
                {
                    if (!CouldPay(row, payment.Outputs)) continue;
                    ShareOfWaiting(row, CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db), vfxHeight, db, ref figure);
                    if (OutputByOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db) != null) return payment.Txid;
                }
            }
            finally { row.ShortfallShareSats = share; }
            return null;
        }

        /// <summary>
        /// Tests only: every time a row is matched, the views it is matched on are compared with those a read of the store gives now (a
        /// node with nothing kept in memory), field for field. Never on a node.
        /// </summary>
        internal static bool CheckKeptAgainstStoreForTests;
        internal static long KeptChecksForTests;
        internal static readonly List<string> KeptMismatchesForTests = new();

        private static void CheckKeptAgainstStore(VaultWithdrawalRow row, List<VaultPaymentRow> kept, long vfxHeight, LiteDatabase? db)
        {
            static string Text(IEnumerable<VaultPaymentRow> views) => string.Join("\n", views.Select(p =>
                $"{p.Id}|{p.InputSats}|{p.BitcoinHeight}|{p.SeenAtVfxHeight}|{p.ClaimedByRef}|{p.Dropped}|{p.WholeOutputCount}|{p.WholeInputCount}|{string.Join(",", p.WholePlaces ?? Array.Empty<int>())}|"
                + string.Join(",", p.Outputs.Select(o => $"{o.Sats}:{o.ScriptHex}"))));
            var off = KeptPaymentsCache.OffForTests;
            KeptPaymentsCache.OffForTests = true;
            try
            {
                var cold = KeptPaymentsCache.Reduced(KeptPaymentsCache.PackedSeenSince(row.SmartContractUID, vfxHeight - BtcAttestRules.RememberedPaymentBlocks, vfxHeight, db),
                    row.DestinationScriptHex!, OwnScriptsOf(row.SmartContractUID, db));
                KeptChecksForTests++;
                if (Text(cold) != Text(kept)) KeptMismatchesForTests.Add($"{row.Ref} at {vfxHeight}: {kept.Count} kept, {cold.Count} read");
            }
            finally { KeptPaymentsCache.OffForTests = off; }
        }

        /// <summary>Tests only: <see cref="PaidOutput"/> output by output, as before it was worked out once for the outputs.</summary>
        private static BtcTxOutput? OutputByOutput(VaultWithdrawalRow row, IReadOnlyList<BtcTxOutput> outputs, long inputSats, long vfxHeight, LiteDatabase? db)
        {
            var off = PaymentIndexOffForTests;
            PaymentIndexOffForTests = true;
            try { return PaidOutput(row, outputs, inputSats, vfxHeight, db); }
            finally { PaymentIndexOffForTests = off; }
        }

        /// <summary>Tests only: kept payments are matched one by one to a row, as before they were looked up by amount (<see cref="ClaimByAmount"/>).</summary>
        internal static bool PaymentAmountsOffForTests;
        /// <summary>Tests only: kept payments looked at for a row, rows a report's payment was matched to, and rows matched under the budget, on this thread.</summary>
        [ThreadStatic] internal static long PaymentsLookedAtForTests, RowsMatchedForTests, RowsOfferedForTests, ClaimsMatchedForTests, RowsWalkedForTests;

        /// <summary>
        /// <see cref="ClaimRememberedPaymentIndexed"/> without going through the payments one by one, when nothing the row is
        /// matched with depends on the payment: its share of the vault's shortfall is the same against every payment (the vault
        /// is not short, or no share is worked out), and nothing its own transactions pay bounds it (<see cref="PayoutFloor"/> is
        /// 0). Then a payment pays it when one of its outputs to the row's destination, with its fee, pays an amount from what it
        /// is paid less dust to what it is owed: the first such payment in matching order is found by amount (<see cref="AmountsAt"/>),
        /// and the output it pays with is the one <see cref="PaidOutput"/> gives. Its share is the one every payment gives it, as
        /// the last one looked at left it. Null when it does not apply, and the payments are gone through one by one as before.
        /// Matched one by one, a vault's requests to one address cost its kept payments to that address each, at every retry and at
        /// every block's start for those the budget held back.
        /// </summary>
        private static bool? ClaimByAmount(VaultWithdrawalRow row, KeptPaymentsByDestination index, long vfxHeight, LiteDatabase? db,
            HashSet<string>? ownScripts, ref VaultShortfall? figure)
        {
            if (PayoutFloor(row, vfxHeight) != 0) return null;
            static bool Open(VaultPaymentRow p) => p.ClaimedByRef == null && !p.Dropped;
            var last = index.Ordered.LastOrDefault(Open);
            if (last == null) return false; // no payment to match it to: nothing is worked out, as before
            var shared = SharesShortfall(row, vfxHeight);
            if (shared)
            {
                figure ??= ShortfallOf(row.SmartContractUID, vfxHeight, db);
                if (figure.Value.Owner is decimal owner && owner < 0M) return null; // short: its share depends on what each payment left the vault
                ShareOfWaiting(row, 0, vfxHeight, db, ref figure); // the same against every payment
            }
            if (!index.ByDestination.ContainsKey(row.DestinationScriptHex!))
            {
                if (CheckClaimByAmountForTests) CheckClaimByAmount(row, index, vfxHeight, db, null, null);
                return false;
            }
            var amounts = index.AmountsTo(row.DestinationScriptHex!);
            while (true)
            {
                PaymentsLookedAtForTests++;
                var at = amounts.FirstPaying(PayableSats(row) - BtcCanonicalWithdrawal.DustSats, OwedSats(row));
                if (at < 0)
                {
                    if (CheckClaimByAmountForTests) CheckClaimByAmount(row, index, vfxHeight, db, null, null);
                    return false;
                }
                var payment = index.Ordered[at];
                if (!Open(payment)) { amounts.TakeOut(at); continue; } // claimed since it was put here
                if (PaysOwnVault(row, row.DestinationScriptHex, vfxHeight, db, ownScripts))
                {
                    if (CheckClaimByAmountForTests) CheckClaimByAmount(row, index, vfxHeight, db, null, null);
                    return false;
                }
                var paid = PaymentOutputs.Of(payment.Outputs, payment.InputSats).Paid(row, payment.Outputs, vfxHeight, db, ownScripts);
                if (paid == null) return null; // never so; gone through one by one if it were
                if (CheckClaimByAmountForTests) CheckClaimByAmount(row, index, vfxHeight, db, payment, paid);
                if (!ClaimableNow(payment, row, vfxHeight, db)) { index.Claimed(payment); amounts.TakeOut(at); continue; }
                var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
                index.Claimed(payment);
                SettleInPass(row, db, () =>
                {
                    ClaimKept(row, payment, paid, report, vfxHeight, db);
                });
                amounts.TakeOut(at);
                return true;
            }
        }

        /// <summary>
        /// A waiting row takes one named kept payment (a payment booking's): settled by it, nothing fixed. Its share of the
        /// vault's fees is the one a request there has now, as the booking was judged with. True when it did.
        /// </summary>
        internal static bool ClaimNamedPayment(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db = null)
        {
            using var keys = VaultKeyCheckReads.Open();
            if (row.State != VaultWithdrawalState.Waiting || row.IsSweep || string.IsNullOrEmpty(row.DestinationScriptHex) || payment.ClaimedByRef != null || payment.Dropped)
                return false;
            row.ShortfallShareSats = ShareLeftUnpaid(row, vfxHeight, db);
            var paid = PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false);
            if (paid == null || !ClaimableNow(payment, row, vfxHeight, db)) return false;
            var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
            ClaimKept(row, payment, paid, report, vfxHeight, db);
            return true;
        }

        // ── Signed on a chain that was left (from Globals.SignedPaymentSettlesHeight) ───────────────────────

        /// <summary>
        /// Whether the chain never fixed this transaction for any row of the vault. Validators sign only what the chain has fixed, so
        /// it was signed on a chain that was left: for which withdrawal this one cannot tell, its key holders can
        /// (<see cref="BtcPaymentBooking"/>).
        /// </summary>
        private static bool NeverFixed(string vault, string txid, LiteDatabase? db) => RowsPinnedBy(vault, txid, db).All(r => !r.Fixed);

        /// <summary>
        /// The payment that settled the withdrawal <paramref name="txid"/> was fixed for, where that is another, one the chain never fixed: taken
        /// for it by what it pays, it may have been signed for an equal withdrawal, and <paramref name="txid"/> is then
        /// owed to that one. Followed on through a withdrawal that one was fixed for in turn. Null for any other transaction. An exit's
        /// part is such a withdrawal from Globals.SignedExitPaymentSettlesHeight, and one <paramref name="told"/> says a payment was signed for counts as if it had been fixed for it.
        /// </summary>
        private static VaultPin? SettledInstead(string vault, string txid, long vfxHeight, LiteDatabase? db, List<PaymentSignedFor>? told = null)
        {
            VaultPin? instead = null;
            for (var seen = new HashSet<string>(StringComparer.Ordinal); seen.Add(txid); txid = instead!.Txid)
            {
                var by = RowsPinnedBy(vault, txid, db).Where(r => r.Fixed && r.State == VaultWithdrawalState.Settled && r.SettledTxid != txid).Select(r => r.Ref)
                    .Concat(told?.Where(t => t.Txid == txid).Select(t => t.Ref) ?? Enumerable.Empty<string>())
                    .Select(reference => BtcAttestStore.Withdrawal(reference, db))
                    .Where(r => r is { IsSweep: false, State: VaultWithdrawalState.Settled } && r.SettledTxid != txid && (!r.IsBridgeExit || ExitsSettleBySignedPayment(vfxHeight)))
                    .SelectMany(r => r!.Pins.Where(p => p.Txid == r.SettledTxid && p.ByUnfixedPayment == true)).FirstOrDefault();
                if (by == null) break;
                instead = by;
            }
            return instead;
        }

        // The first link of SettledInstead is enough to match a payment. PaidAlready read these pins.
        private static bool ReplacesPayment(string vault, string txid, long vfxHeight, LiteDatabase? db) =>
            RowsPinnedBy(vault, txid, db).Any(r => r.Fixed && r.SettledByAnother && (!r.IsBridgeExit || ExitsSettleBySignedPayment(vfxHeight)));

        /// <summary>
        /// The output that pays a withdrawal its destination and amount by a transaction fixed for an equal one that was settled by another
        /// payment (<see cref="SettledInstead"/>), whatever its fee: the two are paid by each other's, which their requesters
        /// signed for between them. Refunded for want of it, one of them was paid as well. Null for any other transaction.
        /// </summary>
        private static BtcTxOutput? PaidInPlaceOfAnother(VaultWithdrawalRow row, string txid, IReadOnlyList<BtcTxOutput>? outputs, long inputSats, long vfxHeight, LiteDatabase? db,
            HashSet<string>? ownScripts, ref bool? inPlaceOfAnother)
        {
            if (vfxHeight < Globals.SignedPaymentSettlesHeight || row.IsBridgeExit && !ExitsSettleBySignedPayment(vfxHeight) || inPlaceOfAnother == false
                || PaidOutput(row, outputs, inputSats, vfxHeight, db, ownScripts, atLeastItsOwn: false) is not { } paid) return null;
            return (inPlaceOfAnother ??= ReplacesPayment(row.SmartContractUID, txid, vfxHeight, db)) ? paid : null;
        }

        /// <summary>
        /// A kept payment as the holders of its key can say what they signed it for: itself, or the payment that settled the withdrawal it was
        /// fixed for, or is written down as signed for (<see cref="SettledInstead"/>, <see cref="NoteSignedFor"/>). Whoever that one was signed for is owed this one; its signers say so from their own record,
        /// and its fee is the one that requester signed for.
        /// </summary>
        internal static VaultPaymentRow AsSigned(VaultPaymentRow payment, long vfxHeight, LiteDatabase? db = null) =>
            vfxHeight < Globals.SignedPaymentSettlesHeight || SettledInstead(payment.SmartContractUID, payment.Txid, vfxHeight, db, payment.SignedFor) is not { } by ? payment
            : new VaultPaymentRow
            {
                Txid = by.Txid, SmartContractUID = payment.SmartContractUID, Inputs = by.Inputs, InputSats = by.DestinationSats + by.ChangeSats + by.FeeSats,
                Outputs = new List<BtcTxOutput> { new() { Sats = by.DestinationSats }, new() { Sats = by.ChangeSats } },
            };

        /// <summary>
        /// Whether a payment that takes a withdrawal's coins leaves it to be paid by its key holders' word: the chain never fixed the
        /// payment, and none of the withdrawal's own transactions can confirm beside it. The payment may be the withdrawal's own, at
        /// a fee the chain has no raise for, or another's, and the withdrawal's own, signed on that same chain on other coins, is
        /// still to confirm. Refunded now, it would be paid as well.
        /// </summary>
        /// <param name="live">The withdrawal's own transactions that could confirm before the payment did.</param>
        /// <param name="spent">The vault's coins the payment spends.</param>
        private static bool TakenByAPaymentNeverFixed(VaultWithdrawalRow row, IReadOnlyCollection<VaultPin> live, IReadOnlyCollection<string> spent, string txid, long vfxHeight, LiteDatabase? db) =>
            MayAwaitABooking(row, txid, vfxHeight, db) && live.All(p => p.Inputs.Any(spent.Contains));

        private static bool MayAwaitABooking(VaultWithdrawalRow row, string txid, long vfxHeight, LiteDatabase? db) =>
            vfxHeight >= Globals.SignedPaymentSettlesHeight && !row.IsBridgeExit && !row.IsSweep && NeverFixed(row.SmartContractUID, txid, db);

        /// <summary>
        /// Whether a withdrawal is held for a payment that pays it and is still kept for it: its holders' word settles it by that one, so any
        /// other payment is for another withdrawal first.
        /// </summary>
        private static bool ItsPaymentIsKept(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db) =>
            row.State == VaultWithdrawalState.Held && IsKeptFor(row, BtcAttestStore.Payment(row.HeldForTxid ?? "", row.SmartContractUID, db), vfxHeight, db);

        private static bool IsKeptFor(VaultWithdrawalRow row, VaultPaymentRow? payment, long vfxHeight, LiteDatabase? db) =>
            payment is { ClaimedByRef: null, Dropped: false }
            && PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false) != null;

        /// <summary>
        /// Holds a withdrawal for the booking of its payment, in place of closing and refunding it: refunded in that very
        /// block, its requester could spend the refund before the key holders' word arrived, and the vault had paid it
        /// twice. Its transactions are left as they are, for a Bitcoin rewind that drops the payment (<see cref="ReopenHeld"/>); its
        /// other coins are free, or <paramref name="freeInTurn"/> (<see cref="FreeCoinsOfHeld"/>).
        /// </summary>
        /// <param name="why">Where the payment did not spend its own coins: what it did.</param>
        private static void HoldForBooking(VaultWithdrawalRow row, string txid, long vfxHeight, LiteDatabase? db, bool freeInTurn, string? why = null)
        {
            if (!freeInTurn) CountClosing(row);
            row.State = VaultWithdrawalState.Held;
            row.HeldForTxid = txid;
            row.CoinsToFree = freeInTurn ? true : null;
            row.HeldUntilVfxHeight = vfxHeight + BtcAttestRules.HeldForBookingBlocks;
            row.WaitingReason = $"{why ?? $"its coins were spent by Bitcoin transaction {txid}, signed before the chain was rewound"}; it is refunded after block {row.HeldUntilVfxHeight} unless its key holders confirm a payment signed for it";
            BtcAttestStore.SaveWithdrawal(row, db);
            if (!freeInTurn) ReleasePinnedCoins(row, db);
            else if (_pinBudget != null) _pinBudget.CloseTurnsUsed += PinCoinWriteCharge; // its row's write is of the block's share: the less is closed after it
            SCLogUtility.Log($"vBTC withdrawal {row.RequestHash} on {row.SmartContractUID} is held until block {row.HeldUntilVfxHeight}: {row.WaitingReason}.", "BtcWithdrawals.HoldForBooking()");
        }

        /// <summary>
        /// A payment nothing open took by itself has confirmed: a withdrawal held already, that it may pay, waits for its booking as
        /// long as if it had been held for it. Each payment of the vault does so once. From Globals.WithdrawalWorkInTurnsHeight for one
        /// withdrawal always, and for more while the block has room (<see cref="MostHeldAtOnce"/>), the ones first whose wait ends first: the
        /// others keep the wait they had.
        /// </summary>
        private static void HoldOnFor(VaultPaymentRow payment, long vfxHeight, LiteDatabase? db)
        {
            var until = vfxHeight + BtcAttestRules.HeldForBookingBlocks;
            if (vfxHeight < Globals.SignedPaymentSettlesHeight) return;
            var most = _reportCloses?.RoomToHoldOn ?? int.MaxValue;
            var rows = _reportOpenRows != null && _reportHeight == vfxHeight && !PaymentIndexOffForTests && !PaymentAmountsOffForTests
                && ReportOpenRowsOf(payment.SmartContractUID, db) is var report && report.Of(db)
                ? report.WaitsPaidBy(payment, most)
                : HeldRows(payment.SmartContractUID, vfxHeight, db).Where(r => r.HeldUntilVfxHeight < until && CouldPay(r, payment.Outputs)
                    && PaidOutput(r, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false) != null)
                    .OrderBy(r => r.HeldUntilVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal).Take(most).ToList();
            if (rows.Count > 0) WriteNewPayments(); // before anything is written
            _reportCloses?.HeldOn(rows.Count);
            foreach (var row in rows)
            {
                row.HeldUntilVfxHeight = until;
                row.WaitingReason = $"Bitcoin transaction {payment.Txid} pays its destination and amount; it is refunded after block {until} unless its key holders confirm a payment signed for it";
            }
            BtcAttestStore.SaveWithdrawals(rows, db);
        }

        /// <summary>The vault's withdrawals held for a booking; none below the height, from which there are any.</summary>
        private static List<VaultWithdrawalRow> HeldRows(string vault, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.SignedPaymentSettlesHeight) return new();
            var rows = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Held, db);
            HeldLookupsForTests++;
            AwaitedRowsReadForTests += rows.Count;
            return rows;
        }

        /// <summary>
        /// At a block's start: the withdrawals whose wait for a booking has passed are closed and refunded, at most
        /// <paramref name="most"/>, the oldest wait first. Returns how many.
        /// </summary>
        private static int CloseHeldPastTheirWait(long vfxHeight, int most, LiteDatabase? db)
        {
            if (vfxHeight < Globals.SignedPaymentSettlesHeight) return 0;
            var closed = 0;
            foreach (var row in BtcAttestStore.HeldPastTheirWait(vfxHeight, most, db))
            {
                if (closed >= most) break;
                foreach (var pin in row.Pins) pin.Dead = true; // every one spends a coin the payment spent
                Close(row, VaultWithdrawalState.Void, vfxHeight, db, $"its coins were spent by another Bitcoin transaction ({row.HeldForTxid}), and its key holders confirmed no payment signed for it within {BtcAttestRules.HeldForBookingBlocks} blocks");
                closed++;
            }
            return closed;
        }

        /// <summary>What the vault's held withdrawals wait for, in sats (<see cref="AwaitedPayments"/>).</summary>
        private static long HeldForBookingSats(string scUID, long vfxHeight, LiteDatabase? db) => AwaitedPayments(scUID, vfxHeight, db).Values.Sum();

        /// <summary>What a payment took out of the vault that the vault's figures count as lost until it settles something: nothing for one a held withdrawal waits for.</summary>
        private static long CountedAsLost(string vault, string txid, long inputSats, IReadOnlyList<BtcTxOutput>? outputs, long vfxHeight, LiteDatabase? db,
            HashSet<string>? ownScripts = null, PaymentOutputs? figures = null)
        {
            if (vfxHeight >= Globals.SignedPaymentSettlesHeight && AwaitedPayments(vault, vfxHeight, db).ContainsKey(txid)) return 0;
            return figures != null && outputs != null && ownScripts != null
                ? figures.LeftTheVault(outputs, ownScripts) : LeftTheVault(vault, inputSats, outputs, db, ownScripts);
        }

        /// <summary>
        /// The share of the vault's shortfall a payment its key holders vouch for may have left out of a withdrawal: the share the
        /// withdrawal was fixed with, or the one it would have now if that is more. The payment has left the vault, and is no
        /// part of the shortfall.
        /// </summary>
        internal static long ShareOfVouched(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db)
        {
            using var decision = new AwaitedScope();
            var lost = CountedAsLost(row.SmartContractUID, payment.Txid, payment.InputSats, payment.Outputs, vfxHeight, db);
            return Math.Max(row.ShortfallShareSats, ShareLeftUnpaid(row, vfxHeight, db, lost));
        }

        /// <summary>
        /// Settles a withdrawal that is on this chain and not paid by the payment its key holders and its requester vouch for (a
        /// payment booking's, version 2, which has judged all of it). One that was refunded has been debited again by the caller.
        /// </summary>
        internal static void SettleByVouchedPayment(VaultWithdrawalRow row, VaultPaymentRow payment, long vfxHeight, LiteDatabase? db = null)
        {
            using var keys = VaultKeyCheckReads.Open();
            var paid = PaidOutput(row, payment.Outputs, payment.InputSats, vfxHeight, db, atLeastItsOwn: false)
                ?? throw new System.IO.IOException($"Withdrawal {row.Ref}: payment {payment.Txid} does not pay it, though it was judged to.");
            payment.ClaimedByRef = row.Ref;
            BtcAttestStore.SavePayment(payment, db);
            row.ClosedAtVfxHeight = 0;
            row.WaitingReason = null;
            var report = payment.ReportHash == null ? null : new Transaction { Hash = payment.ReportHash, Timestamp = payment.ReportTimestamp };
            SettleByPayment(row, payment.Txid, payment.TxHex, payment.Inputs, payment.InputSats, payment.Outputs, paid, report, vfxHeight, db);
        }

        /// <summary>
        /// A Bitcoin rewind has dropped the payment a withdrawal was held for: its own transactions can confirm again, so it is fixed on
        /// them as before, and holds their coins (those the rewind frees, <paramref name="unspent"/>, are held by the caller). One
        /// whose other coins were spent for good meanwhile is dead. With none left it stays held, for the payment to confirm
        /// again or its wait to end.
        /// </summary>
        private static void ReopenHeld(VaultWithdrawalRow row, Dictionary<string, VaultCoinRow> touched,
            Dictionary<string, VaultCoinRow> beforeReopening, HashSet<string> unspent, long bitcoinHeight, LiteDatabase? db)
        {
            var others = BtcAttestStore.CoinsAt(row.LiveCoins().Where(o => !unspent.Contains(o)), db);
            var live = row.Pins.Where(p => !p.Dead && !p.Inputs.Any(o => others.GetValueOrDefault(o)?.Status == VaultCoinStatus.Spent)).ToList();
            if (live.Count == 0) return;
            foreach (var pin in row.Pins.Where(p => !live.Contains(p))) pin.Dead = true;
            var paidBy = row.HeldForTxid;
            row.State = VaultWithdrawalState.Pinned;
            row.WaitingReason = null;
            BtcAttestStore.SaveWithdrawal(row, db);
            foreach (var outpoint in live.SelectMany(p => p.Inputs).Distinct(StringComparer.Ordinal))
                if (touched.TryGetValue(outpoint, out var taken))
                {
                    // The key totals need the holders as stored, before the first payment returns.
                    // A coin pinned only for a sweep did not count as held for a payment.
                    if (!beforeReopening.ContainsKey(outpoint)) beforeReopening.Add(outpoint, Copy(taken));
                    AddHolder(taken, row.Ref);
                }
                else if (others.GetValueOrDefault(outpoint) is { } coin) HoldAgain(coin, row.Ref, db);
            SCLogUtility.Log($"Bitcoin rewind to block {bitcoinHeight}: {paidBy}, which had taken the coins of vBTC withdrawal {row.RequestHash} on {row.SmartContractUID}, is gone; the withdrawal is pinned again.", "BtcWithdrawals.ReopenHeld()");
        }

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight, right before a kept payment is claimed for a row: its row read from the store, once, by
        /// id. One claimed by another row or dropped is not claimed, whatever the copy that offered it says (a view, a part's packing, a
        /// read kept for a pass). Below the height as before.
        /// </summary>
        private static bool ClaimableNow(VaultPaymentRow payment, VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db)
        {
            ClaimingForTests?.Invoke(payment, row, db);
            if (vfxHeight < Globals.WithdrawalMatchBudgetHeight || LargeRuleOffForTests == "claimRead") return true;
            var stored = BtcAttestStore.Payment(payment.Txid, payment.SmartContractUID, db);
            return stored is { Dropped: false } && (stored.ClaimedByRef == null || string.Equals(stored.ClaimedByRef, row.Ref, StringComparison.Ordinal));
        }

        /// <summary>Tests only: told of each claim as it is about to be made, before the store is read for it.</summary>
        internal static Action<VaultPaymentRow, VaultWithdrawalRow, LiteDatabase?>? ClaimingForTests;

        /// <summary>
        /// A Bitcoin rewind to <paramref name="bitcoinHeight"/>: a kept payment confirmed above it is no longer on Bitcoin. It is
        /// marked dropped, and claims nothing until it confirms again (<see cref="AttributeSpend"/> then takes it back up).
        /// One claimed already is reopened through its row, as any settlement is.
        /// </summary>
        private static void DropPaymentsAbove(long bitcoinHeight, LiteDatabase? db)
        {
            foreach (var payment in BtcAttestStore.PaymentsConfirmedAbove(bitcoinHeight, db).OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                payment.Dropped = true;
                BtcAttestStore.SavePayment(payment, db, new BtcAttestStore.PaymentWas(false, payment.SeenAtVfxHeight)); // read just now
            }
        }

        /// <summary>
        /// Makes <paramref name="txid"/>, spending <paramref name="inputs"/>, the transaction a withdrawal is paid by before it
        /// is settled: the row is pinned to those coins, as one of its own transactions is, and its transactions on other
        /// coins are given up (never signed for this payment, or they would pay it twice). A rewind that drops the payment
        /// finds the row through those coins and opens it again (TakeBack); a settlement written without them stayed settled.
        /// </summary>
        private static void HoldItsPaymentsCoins(VaultWithdrawalRow row, string txid, IReadOnlyCollection<string> inputs, LiteDatabase? db)
        {
            foreach (var pin in row.Pins.Where(p => p.Txid != txid && !p.Dead && !p.Inputs.Any(inputs.Contains)))
                pin.Dead = true; // on other coins: it was never signed for this payment, or it would pay it twice; nobody signs it now
            foreach (var pin in row.Pins.Where(p => p.Txid == txid))
                pin.Dead = false;
            row.State = VaultWithdrawalState.Pinned;
            BtcAttestStore.SaveWithdrawal(row, db);
            foreach (var outpoint in inputs)
            {
                var coin = BtcAttestStore.Coin(outpoint, db);
                if (coin == null || RefsOn(coin).Contains(row.Ref, StringComparer.Ordinal)) continue;
                var held = Copy(coin);
                if (held.PinnedToRef == null) held.PinnedToRef = row.Ref;
                else held.AlsoPinnedTo = (held.AlsoPinnedTo ?? new List<string>()).Append(row.Ref).ToList();
                BtcAttestStore.SaveCoin(held, coin, db);
            }
        }

        /// <summary>
        /// What a transaction paid back to its vault, besides the output that paid the row: the outputs whose script is a key of the
        /// vault (its key row is the vault's). Each script is looked up once, however many outputs pay it, and only one among the
        /// vault's key scripts (those a pass or the report being applied has, no key being written meanwhile, or read once for it):
        /// each output was looked up one by one. The same sum.
        /// </summary>
        private static long ChangeToItsVault(string vault, IReadOnlyList<BtcTxOutput> outputs, BtcTxOutput paid, LiteDatabase? db) =>
            ChangeToItsVault(vault, outputs, paid, db, out _);

        /// <summary>The same, and how many key scripts were looked up for it (a settlement counts them: one each).</summary>
        internal static long ChangeToItsVault(string vault, IReadOnlyList<BtcTxOutput> outputs, BtcTxOutput paid, LiteDatabase? db, out int lookups)
        {
            lookups = 0;
            using var keys = VaultKeyCheckReads.Open();
            // No change or a single possible change output needs no list. Charge the same
            // candidate lookups as the set would have selected, including an equivalent UID.
            if (outputs.Count <= 2 && outputs.Contains(paid) && !string.IsNullOrEmpty(vault))
            {
                var output = outputs.FirstOrDefault(o => o != paid);
                if (output == null || VaultKeyCheckReads.AtOutput(output.ScriptHex, db ?? BtcAttestStore.Db) is not { } key
                    || !string.Equals(key.Script, output.ScriptHex, StringComparison.OrdinalIgnoreCase)
                    || (db ?? BtcAttestStore.Db).Collation.Compare(key.Vault, vault) != 0) return 0;
                lookups = 1;
                return key.Vault == vault ? output.Sats : 0;
            }
            // Charge distinct candidate spellings even when the pass already knows the answer.
            var known = string.IsNullOrEmpty(vault) ? null : OutputScripts(vault, outputs, db, paid);
            var ofVault = new Dictionary<string, bool>(StringComparer.Ordinal);
            long change = 0;
            foreach (var output in outputs)
            {
                if (output == paid) continue;
                var script = output.ScriptHex ?? "";
                if (!ofVault.TryGetValue(script, out var isOfVault))
                {
                    var candidate = known == null || known.Contains(script);
                    if (candidate) lookups++;
                    ofVault[script] = isOfVault = candidate && VaultKeyCheckReads.AtOutput(output.ScriptHex, db ?? BtcAttestStore.Db)?.Vault == vault;
                }
                if (isOfVault) change += output.Sats;
            }
            return change;
        }

        /// <summary>
        /// Settles a row by a transaction state had not fixed for it. The transaction goes on the row as a pin and the row is
        /// written as a holder of the coins it spent (Spent already), so that <see cref="TakeBack"/> reopens the row should
        /// Bitcoin drop the transaction's block, exactly as for a fixed transaction.
        /// </summary>
        private static void SettleByPayment(VaultWithdrawalRow row, string txid, string txHex, List<string> inputs, long inputSats, IReadOnlyList<BtcTxOutput> outputs, BtcTxOutput paid,
            Transaction? report, long vfxHeight, LiteDatabase? db)
        {
            var change = ChangeToItsVault(row.SmartContractUID, outputs, paid, db, out var lookups);
            ChargeSettlement(row.SmartContractUID, inputs.Count, vfxHeight, db, lookups); // from Globals.WithdrawalMatchBudgetHeight, the key look-ups too
            row.Pins.Add(new VaultPin
            {
                Txid = txid, TxHex = txHex, Inputs = inputs, DestinationSats = paid.Sats, ChangeSats = change, FeeSats = inputSats - outputs.Sum(o => o.Sats),
                FeeRate = row.FeeRate, PinnedAtVfxHeight = vfxHeight,
                // So that a settlement by it again (after a rewind) adds no sweep-rate sample either, and it is known as never fixed (NeverFixed).
                ByUnfixedPayment = vfxHeight >= Globals.VaultAccountingV3Height || vfxHeight >= Globals.SignedPaymentSettlesHeight ? true : null,
            });
            var wasWaiting = row.State == VaultWithdrawalState.Waiting;
            HoldItsPaymentsCoins(row, txid, inputs, db);
            SCLogUtility.Log($"{(row.IsBridgeExit ? $"Bridge exit {row.ExitBurnHash}'s part" : $"vBTC withdrawal {row.RequestHash}")} on {row.SmartContractUID} is paid by Bitcoin transaction {txid}, which the chain had not fixed for it{(wasWaiting ? "" : " (its fixed transaction is given up)")}: {paid.Sats} sats to its destination.",
                "BtcWithdrawals.SettleByPayment()");
            Settle(row, txid, report!, vfxHeight, db, byUnfixedPayment: true);
        }
    }
}
