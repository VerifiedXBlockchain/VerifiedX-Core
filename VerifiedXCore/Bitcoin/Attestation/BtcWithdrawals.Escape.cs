using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The ways out of a pinned withdrawal that is not confirming (docs/PLAN-vBTC-Bitcoin-Attestation.md, 5.5). A
    /// pinned withdrawal is never refunded by time alone: its transaction may be signed, and a signed transaction can
    /// confirm whenever somebody broadcasts it. Every way out here therefore ends on Bitcoin, with a transaction that
    /// spends the same coins, so that at most one of them can ever confirm and the chain follows whichever does.
    ///
    /// <list type="bullet">
    /// <item><b>Fee bump</b> (BtcWithdrawals.FeeBump.cs): the requester has the payment fixed again at a higher fee.</item>
    /// <item><b>Release</b>: the requester gives the withdrawal up. A transaction that sends the withdrawal's coins
    /// back to the vault's own deposit script is fixed next to the payment. When Bitcoin shows it, no payment of the
    /// withdrawal can confirm any more: the withdrawal is closed and its requester has the vBTC back, less the Bitcoin
    /// fee of that transaction, and can request again. If a payment confirms first, the withdrawal is completed as
    /// usual and the release is dead.</item>
    /// <item><b>Takeover</b>: a withdrawal whose newest transaction has sat unconfirmed for
    /// <see cref="BtcAttestRules.StuckPinBlocks"/> blocks no longer keeps its coins to itself. Another withdrawal of
    /// the vault that the free coins cannot pay, and that pays a higher fee rate, is fixed on those coins too. The two
    /// now conflict on Bitcoin: the one that confirms is completed, the other is void and refunded in full. So one
    /// withdrawal with a fee too low to confirm, or one nobody signs, cannot hold a vault's coins for good.</item>
    /// </list>
    ///
    /// None of this needs anyone's judgement. Which transactions are fixed is a function of state and block height,
    /// and which one won is read from a Bitcoin report like every other settlement.
    /// </summary>
    public static partial class BtcWithdrawals
    {
        public const string ReleaseFunction = "VBTCWithdrawalRelease()";

        // ── Who holds a coin ────────────────────────────────────────────────────────────────────────────────

        /// <summary>The references recorded on a coin: the withdrawal it was first pinned for, then those that took it.</summary>
        internal static IEnumerable<string> RefsOn(VaultCoinRow coin)
        {
            if (coin.PinnedToRef != null) yield return coin.PinnedToRef;
            if (coin.AlsoPinnedTo != null)
                foreach (var other in coin.AlsoPinnedTo)
                    if (other != coin.PinnedToRef) yield return other;
        }

        /// <summary>
        /// The withdrawals that hold a coin now: each is still to be paid and has a transaction, not dead, that spends
        /// it. In the order recorded on the coin.
        /// </summary>
        /// <remarks><paramref name="except"/>: a row known to hold it no longer, not read.</remarks>
        internal static List<VaultWithdrawalRow> HoldersOf(VaultCoinRow coin, LiteDatabase? db, string? except = null)
        {
            var holders = new List<VaultWithdrawalRow>();
            foreach (var reference in RefsOn(coin))
            {
                if (except != null && reference == except) continue;
                if (HolderAt(reference, coin.Outpoint, db) is { } row) holders.Add(row);
            }
            return holders;
        }

        /// <summary>Writes onto a coin who holds it now (first holder, then the rest); false when nobody does.</summary>
        internal static bool SetHolders(VaultCoinRow coin, LiteDatabase? db)
        {
            var holders = RefsOn(coin).Select(r => HolderRefAt(r, coin.Outpoint, db)).Where(r => r != null).Select(r => r!).ToList(); // HoldersOf
            coin.PinnedToRef = holders.Count > 0 ? holders[0] : null;
            coin.AlsoPinnedTo = holders.Count > 1 ? holders.Skip(1).ToList() : null;
            return holders.Count > 0;
        }

        // ── Takeover ────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Whether a pinned withdrawal has stopped moving, so that one that pays a higher fee rate may take its coins:
        /// its newest transaction was fixed at least <see cref="BtcAttestRules.StuckPinBlocks"/> blocks ago. A bridge exit's part has
        /// its fee raised by rule instead, and is taken only from <see cref="Globals.ExitPartTakeoverHeight"/> and once the rule can raise it no further
        /// (<see cref="NextExitRaise"/>): a part fixed at a fee Bitcoin will not take, with nothing left to raise, held its
        /// coin (in a one-coin vault, the whole vault) for good. A voided part is fixed again, or its exit failed, as for a
        /// foreign spend (<see cref="VoidExitPart"/>).
        /// </summary>
        private static bool StuckAtAnyRate(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db) =>
            row.State == VaultWithdrawalState.Pinned && StuckAtAnyRate(FixedWithdrawal.Of(row), vfxHeight, db);

        /// <summary>The same by what it says in short: its transactions are not read.</summary>
        private static bool StuckAtAnyRate(FixedWithdrawal pinned, long vfxHeight, LiteDatabase? db)
        {
            if (!PastItsMoving(pinned, vfxHeight)) return false;
            if (!pinned.IsBridgeExit) return true;
            // Every coin it spends is there and held (none orphaned by a Bitcoin reorganisation, which also leaves no raise
            // to build): only then does "no raise" mean it can never be raised again.
            var coins = BtcAttestStore.CoinsAt(pinned.NewestCoins, db); // read at once, for the raise too
            return pinned.NewestCoins.All(o => coins.GetValueOrDefault(o ?? "")?.Status == VaultCoinStatus.Pinned) && NextExitRaise(pinned, db, coins) == null;
        }

        /// <summary>The fee rate a pinned withdrawal's newest live transaction pays; null when it has none.</summary>
        private static long? PaysOf(VaultWithdrawalRow row)
        {
            var newest = row.Pins.LastOrDefault(p => !p.Dead);
            return newest == null ? null : newest.FeeRate > 0 ? newest.FeeRate : row.FeeRate;
        }

        /// <summary><see cref="StuckAtAnyRate(FixedWithdrawal, long, LiteDatabase?)"/> as far as the figures tell: only an exit part's needs its coins read besides.</summary>
        private static bool PastItsMoving(FixedWithdrawal pinned, long vfxHeight)
        {
            // A sweep's fee is raised by rule, like an exit's; it gives its coins to nobody.
            if (pinned.IsSweep || pinned.Pays == null) return false;
            if (pinned.IsBridgeExit) return vfxHeight >= Globals.ExitPartTakeoverHeight && vfxHeight >= pinned.Says.NewestAt + BtcAttestRules.StuckPinBlocks;
            return vfxHeight >= pinned.Says.MovingSince + BtcAttestRules.StuckPinBlocks;
        }

        /// <summary>
        /// The block from which a pinned withdrawal's "has it stopped moving" is counted: its first live transaction,
        /// or a later payment that at least doubled the fee rate of the one the count stood at. Every fee bump used to
        /// start the count again, so a requester raising a small withdrawal by 1 sat/vB every 2,159 blocks kept a
        /// vault's coin for eight times as long, for eight VFX fees (second path audit, 14 October 2026). A raise that
        /// is serious about being confirmed doubles; anything less leaves the count where it was. A release never
        /// restarts it.
        /// </summary>
        internal static long MovingSince(VaultWithdrawalRow row)
        {
            VaultPin? counted = null;
            foreach (var pin in row.Pins.Where(p => !p.Dead && !p.IsRelease))
            {
                var rate = pin.FeeRate > 0 ? pin.FeeRate : row.FeeRate;
                var standing = counted == null ? 0 : (counted.FeeRate > 0 ? counted.FeeRate : row.FeeRate);
                if (counted == null || rate >= 2 * standing) counted = pin;
            }
            return counted?.PinnedAtVfxHeight ?? row.Pins.Where(p => !p.Dead).Select(p => p.PinnedAtVfxHeight).DefaultIfEmpty(row.RequestVfxHeight).Min();
        }

        /// <summary>
        /// The vault's coins a new withdrawal paying <paramref name="feeRate"/> may be fixed on although they are
        /// held: every withdrawal that holds the coin has stopped moving. With each coin, its holders. With
        /// <paramref name="under"/>, only the coins held under that key of the vault (<see cref="BtcAttestStore.ScriptRowOfCoin"/>).
        /// </summary>
        internal static List<(VaultCoinRow Coin, List<FixedWithdrawal> Holders)> TakeableCoins(string scUID, long feeRate, long vfxHeight, LiteDatabase? db,
            VaultDepositScriptRow? under = null) =>
            TakeableAtRate(TakeableCoinsRead(scUID, vfxHeight, db, () => ReadTakeableFacts(scUID, vfxHeight, db)), feeRate, under);

        private static List<(VaultCoinRow Coin, List<FixedWithdrawal> Holders)> TakeableAtRate(
            IEnumerable<TakeableFact> facts, long feeRate, VaultDepositScriptRow? under) =>
            facts.Where(c => c.MinListingPays < feeRate && c.MaxHolderPays < feeRate)
                .Where(c => under == null || string.Equals(c.KeyScriptHex, under.ScriptHex, StringComparison.Ordinal))
                .Select(c => (c.Coin, c.Holders)).ToList();

        /// <summary>
        /// Those of <see cref="TakeableCoins"/> the coin rule could choose for <paramref name="amountSats"/>, whatever free coins it
        /// chooses them with (from Globals.CoinsInValueOrderHeight): the smallest one that covers the amount, and when none does the
        /// largest <see cref="BtcCanonicalWithdrawal.MaxInputs"/>. Chosen from all of them by what the vault's fixed withdrawals say
        /// of their coins (<see cref="HeldCoins"/>), with only the coins chosen read from the store: each read, a vault of many held
        /// up every block that had a withdrawal its free coins could not pay, and with only a share of them read a withdrawal the
        /// rest could pay was not paid. <paramref name="ofExits"/> false: none that an exit part holds. <paramref name="held"/>: what
        /// they are chosen from, by a caller that has it.
        /// </summary>
        internal static List<(VaultCoinRow Coin, List<FixedWithdrawal> Holders)> TakeableCoinsFor(string scUID, long amountSats, long feeRate, long vfxHeight,
            LiteDatabase? db, VaultDepositScriptRow under, bool ofExits = true) =>
            TakeableCoinsFor(HeldCoinsRead(scUID, vfxHeight, db), amountSats, feeRate, vfxHeight, db, under, ofExits);

        private static List<(VaultCoinRow Coin, List<FixedWithdrawal> Holders)> TakeableCoinsFor(HeldCoins held, long amountSats, long feeRate, long vfxHeight,
            LiteDatabase? db, VaultDepositScriptRow under, bool ofExits)
        {
            var byValue = held.Under(under.ScriptHex);
            held.MarkTaken();
            var looked = 0;
            var takes = new List<TakeableFact>();
            var some = new List<HeldCoin>();
            // Takes the first of those between the two that can be taken, in order. A look at one that cannot, as its withdrawals' rows
            // say or as it was found when read, costs that look and nothing else: they may all be of different values, each asked for alone.
            void First(int want, int from, int to)
            {
                while (from < to && takes.Count < want)
                {
                    some.Clear();
                    for (; from < to && some.Count < want - takes.Count; from++)
                    {
                        var coin = byValue[from];
                        if (coin.Taken) continue; // not counted: read again since the fix that took it, the list is without it
                        looked++;                 // counted whether or not this node has read it already
                        if (coin.MaxHolderPays < feeRate && !coin.Refused) some.Add(coin);
                    }
                    if (some.Count == 0) return;
                    takes.AddRange(TakeableAmong(held, some.Select(c => c.Outpoint).ToList(), vfxHeight, db).Where(f => f.MaxHolderPays < feeRate
                        && string.Equals(f.KeyScriptHex, under.ScriptHex, StringComparison.Ordinal) && (ofExits || !f.Holders.Any(h => h.IsBridgeExit))));
                    foreach (var coin in some) coin.Refused = held.Read[coin.Outpoint] == null;
                }
            }
            int covers = 0, end = byValue.Length; // the first covers of them cover the amount
            while (covers < end)
            {
                var middle = (covers + end) / 2;
                if (byValue[middle].Sats >= amountSats) covers = middle + 1;
                else end = middle;
            }
            for (int to = covers, from; to > 0 && takes.Count == 0; to = from) // the smallest first, and of equal ones the first in order
            {
                for (from = to - 1; from > 0 && byValue[from - 1].Sats == byValue[to - 1].Sats;) from--;
                First(1, from, to);
            }
            if (takes.Count == 0) First(BtcCanonicalWithdrawal.MaxInputs, covers, byValue.Length);
            ChargePinWork(vfxHeight, looked / TakeableCoinsPerUnit);
            return takes.Select(c => (c.Coin, c.Holders)).ToList();
        }

        /// <summary>A coin held by withdrawals past the time they are given to move, as their rows say (<see cref="VaultWithdrawalRow.CoinSats"/>), and the highest fee rate they pay.</summary>
        private sealed record HeldCoin(string Outpoint, long Sats, long MadeAtBitcoinHeight, string? KeyScriptHex, long MaxHolderPays)
        {
            /// <summary>One of <see cref="HeldCoins.TakenSince"/> (<see cref="HeldCoins.MarkTaken"/>).</summary>
            public bool Taken;
            /// <summary>Read from the store already, and not to be taken at any rate (<see cref="HeldCoins.Read"/>): counted when it was read, once for as long as a pass keeps it.</summary>
            internal bool Refused;
        }

        /// <summary>What the coins of a vault's stopped withdrawals are chosen from (<see cref="TakeableCoinsFor"/>): once for a retry pass, whatever the amounts and rates.</summary>
        private sealed class HeldCoins
        {
            public string Vault = "";
            /// <summary>The largest first, then the older, then the lower outpoint. An exit part's may still be moving, which only its coins tell.</summary>
            public HeldCoin[] ByValue = Array.Empty<HeldCoin>();
            private Dictionary<string, HeldCoin[]>? _byKey;
            /// <summary>Those held under one key, in the same order.</summary>
            public HeldCoin[] Under(string keyScriptHex) =>
                (_byKey ??= ByValue.GroupBy(c => c.KeyScriptHex ?? "", StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal))
                    .GetValueOrDefault(keyScriptHex) ?? Array.Empty<HeldCoin>();
            /// <summary>Those the pass's fixes have taken since.</summary>
            public readonly HashSet<string> TakenSince = new(StringComparer.Ordinal);
            private Dictionary<string, HeldCoin>? _byOutpoint;
            private int _marked;
            /// <summary>Marks the coins of <see cref="TakenSince"/>: each found by its outpoint after the fix that took it, not every coin a try looks at.</summary>
            public void MarkTaken()
            {
                if (_marked == TakenSince.Count) return;
                _byOutpoint ??= ByValue.ToDictionary(c => c.Outpoint, StringComparer.Ordinal);
                foreach (var outpoint in TakenSince)
                    if (_byOutpoint.TryGetValue(outpoint, out var coin)) coin.Taken = true;
                _marked = TakenSince.Count;
            }
            /// <summary>
            /// The vault's fixed withdrawals. One whose transactions are read later than this (<see cref="FixedWithdrawal.Whole"/>) is
            /// still as it was: a fix these are kept across changes no row but its own.
            /// </summary>
            public VaultFixedRows Rows = null!;
            private readonly Dictionary<string, FixedWithdrawal?> _opened = new(StringComparer.Ordinal);
            /// <summary>The row of a coin's holder, opened once; null when it is not fixed on the vault.</summary>
            public FixedWithdrawal? Holder(string reference)
            {
                if (!_opened.TryGetValue(reference, out var row)) _opened[reference] = row = Rows.Find(reference);
                return row;
            }
            public readonly Dictionary<string, bool> Stopped = new(StringComparer.Ordinal);
            /// <summary>The coins read from the store so far; null for one that cannot be taken at any rate.</summary>
            public readonly Dictionary<string, TakeableFact?> Read = new(StringComparer.Ordinal);
        }

        /// <summary>
        /// The coins of the vault's withdrawals past the time they are given to move, less those a withdrawal still moving spends
        /// too, from the figures of its fixed withdrawals alone (<paramref name="rows"/>: all of them, read already, and
        /// <paramref name="known"/> what <see cref="CoinsOfFixed"/> gives for them: no coin it leaves out is among those chosen from).
        /// Their transactions are not read.
        /// </summary>
        private static HeldCoins ReadHeldCoins(string scUID, long vfxHeight, LiteDatabase? db, VaultFixedRows? rows = null,
            Dictionary<string, (long Sats, long MadeAtBitcoinHeight, string? KeyScriptHex)>? known = null)
        {
            if (rows == null)
            {
                PinnedSetReads++;
                rows = KeptFixedRows.Of(scUID, db);
            }
            var coins = new Dictionary<string, (long MaxHolderPays, bool Moving)>(StringComparer.Ordinal);
            // In one order on every node, that of their references (the store gives them in none), whatever two rows say of a coin both hold.
            // The summed sweeps are not gone through: none ever stops moving, and only a coin of another's that one spends too is asked of them.
            var paying = rows.NotSummed().Where(r => r.Pays != null)
                .Select(r => (Row: r, Moving: !PastItsMoving(r, vfxHeight))).ToList();
            // A stopped one's not on its row yet (one fixed before the height, in the first blocks from it on) are read from the store.
            var read = 0;
            known ??= CoinsOfFixed(paying.Where(p => !p.Moving).Select(p => (p.Row, (IEnumerable<string>)p.Row.Coins)), db, out read);
            foreach (var (row, moving) in paying)
            {
                var pays = row.Pays!.Value;
                foreach (var outpoint in row.Coins)
                {
                    ref var held = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(coins, outpoint, out _);
                    held = (Math.Max(held.MaxHolderPays, pays), held.Moving || moving);
                }
            }
            // Counted as when each was read whole: every transaction a row holds, dead and replaced ones too, with the coins each names.
            ChargeTakeableRead(scUID, vfxHeight, checked((int)rows.Transactions) + checked((int)rows.CoinsNamed) / HeldCoinsPerUnit + read);
            var swept = rows.SweptAmong(coins.Where(c => !c.Value.Moving).Select(c => c.Key));
            var byValue = coins.Where(c => !c.Value.Moving && !swept.Contains(c.Key) && known.TryGetValue(c.Key, out var coin) && coin.Sats > 0)
                .Select(c => new HeldCoin(c.Key, known[c.Key].Sats, known[c.Key].MadeAtBitcoinHeight, known[c.Key].KeyScriptHex, c.Value.MaxHolderPays)).ToArray();
            Array.Sort(byValue, (a, b) => a.Sats != b.Sats ? b.Sats.CompareTo(a.Sats)
                : a.MadeAtBitcoinHeight != b.MadeAtBitcoinHeight ? a.MadeAtBitcoinHeight.CompareTo(b.MadeAtBitcoinHeight) : string.CompareOrdinal(a.Outpoint, b.Outpoint));
            return new HeldCoins { Vault = scUID, ByValue = byValue, Rows = rows };
        }

        /// <summary>
        /// Those of these coins every one of whose holders has stopped moving, in the order given, each as
        /// <see cref="ReadTakeableFacts"/> has it: read from the store, once for as long as a pass keeps them.
        /// </summary>
        private static List<TakeableFact> TakeableAmong(HeldCoins held, List<string> outpoints, long vfxHeight, LiteDatabase? db)
        {
            bool Stopped(FixedWithdrawal row)
            {
                // An exit part's coins are read to tell whether it has stopped, too.
                if (row.IsBridgeExit) ChargeHeldCoinRead(row.Ref, row.NewestCoins.Count, vfxHeight);
                if (!held.Stopped.TryGetValue(row.Ref, out var stopped)) held.Stopped[row.Ref] = stopped = StuckAtAnyRate(row, vfxHeight, db);
                return stopped;
            }
            foreach (var outpoint in outpoints) ChargeHeldCoinRead(outpoint, 1, vfxHeight);
            var unread = outpoints.Where(o => !held.Read.ContainsKey(o)).ToList();
            var coins = unread.Count == 0 ? new Dictionary<string, VaultCoinRow>() : BtcAttestStore.CoinsAt(unread, db);
            foreach (var outpoint in unread)
            {
                held.Read[outpoint] = null;
                var coin = coins.GetValueOrDefault(outpoint);
                if (coin == null || coin.Status != VaultCoinStatus.Pinned || coin.SmartContractUID != held.Vault || coin.ValueSats <= 0) continue;
                // As HoldersOf reads them, from the vault's fixed withdrawals read already.
                var holders = RefsOn(coin).Select(r => string.IsNullOrEmpty(r) ? null : held.Holder(r))
                    .Where(r => r != null && r.Coins.Contains(coin.Outpoint)).Select(r => r!).ToList();
                if (holders.Count == 0 || !holders.All(Stopped)) continue;
                var pays = holders.Select(h => h.Pays!.Value).ToList();
                held.Read[outpoint] = new TakeableFact(coin, holders, pays.Min(), pays.Max(), BtcAttestStore.ScriptRowOfCoin(coin, db)?.ScriptHex);
            }
            return outpoints.Select(o => held.Read[o]).Where(f => f != null).Select(f => f!).ToList();
        }

        /// <summary>
        /// At a block's start, from Globals.CoinsInValueOrderHeight: what the coins of each fixed withdrawal, exit part and sweep are worth is
        /// written on its row (<see cref="VaultWithdrawalRow.CoinSats"/>), once for as long as it is fixed on them. The oldest
        /// first, <see cref="NotedPerBlock"/> a block, and from Globals.SweepsInTurnHeight as many as a block can fix (<see cref="NotedPerBlockInTurns"/>):
        /// long before any fixed from the height on stops moving, and those fixed before it
        /// in the blocks after it, their coins read from the store until then (<see cref="CoinsOfFixed"/>). What a coin is worth, and the script it pays, never change; the
        /// Bitcoin height it was made at can, and is written again with the coin (BtcAttestStore.NoteCoinHeights).
        /// </summary>
        private static void NoteCoins(long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.CoinsInValueOrderHeight) return;
            var inTurns = vfxHeight >= Globals.SweepsInTurnHeight;
            var (noted, most) = (0, NotedPerBlockForTests ?? (inTurns ? NotedPerBlockInTurns : NotedPerBlock));
            var (rowCharge, coinCharge) = inTurns ? (PinFixCharge, PinCoinWriteCharge) : (NotedRowCharge, 1);
            var keyOf = new Dictionary<string, string?>(StringComparer.Ordinal); // each coin's key, once per script
            foreach (var row in BtcAttestStore.WithdrawalsWithCoinsToNote(most / rowCharge + 1, db)) // no more rows than that fit in a block's share
            {
                if (noted >= most) return;
                var live = row.LiveCoins();
                var coins = BtcAttestStore.CoinsAt(live, db);
                row.CoinSats = live.Select(o => coins.GetValueOrDefault(o)?.ValueSats ?? 0).ToList();
                row.CoinHeights = live.Select(o => coins.GetValueOrDefault(o)?.CreatedInHeight ?? 0).ToList();
                // None for an exit part with transactions on the coins of two keys (ReviveVoidedExitParts): its coins are read (CoinsOfFixed).
                var keys = coins.Values.Select(c => KeyScriptOf(c, keyOf, db)).Distinct(StringComparer.Ordinal).ToList();
                row.CoinsKeyScriptHex = keys.Count == 1 ? keys[0] : null;
                BtcAttestStore.SaveWithdrawal(row, db);
                noted += rowCharge + coinCharge * live.Count;
            }
        }

        /// <summary>Pinned-set reads of <see cref="ReadTakeableFacts"/> on this thread (tests).</summary>
        [ThreadStatic] internal static long PinnedSetReads;

        /// <summary>
        /// What <see cref="TakeableCoins"/> needs at every fee rate, read once: each coin a stuck withdrawal's live transaction
        /// spends, in outpoint order, with its holders, the lowest rate paid by a stuck withdrawal that spends it and the
        /// highest paid by its holders. Only coins all of whose holders have stopped moving are kept. A rate then takes a
        /// coin when both figures are below it: exactly the coins the stuck withdrawals paying less than it spend, whose
        /// holders all pay less than it. Read per rate, a vault's pinned withdrawals were read again for every rate a
        /// block's requests asked at. With each coin, the key it is held under (<see cref="BtcAttestStore.ScriptRowOfCoin"/>),
        /// looked up once per script in the read: looked up by each withdrawal that may take the coins, the key of every coin
        /// was read again for every request. Each withdrawal row is read once in the read, as a stopped withdrawal listing coins
        /// and as the holder of each coin it holds, and whether it has stopped moving is worked out once: read again for every
        /// coin (as <see cref="HoldersOf"/> reads), a row of many coins and transactions was decoded once per coin.
        /// From Globals.CoinsInValueOrderHeight a block chooses none of them from it, but as <see cref="TakeableCoinsFor"/> does.
        /// </summary>
        private static List<TakeableFact> ReadTakeableFacts(string scUID, long vfxHeight, LiteDatabase? db)
        {
            PinnedSetReads++;
            var result = new List<TakeableFact>();
            var keyOfScript = new Dictionary<string, string?>(StringComparer.Ordinal);
            var rowOf = new Dictionary<string, VaultWithdrawalRow?>(StringComparer.Ordinal);
            var holderOf = new Dictionary<string, FixedWithdrawal>(StringComparer.Ordinal);
            var stoppedOf = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool Stopped(VaultWithdrawalRow row)
            {
                if (!stoppedOf.TryGetValue(row.Ref, out var stopped)) stoppedOf[row.Ref] = stopped = StuckAtAnyRate(row, vfxHeight, db);
                return stopped;
            }
            // HoldersOf, with each row read once: nothing is written while the list is read.
            List<VaultWithdrawalRow> Holders(VaultCoinRow coin)
            {
                var found = new List<VaultWithdrawalRow>();
                foreach (var reference in RefsOn(coin))
                {
                    if (string.IsNullOrEmpty(reference)) continue; // as BtcAttestStore.Withdrawal reads it: no row
                    if (!rowOf.TryGetValue(reference, out var row)) rowOf[reference] = row = BtcAttestStore.Withdrawal(reference, db);
                    if (row != null && row.State == VaultWithdrawalState.Pinned && row.Pins.Any(p => !p.Dead && p.Inputs.Contains(coin.Outpoint)))
                        found.Add(row);
                }
                return found;
            }
            var lowestListing = new SortedDictionary<string, long>(StringComparer.Ordinal);
            var pinned = BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Pinned, db);
            foreach (var row in pinned) rowOf.TryAdd(row.Ref, row);
            foreach (var row in pinned)
            {
                if (PaysOf(row) is not long pays || !Stopped(row)) continue;
                foreach (var outpoint in row.Pins.Where(p => !p.Dead).SelectMany(p => p.Inputs))
                    lowestListing[outpoint] = lowestListing.TryGetValue(outpoint, out var low) ? Math.Min(low, pays) : pays;
            }
            var coins = BtcAttestStore.CoinsAt(lowestListing.Keys, db); // read at once: one search of the store each was most of the cost
            foreach (var (outpoint, minListing) in lowestListing)
            {
                var coin = coins.GetValueOrDefault(outpoint);
                if (coin == null || coin.Status != VaultCoinStatus.Pinned || coin.SmartContractUID != scUID || coin.ValueSats <= 0) continue;
                var holders = Holders(coin);
                if (holders.Count == 0) continue;
                long maxHolderPays = 0;
                var stuck = true;
                foreach (var holder in holders)
                {
                    if (PaysOf(holder) is not long pays || !Stopped(holder)) { stuck = false; break; } // somebody who holds it is still moving
                    maxHolderPays = Math.Max(maxHolderPays, pays);
                }
                if (!stuck) continue;
                var script = coin.ScriptHex ?? "\0" + coin.SmartContractUID;   // a coin with no script is its vault's first key's
                if (!keyOfScript.TryGetValue(script, out var keyScript))
                    keyOfScript[script] = keyScript = BtcAttestStore.ScriptRowOfCoin(coin, db)?.ScriptHex;
                result.Add(new TakeableFact(coin, holders.Select(h => holderOf.TryGetValue(h.Ref, out var holder) ? holder : holderOf[h.Ref] = FixedWithdrawal.Of(h)).ToList(),
                    minListing, maxHolderPays, keyScript));
            }
            return result;
        }

        private sealed record TakeableFact(VaultCoinRow Coin, List<FixedWithdrawal> Holders, long MinListingPays, long MaxHolderPays, string? KeyScriptHex);

        /// <summary>
        /// The last block a waiting withdrawal is kept at, past its ordinary window, because the coins it waits for are
        /// held by a withdrawal that pays a lower fee rate and has not stopped moving yet: the block after which that
        /// one can be taken from, plus the blocks until the next retry. 0 when it waits for nothing of the kind.
        /// A waiting request lives 360 blocks and a withdrawal stops moving after
        /// <see cref="BtcAttestRules.StuckPinBlocks"/>: without this a request made early ran out of its window first
        /// and had to be made again at the right moment. Its requester can still cancel it at any time.
        /// Not kept for a destination that is an address of its own vault (<see cref="OwnVaultDestination"/>, judged at
        /// <paramref name="atHeight"/>, the next block when not given): it is refused those coins too, and only waits for its refund.
        /// </summary>
        internal static long KeptForTakeoverUntil(VaultWithdrawalRow waiting, IEnumerable<FixedWithdrawal> pinnedOnItsVault, long? atHeight = null)
        {
            var height = atHeight ?? (Globals.LastBlock?.Height ?? 0) + 1;
            if (!CanWaitForTakeover(waiting, height)) return 0;
            return UnderCurrentKey(waiting.SmartContractUID, PinsWaitedFor(pinnedOnItsVault, height).Where(p => p.Pays < waiting.FeeRate).OrderByDescending(p => p.Until))
                .Select(p => p.Until).FirstOrDefault();
        }

        /// <summary>
        /// The lowest fee rate among the vault's fixed withdrawals that keep one waiting for them at <paramref name="vfxHeight"/>
        /// (long.MaxValue: none does). A waiting one is kept at that block (<see cref="KeptForTakeoverUntil"/> is not before it) when
        /// it pays more than this. One answer for all the waiting requests of the vault at this block's start.
        /// </summary>
        internal static long LowestRateWaitedFor(string scUID, IEnumerable<FixedWithdrawal> pinnedOnTheVault, long vfxHeight) =>
            UnderCurrentKey(scUID, PinsWaitedFor(pinnedOnTheVault, vfxHeight).Where(p => p.Until >= vfxHeight).OrderBy(p => p.Pays))
                .Select(p => p.Pays).DefaultIfEmpty(long.MaxValue).First();

        /// <summary>The same from all the vault's fixed rows, only those opened that can be the one.</summary>
        private static long LowestRateWaitedFor(string scUID, VaultFixedRows fixedOnTheVault, long vfxHeight) =>
            UnderCurrentKey(scUID, PinsWaitedFor(fixedOnTheVault.MovingFrom(
                vfxHeight - BtcAttestRules.StuckPinBlocks - BtcAttestRules.TakeRetryBlocks, vfxHeight >= Globals.ExitFeeWorkHeight), vfxHeight)
                .Where(p => p.Until >= vfxHeight))
                .Select(p => p.Pays).DefaultIfEmpty(long.MaxValue).First();

        /// <summary>Whether a waiting withdrawal may take another's coins at all, and so waits for them.</summary>
        private static bool CanWaitForTakeover(VaultWithdrawalRow waiting, long vfxHeight) =>
            !waiting.IsBridgeExit && waiting.State == VaultWithdrawalState.Waiting && !string.IsNullOrEmpty(waiting.DestinationScriptHex)
            && OwnVaultDestination(waiting, vfxHeight, null) == null;

        /// <summary>Each fixed withdrawal that can be taken once it stops moving, the fee rate it pays, and the last block one that pays more is kept for it.</summary>
        private static IEnumerable<(FixedWithdrawal Row, long Pays, long Until)> PinsWaitedFor(IEnumerable<FixedWithdrawal> pinnedRows, long vfxHeight)
        {
            foreach (var pinned in pinnedRows)
            {
                if (pinned.IsSweep || pinned.Pays is not { } pays) continue;
                if (pinned.IsBridgeExit && vfxHeight < Globals.ExitPartTakeoverHeight) continue;
                // An exit part counts from its newest transaction: then it is either raised (and counted again from the
                // raise) or can be raised no further and is taken.
                var from = pinned.IsBridgeExit ? pinned.Says.NewestAt : pinned.Says.MovingSince;
                var until = from + BtcAttestRules.StuckPinBlocks + BtcAttestRules.TakeRetryBlocks;
                // Expiry runs before this block's raises. Wait for a late turn only if its replacement
                // can still be built with the coins on hand and the change they require.
                if (until < vfxHeight && vfxHeight >= Globals.ExitFeeWorkHeight && pinned.IsBridgeExit && NextExitRaise(pinned, null) != null)
                    until = vfxHeight;
                yield return (pinned, pays, until);
            }
        }

        /// <summary>
        /// Only the newest transaction has to be under the current key. A single key noted for all live
        /// inputs also covers that transaction. A row spanning keys still needs its newest coins read.
        /// </summary>
        private static IEnumerable<(FixedWithdrawal Row, long Pays, long Until)> UnderCurrentKey(string scUID, IEnumerable<(FixedWithdrawal Row, long Pays, long Until)> pins)
        {
            var current = BtcAttestStore.ScriptRowForVault(scUID);
            if (current?.ScriptHex == null)
            {
                foreach (var pin in pins) yield return pin;
                yield break;
            }

            // Try the first row alone. Only a long run of replaced keys needs larger reads.
            var keys = new Dictionary<string, string?>(StringComparer.Ordinal);
            using var rest = pins.GetEnumerator();
            var group = new List<(FixedWithdrawal Row, long Pays, long Until, string? Key)>();
            var firstCoins = new List<string>();
            for (int size = 1; ; size = size == 1 ? 32 : Math.Min(size * 2, 1_000))
            {
                group.Clear();
                firstCoins.Clear();
                while (group.Count < size && rest.MoveNext())
                {
                    var (row, pays, until) = rest.Current;
                    if (row.NewestCoins.Count == 0) continue;
                    var key = NotedKey(row);
                    if (size == 1 && key == null && row.NewestCoins.Count > 1)
                    {
                        if (BtcVaultKeys.CoinsUnderCurrentKey(row.NewestCoins, current))
                        {
                            yield return (row, pays, until);
                            yield break;
                        }
                        size = 32;
                        continue;
                    }
                    group.Add((row, pays, until, key));
                    if (key == null) firstCoins.Add(row.NewestCoins[0]);
                    else if (key == current.ScriptHex) break; // nothing later can be first
                }
                if (group.Count == 0) yield break;
                var coins = firstCoins.Count == 0 ? null : BtcAttestStore.CoinsAt(firstCoins);
                foreach (var (row, pays, until, key) in group)
                {
                    if (key != null)
                    {
                        if (key != current.ScriptHex) continue;
                    }
                    else
                    {
                        var newest = row.NewestCoins;
                        if (string.IsNullOrEmpty(newest[0]) || !coins!.TryGetValue(newest[0], out var first)) continue;
                        // Same shortcut for the current script as ReadKeyOfCoins. A scriptless
                        // coin needs the vault's first key, even if another vault shares this read.
                        if (!(first.ScriptHex is { Length: > 0 } script && script.ToLowerInvariant() == current.ScriptHex)
                            && KeyScriptOf(first, keys, null) != current.ScriptHex) continue;
                        if (newest.Count > 1 && !BtcVaultKeys.CoinsUnderCurrentKey(newest, current)) continue;
                    }
                    yield return (row, pays, until);
                    yield break;
                }
            }

            static string? NotedKey(FixedWithdrawal row)
            {
                // NoteCoins records zero for a missing coin even if it can name a key.
                var live = row.Coins.Count;
                return live != 0 && row.Says.CoinSats is { } sats && sats.Count == live
                    && row.Says.CoinHeights?.Count == live && !sats.Exists(s => s == 0)
                    ? row.Says.CoinsKeyScriptHex : null;
            }
        }

        /// <summary>
        /// The first block at which a waiting withdrawal is closed and refunded if it is still not pinned: the next one at
        /// the earliest for a request past its window that the last block left waiting (OnBlockStart closes only so many).
        /// </summary>
        /// <remarks>
        /// For the node's own views only (never consensus): a vault's pinned withdrawals are read once while the store is not
        /// written, not once for each waiting request a listing describes (<see cref="PinnedForViews"/>).
        /// </remarks>
        public static long ExpiresAtVfxHeight(VaultWithdrawalRow waiting, LiteDatabase? db = null) =>
            Math.Max(waiting.RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS,
                Math.Max(waiting.IsBridgeExit ? 0 : KeptForTakeoverUntil(waiting, PinnedForViews(waiting.SmartContractUID, db)),
                    HeldBackUntried(waiting, (Globals.LastBlock?.Height ?? 0) + 1) ? (Globals.LastBlock?.Height ?? 0) + 1 : waiting.IsBridgeExit ? 0 : Globals.LastBlock?.Height ?? 0)) + 1; // the next block tries it first

        private static readonly object _viewPinnedLock = new();
        private static (string Vault, LiteDatabase? Db, long Version, List<FixedWithdrawal> Rows)? _viewPinned;

        /// <summary>The vault's pinned withdrawals for a view, the last vault's kept while the store's write version has not moved. Only read.</summary>
        private static List<FixedWithdrawal> PinnedForViews(string scUID, LiteDatabase? db)
        {
            var version = BtcAttestStore.WritesVersion;
            lock (_viewPinnedLock)
                if (_viewPinned is { } kept && kept.Vault == scUID && ReferenceEquals(kept.Db, db) && kept.Version == version) return kept.Rows;
            var rows = FixedWithdrawal.OfVault(scUID, db);
            lock (_viewPinnedLock) _viewPinned = (scUID, db, version, rows);
            return rows;
        }

        /// <summary>
        /// Every <see cref="BtcAttestRules.TakeRetryBlocks"/> blocks the withdrawals still waiting for coins are tried
        /// again: nothing else tells them that a withdrawal holding the vault's coins has just stopped moving (time
        /// passing changes no coin). In the order of every retry. From Globals.WithdrawalMatchBudgetHeight no more than the block's budget
        /// can try are read, in that order (exit parts first): read whole, every waiting row was read and tried, 7 s at 100,000.
        /// </summary>
        private static void RetryWaitingForTakeover(long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight >= Globals.WithdrawalMatchBudgetHeight) { RetryPass(vfxHeight, db); return; }
            if (vfxHeight % BtcAttestRules.TakeRetryBlocks != 0) return;
            // And a bridge exit's part reopened after its transactions were voided: its wait ends with Bitcoin's height,
            // whether or not its vault's coins move. From Globals.DepthAtCreditHeight every waiting exit part: a coin that
            // was too young to pay it matures with Bitcoin's height too, without a coin of its vault moving.
            var everyExit = vfxHeight >= Globals.DepthAtCreditHeight;
            // Each vault's figures, coins and payments are read once for its rows (RetryReadsOnce), not once per row.
            using (RetryReadsOnce(db))
                foreach (var waiting in InTurn(BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Waiting, db).Where(w => !w.IsBridgeExit || w.ReopenedAtBitcoinHeight > 0 || everyExit)))
                {
                    BeginRowReads();
                    TryPin(waiting, vfxHeight, db);
                }
        }

        // The index starts at "0", before the first exit key. The mapper stores an empty string as null (idle).
        private const string RetryPassStart = "0";

        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight, the retry of every waiting row as one pass with its place kept in the state: a 30th block
        /// starts it when none is running. An overflow of the report's exit holds can start one earlier. Each block's start goes on
        /// from the kept place, in the retry's order (exit parts first, the higher fee rate, the earlier request, the tag),
        /// one row at least, until the block's start has counted a quarter of the budget while
        /// held rows or a large vault's rows wait to be tried in the block, and its half (<see cref="StartShare"/>) when nothing else waits;
        /// it ends at the last row. A pass still running at the next 30th block goes on. Rows this retry does not try (an exit part not
        /// reopened, before Globals.DepthAtCreditHeight) are passed over, no more read than four times the rows it may try. Read from the
        /// top each time, rows that can never be paid at a high rate kept every row behind them from this retry for good.
        /// From Globals.CoinWaitsCountedHeight a block's part does not end with its share: it holds the other rows of its page for their
        /// turn (<see cref="HoldForItsTurn"/>). A page is more rows than a block can carry requests
        /// (BlockWithdrawalCap.MaxWithdrawalsPerBlock), so the pass comes to its end whatever is asked meanwhile. Stopped at its share, it
        /// got on by six rows a block among requests on vaults of two thousand young coins each, fewer than came in.
        /// </summary>
        private static void RetryPass(long vfxHeight, LiteDatabase? db)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return;
            var after = meta.RetryPassAfter;
            if (after == null && vfxHeight % BtcAttestRules.TakeRetryBlocks != 0) return;
            var everyExit = vfxHeight >= Globals.DepthAtCreditHeight;
            // Before the depth rule a never-pinned part can still have a deferred payment. Check
            // once per vault as the page is selected. Parts with nothing to match count only toward
            // the read limit, leaving the same number of tries for the requests behind them.
            Dictionary<string, bool>? payments = null;
            bool Tried(VaultWithdrawalRow w)
            {
                if (!w.IsBridgeExit || w.ReopenedAtBitcoinHeight > 0 || everyExit) return true;
                if (!Matchable(w, vfxHeight)) return false;
                payments ??= new(StringComparer.Ordinal);
                if (!payments.TryGetValue(w.SmartContractUID, out var any))
                    payments[w.SmartContractUID] = any = HasRememberedPayment(w, vfxHeight, db);
                return any;
            }
            // A quarter of the budget while rows of earlier blocks wait for the held rows' tries or a large vault's part in this block, so
            // neither starves the other within the start's half; the whole half when nothing else waits.
            var othersWait = vfxHeight % BtcAttestRules.TakeRetryBlocks != 0 && BtcAttestStore.HeldInOrder(1, db).Count > 0 || BtcAttestStore.FirstInTurns(1, db).Count > 0;
            var share = othersWait ? StartShareNow / 2 : StartShareNow;
            var most = (int)Math.Max(1, share / PinTryCharge);
            var from = string.IsNullOrEmpty(after) || after == RetryPassStart ? null : after;
            var (rows, end) = BtcAttestStore.WaitingInRetryOrderAfter(from, most, Tried, 4 * most, db);
            string? last = after ?? RetryPassStart;
            var stopped = false;
            var budget = _pinBudget;
            if (budget != null) budget.InRetry = true;
            try
            {
                // A row that needs what its vault spent lately read goes to the held rows, for the vault's turn there: tried here, one vault
                // that spent thousands of coins ended the pass's share with one row a block, and the pass never came to its end.
                using (LeavingCoinReads())
                using (RetryReadsOnce(db))
                    foreach (var waiting in rows)
                    {
                        var shareCounted = budget != null && budget.StartWork >= share;
                        var holds = vfxHeight >= Globals.CoinWaitsCountedHeight && MatchBudgeted(vfxHeight, db);
                        if (shareCounted && !holds) { stopped = true; break; }
                        last = BtcAttestStore.RetryOrderKey(waiting) ?? last;
                        if (!Tried(waiting)) continue;
                        if (shareCounted) { HoldForItsTurn(waiting, budget!, vfxHeight, db); continue; }
                        BeginRowReads();
                        var before = budget?.Used ?? 0;
                        TryPin(waiting, vfxHeight, db, periodicRetry: true);
                        if (budget != null) budget.StartWork += budget.Used - before; // all of a try's work, its matching too
                    }
            }
            finally { if (budget != null) budget.InRetry = false; }
            var next = !stopped && end ? null : last;
            RetryPassRowsForTests += rows.Count;
            if (meta.RetryPassAfter == next) return;
            meta = BtcAttestStore.GetMeta(db)!;
            meta.RetryPassAfter = next;
            BtcAttestStore.SaveMeta(meta, db);
        }

        /// <summary>
        /// A waiting row the retry comes to with its share counted: held, an exit whole, as if the block's budget had held it back. The held rows' tries
        /// go by the longest held and by the vaults in turn, and one held is not closed before it is tried or its window is over; one held past its
        /// window (kept for another withdrawal's coins) is not closed before it is tried (<see cref="ClosesUntried"/>). Not one held already, which keeps its place.
        /// </summary>
        private static void HoldForItsTurn(VaultWithdrawalRow row, PinBudget budget, long vfxHeight, LiteDatabase? db)
        {
            if (row.State != VaultWithdrawalState.Waiting || HeldSince(row) != null || row.CancelRequestedAtVfxHeight != null
                || string.IsNullOrEmpty(row.DestinationScriptHex)) return;
            var held = new List<VaultWithdrawalRow> { row };
            if (row.IsBridgeExit)
            {
                if (!FirstTryOfExit(row)) return;
                held = BtcAttestStore.ExitParts(row.RequestHash, row.RequestVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
                if (held.Any(p => p.CancelRequestedAtVfxHeight != null)) return;
            }
            foreach (var part in held.Where(p => p.State == VaultWithdrawalState.Waiting))
            {
                budget.Used += HoldCharge;
                budget.StartWork += HoldCharge;
                NoteWaiting(part, PinBudgetWaitingReason, vfxHeight, db);
            }
        }

        /// <summary>What holding a row for its turn counts (<see cref="HoldForItsTurn"/>): one write, and nothing of its vault read.</summary>
        private const int HoldCharge = 1;

        /// <summary>Tests only: the rows the retry pass has read.</summary>
        internal static long RetryPassRowsForTests;

        // ── Release ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Bitcoin shows a withdrawal's release: its coins are back in the vault (as a new coin, less the fee) and no
        /// payment of it can confirm. It is closed; its requester is refunded the amount less that Bitcoin fee, and the
        /// fee is added back to the owner's figure, so the one fee the vault paid is charged to the requester alone.
        /// </summary>
        private static void CloseReleased(VaultWithdrawalRow row, VaultPin release, Transaction report, long vfxHeight, LiteDatabase? db, string? why = null)
        {
            OnClosingForTests?.Invoke(row, db);
            row.State = VaultWithdrawalState.Released;
            row.SettledTxid = release.Txid;
            row.ClosedAtVfxHeight = vfxHeight;
            row.WaitingReason = why ?? $"its requester released it: Bitcoin transaction {release.Txid} returned its coins to the vault";
            BtcAttestStore.SaveWithdrawal(row, db);
            ReleasePinnedCoins(row, db);
            CloseWhatRestedOnItsOtherTransactions(row, release.Txid, vfxHeight, db);

            var request = VBTCWithdrawalRequest.GetByTransactionHash(row.RequestHash, row.SmartContractUID);
            if (request != null && request.IsCompleted) return;
            if (request == null)
                ErrorLogUtility.LogError($"Withdrawal {row.Ref} released by {release.Txid} but its request row is missing; refunding from the attested record.", "BtcWithdrawals.CloseReleased()");
            else
            {
                request.Status = VBTCWithdrawalStatus.Cancelled;
                request.IsCompleted = true;
                VBTCWithdrawalRequest.Save(request, true);
            }

            // The row here holds the requester and the amount: the refund does not depend on the other table.
            // What is still held for the request: its amount, less a share of it that was already paid back to its requester.
            // The fee is charged to the requester out of that and no further: only what it was charged is added back to
            // the owner's figure, and the vault bears a fee above it.
            var escrowed = row.AmountSats - TakeBackReturnedShare(row, db);
            var feeSats = Math.Min(Math.Max(release.FeeSats, 0), escrowed); // validation holds the fee within the amount
            var refund = (escrowed - feeSats) / BtcAttestBalance.SatsPerBtc;
            BtcAttestStore.AddReleaseFee(row.SmartContractUID, feeSats, db);
            if (refund > 0M && !StateData.RefundVbtcWithdrawalEscrow(row.SmartContractUID, row.Requester, refund))
                ErrorLogUtility.LogError($"Refund of {refund} to {row.Requester} on {row.SmartContractUID} could not be written.", "BtcWithdrawals.CloseReleased()");
            if (request != null) NoteOnLocalRecord(request, completed: false);
            SCLogUtility.Log($"vBTC withdrawal {row.RequestHash} on {row.SmartContractUID} released by Bitcoin transaction {release.Txid} (reported in {report?.Hash}): {refund} refunded to {row.Requester}, {feeSats} sats of Bitcoin fee kept from it.",
                "BtcWithdrawals.CloseReleased()");
        }
    }
}
