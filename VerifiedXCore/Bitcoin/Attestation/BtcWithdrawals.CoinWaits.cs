using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// What a block has read to tell how long coins wait before a payment may spend them, kept for all of the block's searches. A coin
        /// a vault made waits for every coin its transaction spent (<see cref="BtcDepositMaturity.Reading"/>), and each coin a search
        /// looked at read all of those again, for each request and after each fix: requests on a vault whose coins were all made by one
        /// payment of many coins, or by many payments one after another, cost every node the two multiplied.
        /// </summary>
        private sealed class CoinWaits
        {
            private long _version;
            private BtcDepositMaturity.Reading? _reading;
            // By what the searches of this block asked for, never by what this node still held: read again, a vault is not counted again.
            private readonly HashSet<string> _counted = new(StringComparer.Ordinal), _looked = new(StringComparer.Ordinal);
            private readonly Dictionary<string, (long Version, bool Many)> _spentMany = new(StringComparer.Ordinal);
            /// <summary>
            /// What the searches have read for the first time in this block, one for each vault and one for each coin read that it spent: of
            /// the vaults that spent few (<see cref="FewCoins"/>), and of the others (<see cref="CoinReadsAllowance"/>).
            /// </summary>
            public long OfFew { get; private set; }
            /// <inheritdoc cref="OfFew"/>
            public long OfMany { get; private set; }
            private long _beforeTurns;
            /// <summary>Whether another such vault may be read (<see cref="CoinReadsAllowance"/>).</summary>
            public bool HasRoom => OfMany - _beforeTurns < CoinReadsAllowanceNow;
            /// <summary>The turns begin: what the block read before them does not count against them.</summary>
            public void BeginTurns() => _beforeTurns = OfMany;
            /// <summary>Whether the step under way leaves every vault that spent many coins to its turn among the held rows.</summary>
            public bool Leaving { get; private set; }

            public BtcDepositMaturity.Reading Reading(LiteDatabase? db)
            {
                var version = BtcAttestStore.CoinsVersion;
                if (_reading == null || _version != version)
                    (_reading, _version) = (new BtcDepositMaturity.Reading(db, (vault, coins) =>
                    {
                        if (!_counted.Add(vault)) return;
                        if (coins > FewCoinsNow) OfMany += 1 + coins; else OfFew += 1 + coins;
                    }), version);
                return _reading;
            }

            public bool Counted(string vault) => _counted.Contains(vault);

            /// <summary>Whether the vault spent more than a few coins lately; <paramref name="looked"/>: what telling it counts, once a block.</summary>
            public bool SpentMany(string vault, LiteDatabase? db, out int looked)
            {
                looked = 0;
                var version = BtcAttestStore.CoinsVersion;
                if (_spentMany.TryGetValue(vault, out var known) && known.Version == version) return known.Many;
                var many = BtcDepositMaturity.SpentMoreLately(vault, FewCoinsNow, db, out var read);
                if (_looked.Add(vault)) looked = read;
                _spentMany[vault] = (version, many);
                return many;
            }

            public bool Leave(bool leaving)
            {
                var before = Leaving;
                Leaving = leaving;
                return before;
            }

            /// <summary>Tests only: what is held is let go, as a write to a coin does.</summary>
            public void DropForTests() { _reading = null; _spentMany.Clear(); }
        }

        /// <summary>
        /// From Globals.CoinWaitsCountedHeight: how many coins of vaults that spent more than <see cref="FewCoins"/> lately a block reads to
        /// tell how long their coins wait, for all of its steps together: an allowance of its own, outside the block's budget. Another such vault
        /// is read only while less is counted, so a step reads less than this and one row's vaults, however many ask. The turns and what comes after
        /// them have it whole, whatever was read before them (exits past their window, <see cref="ExpireExit"/>): a block reads less than twice this and
        /// two rows' vaults, and no vault twice. The rows of the vaults it has no room for are held, and each vault has its turn at a later block's start
        /// (<see cref="TurnsForCoinReads"/>).
        /// Counted for the block's budget, a request in each block on two vaults that each spent half of it kept the held rows of every
        /// other vault, and the retry of all waiting rows, from ever being tried.
        /// </summary>
        public const int CoinReadsAllowance = PinCoinReadBudget / 2;
        private static long CoinReadsAllowanceNow => (PinCoinReadBudgetForTests ?? PinCoinReadBudget) / 2;

        /// <summary>
        /// A vault that spent no more coins than this in the last <see cref="BtcDepositMaturity.MostRequired"/> Bitcoin blocks never waits for a
        /// turn: what is read of it counts for the block's budget as the coins a search looks at do, once a block.
        /// </summary>
        public const int FewCoins = PinCoinReadBudget / 500;
        private static int FewCoinsNow => (PinCoinReadBudgetForTests ?? PinCoinReadBudget) / 500;

        private static CoinWaits CoinWaitsOf(PinBudget budget) => budget.CoinWaits ??= new CoinWaits();

        /// <summary>
        /// Whether a row of this vault is held until its vault's turn (<see cref="CoinReadsAllowance"/>): the vault spent many coins lately,
        /// the block has not read them yet, and it has no room for them, or the step under way leaves them to that turn.
        /// </summary>
        private static bool WaitsForCoinReads(string scUID, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.CoinWaitsCountedHeight || !MatchBudgeted(vfxHeight, db)) return false;
            var waits = CoinWaitsOf(_pinBudget!);
            if (!waits.Leaving && waits.HasRoom || waits.Counted(scUID)) return false;
            var many = waits.SpentMany(scUID, db, out var looked);
            CountOnceABlock(_pinBudget!, looked);
            return many;
        }

        private static void CountOnceABlock(PinBudget budget, long units)
        {
            budget.Used += units;
            budget.UsedOnceABlock += units;
        }

        /// <summary>A step that leaves every vault that spent many coins to its turn among the held rows.</summary>
        private static LeavingCoinReadsScope LeavingCoinReads() => new(_pinBudget is { } budget ? CoinWaitsOf(budget) : null);

        private readonly struct LeavingCoinReadsScope : IDisposable
        {
            private readonly CoinWaits? _waits;
            private readonly bool _before;
            public LeavingCoinReadsScope(CoinWaits? waits) => (_waits, _before) = (waits, waits?.Leave(true) ?? false);
            public void Dispose() => _waits?.Leave(_before);
        }

        /// <summary>
        /// At a block's start, before the other held rows: the turns of the vaults whose rows wait for coin reads, one row of each, while the
        /// block has room (<see cref="CoinReadsAllowance"/>). The first has its turn whatever the block's start has counted; the next ones until
        /// one of them finds no room or their tries have counted half of what the start has left (<see cref="StartShare"/>), so the other held
        /// rows keep the rest. The vaults go round in the order of their tags (BtcAttestStore.OrderTagOf), the same on every node, from the
        /// one after the last to have had its turn on (<see cref="AttestationMetaRow.CoinTurnsAfter"/>), so each has one before any has its
        /// second, however many rows it holds, how long it has held them and what is asked or cancelled meanwhile; of a vault's rows the
        /// longest held is first. With more held rows than a block's page the round goes by the vaults, not by the page: a part of them in each
        /// block, looked up from its place on.
        ///
        /// <para>The requests and the exits have a round each, and each goes first in every second block. An exit's try reads all of its vaults:
        /// in one round with the requests, exits that each drew on a vault of its own and all on the same one, which spent the allowance, took
        /// a block each, and a request waited for all of them.</para>
        ///
        /// <para>A try also counts matching the row to the payments kept for its vault, and one Bitcoin payment is kept for every vault it spent a coin of: a few large ones
        /// made each of many vaults count a block's turns alone, and a request behind them waited a block for each. So when a vault with many had its turn in the requests'
        /// round, or ends it, the vaults with few (<see cref="FewToMatch"/>) go on, from a place of their own (<see cref="AttestationMetaRow.CoinTurnsAheadAfter"/>), until
        /// their tries have counted half of what the start has left then. The round itself stays where it was: the one that ended it is first in the next block.</para>
        ///
        /// While a vault still waits for its turn no new request of such a vault is read in the block. Returns whether a held row is still to
        /// wait: its vault had no turn and is not read.
        /// </summary>
        private static Func<VaultWithdrawalRow, bool> TurnsForCoinReads(List<VaultWithdrawalRow> inTurn, HashSet<string> done, bool partial, long vfxHeight, LiteDatabase? db)
        {
            var start = _pinBudget!;
            var waits = CoinWaitsOf(start);
            waits.BeginTurns();
            var had = new HashSet<string>(StringComparer.Ordinal);
            // A request past its window is only to be closed, at its page. An exit is fixed or failed at its turn all the same.
            bool Waits(VaultWithdrawalRow r) => r.WaitsForCoinReads == true && !done.Contains(r.Ref) && r.State == VaultWithdrawalState.Waiting
                && r.CancelRequestedAtVfxHeight == null && (r.IsBridgeExit || !ClosesUntried(r, vfxHeight));
            var most = TurnVaultsForTests ?? HeldDrawVaultLimit;
            var until = (start.StartWork + StartShareNow) / 2;
            // Whether the row's vault has its turn now: true, false for one left to a later block, null when there is nothing to try.
            bool? HasTurn(VaultWithdrawalRow held)
            {
                var vault = held.SmartContractUID;
                if (had.Contains(vault) || waits.Counted(vault)) return null;
                EnterIfUnmarked(held, vfxHeight, db);
                // A large vault's row is matched to its kept payments first: another of its rows may have been.
                if (held.MatchMark is not { Void: false, Pass: 0 } && Matchable(held, vfxHeight) && IsLargeVault(vault, vfxHeight, db)) return null;
                if (!waits.HasRoom || had.Count > 0 && start.StartWork >= until) return false;
                done.Add(held.Ref);
                BeginRowReads();
                TryHeld(held, drawn: had.Count == 0, start, vfxHeight, db);
                // Held back again before a coin was read, by what the vaults before it left: no turn, so it is first in the next block, which has room for it.
                if (had.Count > 0 && !waits.Counted(vault) && HeldSince(held) != null) return false;
                had.Add(vault);
                return true;
            }
            var left = false;
            foreach (var exits in vfxHeight % 2 == 0 ? new[] { true, false } : new[] { false, true }) // a retry's block, which has no turns, is even
            {
                var place = BtcAttestStore.GetMeta(db);
                var after = exits ? place?.ExitCoinTurnsAfter : place?.CoinTurnsAfter;
                var (looked, lookedAt) = (0, after);
                // The held rows of the round's vaults from a place on, one of each vault: of a part of them no more than the round's vaults for a block are looked up.
                IEnumerable<(string Tag, VaultWithdrawalRow Row)> From(string? at)
                {
                    if (!partial)
                        foreach (var next in LongestHeldFirst(inTurn.Where(r => r.IsBridgeExit == exits && Waits(r))).Select(r => (Tag: BtcAttestStore.OrderTagOf(r.SmartContractUID), Row: r))
                                     .OrderBy(r => string.CompareOrdinal(r.Tag, at) > 0 ? 0 : 1).ThenBy(r => r.Tag, StringComparer.Ordinal).ToList())
                            yield return next;
                    else
                        foreach (var (tag, row) in BtcAttestStore.CoinTurns(exits, at, most - looked, TurnRowsLookedAt, Waits, db))
                        {
                            (looked, lookedAt) = (looked + 1, tag);
                            if (row != null) yield return (tag, row);
                        }
                }
                var last = after;
                var many = false; // one with many kept payments had its turn, or ends the turns
                foreach (var (tag, held) in From(after))
                {
                    if (HasTurn(held) is not { } turn) continue;
                    many |= !exits && !FewToMatch(held.SmartContractUID, start);
                    if (!turn) { left = true; break; }
                    last = tag;
                }
                if (!left && partial && looked == most) last = lookedAt; // the next block goes on behind them
                var (ahead, aheadAfter) = (place?.CoinTurnsAheadAfter, place?.CoinTurnsAheadAfter);
                if (left && many && waits.HasRoom)
                {
                    until = (start.StartWork + StartShareNow) / 2;
                    foreach (var (tag, held) in From(ahead ?? last))
                    {
                        if (!waits.HasRoom || start.StartWork >= until) break;
                        if (FewToMatch(held.SmartContractUID, start)) HasTurn(held);
                        aheadAfter = tag; // one that cannot be tried now has its turn in the round
                    }
                }
                if ((last != after || aheadAfter != ahead) && BtcAttestStore.GetMeta(db) is { } meta)
                {
                    if (exits) meta.ExitCoinTurnsAfter = last; else meta.CoinTurnsAfter = last;
                    meta.CoinTurnsAheadAfter = aheadAfter;
                    BtcAttestStore.SaveMeta(meta, db, placeOnly: true);
                }
                if (left) break;
            }
            waits.Leave(left || partial);
            return row => row.WaitsForCoinReads == true && !had.Contains(row.SmartContractUID) && !waits.Counted(row.SmartContractUID);
        }

        /// <summary>Whether matching a row to the vault's kept payments counts no more than fixing one: the store's sums tell, and no payment is read (as SmallWindowRoomOnly).</summary>
        private static bool FewToMatch(string vault, PinBudget budget) =>
            PaymentWindowUnits(vault, budget.Height, budget.Db) + BtcAttestStore.ScriptRowCountForVault(vault, budget.Db) / KeyRowsPerUnit <= PinFixCharge;

        /// <summary>How many of a vault's oldest held rows are looked at for the one that has its turn, when the block's page is not all there is.</summary>
        private const int TurnRowsLookedAt = 50;
        /// <summary>Tests only: fewer vaults for a block's part of the round than <see cref="HeldDrawVaultLimit"/>.</summary>
        internal static int? TurnVaultsForTests;

        /// <summary>
        /// Runs a search of a vault's coins with what tells how long each waits: the block's own while a block is applied, otherwise one
        /// for this search. From Globals.CoinWaitsCountedHeight what a pass of the block reads so is counted, once a block for each vault.
        /// </summary>
        internal static T ReadingHowLongCoinsWait<T>(string scUID, LiteDatabase? db, Func<BtcDepositMaturity.Reading, T> search)
        {
            if (_pinBudget is not { } budget || !ReferenceEquals(budget.Db, db)) return search(new BtcDepositMaturity.Reading(db));
            // Apart from what is counted: a request would otherwise find read, and not count, what a sweep of the same block has read.
            if (_retryReads == null) return search((budget.CoinWaitsUncounted ??= new CoinWaits()).Reading(db));
            var waits = CoinWaitsOf(budget);
            var before = waits.OfFew;
            var found = search(waits.Reading(db));
            if (budget.Height < Globals.CoinWaitsCountedHeight || waits.OfFew == before) return found;
            if (_chargingCloses) budget.Closes.Count(scUID, waits.OfFew - before);
            else CountOnceABlock(budget, waits.OfFew - before);
            return found;
        }

        /// <summary>Tests only: what the last block's searches read to tell how long coins wait (<see cref="CoinWaits"/>).</summary>
        internal static long CoinWaitsReadForTests => (_pinBudget ?? _blockPins)?.CoinWaits is { } waits ? waits.OfFew + waits.OfMany : 0;
    }
}
