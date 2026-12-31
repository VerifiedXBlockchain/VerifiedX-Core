using LiteDB;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// How deep a credited coin must be buried before its vault's owner can spend it. A deposit is credited once buried
    /// under <see cref="BtcAttestRules.Depth"/> headers, the same for 0.001 BTC and 10,000 BTC, and could be transferred,
    /// withdrawn or locked for the bridge at once. A Bitcoin reorganisation deeper than that took the deposit back after the
    /// vBTC had moved on, and the vault's other holders carried the loss; its cost does not depend on the deposit, so a large
    /// deposit made it worth trying.
    ///
    /// A reorganisation undoes whole blocks, so the depth a coin needs is set by everything its block credited to vaults:
    /// splitting a deposit into many outputs, or over several vaults, gains nothing. A coinbase needs Bitcoin's own 100
    /// blocks. A coin the vault's own signers made (a withdrawal's change, a sweep) needs nothing more. A coin still counts in
    /// what its vault holds (it backs the vault's vBTC and its share of any shortfall); only what its owner can spend waits.
    /// Coins credited before <see cref="Globals.DepositMaturityHeight"/> are not judged by it.
    /// </summary>
    public static class BtcDepositMaturity
    {
        private const long SatsPerBtc = 100_000_000L;
        /// <summary>The most any coin waits, in Bitcoin blocks (about a day).</summary>
        public const int MostRequired = 144;

        /// <summary>
        /// The depth a block's credits need, by what the block credited to vaults in all: the usual depth up to 10 BTC, then
        /// 12 blocks up to 100 BTC, 36 up to 1,000 BTC and 144 above. Ordinary deposits never wait longer than they do today.
        /// </summary>
        /// <summary>What a block may credit and still need only the usual depth: an ordinary deposit's reorg risk.</summary>
        public const long UsualTierSats = 10 * SatsPerBtc;

        public static int ForCredit(long sats) =>
            Math.Max(BtcAttestRules.Depth,
                sats <= UsualTierSats ? BtcAttestRules.Depth
                : sats <= 100 * SatsPerBtc ? 12
                : sats <= 1_000 * SatsPerBtc ? 36
                : MostRequired);

        /// <summary>The depth <paramref name="coin"/> needs before its owner can spend it, by its own kind and its block's credits.</summary>
        public static int RequiredDepth(VaultCoinRow coin, LiteDatabase? db = null, Dictionary<long, long>? credits = null)
        {
            if (coin.RequiredDepthAtCredit > 0) return coin.RequiredDepthAtCredit;
            if (coin.IsCoinbase) return Math.Max(BtcAttestRules.Depth, BtcAttestRules.CoinbaseMaturity);
            if (coin.VaultMade) return BtcAttestRules.Depth;
            long credit;
            if (credits == null) credit = BlockCreditSats(coin.CreatedInHeight, db);
            else if (!credits.TryGetValue(coin.CreatedInHeight, out credit)) credits[coin.CreatedInHeight] = credit = BlockCreditSats(coin.CreatedInHeight, db);
            return ForCredit(credit);
        }

        /// <summary>
        /// The depth a deposit credited in the Bitcoin block at <paramref name="height"/> needs, fixed when it is credited (from
        /// <see cref="Globals.DepthAtCreditHeight"/>). An ordinary block (no more than the usual tier, 10 BTC) needs the usual
        /// depth, whatever came before it. A larger one is counted with the larger blocks of the <see cref="MostRequired"/>
        /// before it, as one reorganisation would undo them together: for each such earlier block, the depth their sum asks
        /// less the blocks between, so a deposit split over several blocks is spendable no sooner than made in one, and no
        /// coin waits past the deepest of them. Ordinary deposits are never held up by others' earlier blocks.
        /// </summary>
        public static int DepthAtCredit(long height, Func<long, long> creditOf)
        {
            var own = creditOf(height);
            var depth = ForCredit(own);
            if (depth <= BtcAttestRules.Depth) return depth;
            var sum = own;
            for (var b = height - 1; b > height - MostRequired && b >= 0; b--)
            {
                var credit = creditOf(b);
                if (ForCredit(credit) <= BtcAttestRules.Depth) continue;
                sum += credit;
                depth = Math.Max(depth, ForCredit(sum) - (int)(height - b));
            }
            return depth;
        }

        /// <summary>What the Bitcoin block at <paramref name="bitcoinHeight"/> credited to every vault, its vaults' own change left out.</summary>
        /// From <see cref="Globals.VaultFiguresHeight"/> it is one row kept in state (<see cref="VaultFigures"/>): reading
        /// every coin a block made, for every coin of every vault whose maturity is asked, let anyone who paid many small
        /// outputs to any vault slow every node.
        public static long BlockCreditSats(long bitcoinHeight, LiteDatabase? db = null) =>
            VaultFigures.CreditSats(bitcoinHeight, db)
            ?? Coins(db).Find(c => c.CreatedInHeight == bitcoinHeight)
                .Where(c => !c.VaultMade && c.Status != VaultCoinStatus.Orphaned)
                .Sum(c => c.ValueSats);

        /// <summary>
        /// The Bitcoin height (as events-through plus the usual depth) from which the coin's owner can spend it: its block
        /// plus the depth it needs, and for a coin the vault made, no sooner than every coin its transaction spent could
        /// be spent. Worked out when read, from the credits the chain holds then, so a backfill that adds to an older
        /// block's credits lengthens the wait of change made from that block's deposits too. 0 for a coin credited before
        /// <see cref="Globals.DepositMaturityHeight"/>.
        /// </summary>
        public static long SpendableFrom(VaultCoinRow coin, LiteDatabase? db = null) => new Reading(db).SpendableFrom(coin);

        /// <summary>
        /// Whether <paramref name="coin"/> is buried as deep as it needs. Depth is read from the events-through height plus
        /// the usual depth (the attested headers bury every reported block that deep): it only moves back in a rewind,
        /// which takes the coins above it back anyway. A caller that asks about several coins makes one <see cref="Reading"/> for them.
        /// </summary>
        public static bool Mature(VaultCoinRow coin, AttestationMetaRow? meta, LiteDatabase? db = null) => new Reading(db).Mature(coin, meta);

        /// <summary>
        /// What has been read to tell how long coins wait: each block's credits, and for each transaction how long the coins it spent
        /// wait. A coin a vault made waits for every coin its transaction spent, and those for the coins theirs spent: the outputs of one
        /// transaction share that answer, and so do the coins of a search and the searches of a block. Kept as long as no coin is written
        /// but to hold or free it (<see cref="BtcAttestStore.CoinsVersion"/>), which changes none of it. Whether a coin can be spent now is
        /// told by the payments of the last <see cref="MostRequired"/> Bitcoin blocks: what was made before them holds nothing back any
        /// more, however long the vault has been paying from its own change. What the vault spent in those is read at once: asked for one
        /// payment at a time, thousands of them one after another took many times as long.
        /// </summary>
        internal sealed class Reading
        {
            private readonly LiteDatabase? _db;
            /// <summary>Told of each vault whose spent coins are read, with how many there were.</summary>
            private readonly Action<string, int>? _noteRead;
            private readonly Dictionary<long, long> _credits = new();
            /// <summary>For the coins of a vault a transaction spent in a block: from when the last of them can be spent.</summary>
            private readonly Dictionary<SpentCoins, long> _spendableFrom = new();
            /// <summary>The coins read of a transaction whose answer nobody has asked for yet.</summary>
            private readonly Dictionary<SpentCoins, List<Spent>> _unasked = new();
            /// <summary>The vaults whose spent coins are read.</summary>
            private readonly HashSet<string> _read = new(StringComparer.Ordinal);
            /// <summary>What can be spent from this Bitcoin height on, or sooner, is left out: the lowest anyone has asked for.</summary>
            private long _leftOutFrom = long.MaxValue;

            public Reading(LiteDatabase? db, Action<string, int>? noteRead = null) { _db = db; _noteRead = noteRead; }

            /// <summary>The coins of one vault that a transaction spent, all in the block it is in.</summary>
            private readonly record struct SpentCoins(string Txid, string Vault, long Height);
            /// <summary>A spent coin: its block, when it could be spent for its own sake, and the coins its transaction spent when it waits for those too.</summary>
            private readonly record struct Spent(long CreatedIn, long Own, SpentCoins? WaitsFor);

            private sealed class Walk
            {
                public readonly SpentCoins Of;
                public readonly List<Spent> Coins;
                public int Next;
                public long From;
                public Walk(SpentCoins of, List<Spent> coins) { Of = of; Coins = coins; }
            }

            /// <summary><see cref="BtcDepositMaturity.SpendableFrom"/>.</summary>
            public long SpendableFrom(VaultCoinRow coin) => SpendableFrom(coin, 0);

            /// <summary>The same when that is past <paramref name="now"/>; otherwise a height no later than <paramref name="now"/>.</summary>
            private long SpendableFrom(VaultCoinRow coin, long now)
            {
                if (coin.CreditedAtVfxHeight == 0) return 0;
                if (now < _leftOutFrom)
                {
                    // What was left out for a later height can count for this one.
                    if (_read.Count > 0) { _spendableFrom.Clear(); _unasked.Clear(); _read.Clear(); }
                    _leftOutFrom = now;
                }
                var own = Own(coin);
                return WaitsFor(coin) is { } inputs ? Math.Max(own, SpendableFrom(inputs)) : own;
            }

            /// <summary><see cref="BtcDepositMaturity.Mature"/>.</summary>
            public bool Mature(VaultCoinRow coin, AttestationMetaRow? meta)
            {
                if (coin.CreditedAtVfxHeight == 0 || meta == null) return true;
                var now = meta.EventsThroughHeight + BtcAttestRules.Depth;
                // No coin waits past its own block plus MostRequired, so an older one is, whatever its transaction spent; one still too
                // young for its own sake is not. Neither is read further.
                return now >= coin.CreatedInHeight + MostRequired || now >= Own(coin) && now >= SpendableFrom(coin, now);
            }

            private long Own(VaultCoinRow coin) => coin.CreatedInHeight + RequiredDepth(coin, _db, _credits);

            // From VaultMadeWithinInputsHeight an output past the value its transaction's vault coins carried is a deposit, not
            // vault-made (BtcAttestApply.VaultMadeOutputs), and it waits for those coins all the same: Bitcoin from outside
            // added to a young coin does not shorten its wait. A deposit no vault coin went into has no such inputs.
            private static SpentCoins? WaitsFor(VaultCoinRow coin) =>
                coin.VaultMade || coin.CreditedAtVfxHeight >= Globals.VaultMadeWithinInputsHeight
                    ? new SpentCoins(coin.Outpoint[..coin.Outpoint.LastIndexOf(':')], coin.SmartContractUID, coin.CreatedInHeight) : null;

            /// <summary>
            /// From when the last of <paramref name="asked"/> can be spent. Followed back from transaction to transaction in a loop: a
            /// vault's change can be spent many times over within the blocks that count.
            /// </summary>
            private long SpendableFrom(SpentCoins asked)
            {
                if (_spendableFrom.TryGetValue(asked, out var known)) return known;
                var open = new Stack<Walk>();
                var within = new HashSet<SpentCoins>();                                                // a transaction cannot spend its own outputs
                void Open(SpentCoins of) { open.Push(new Walk(of, CoinsOf(of))); within.Add(of); }
                Open(asked);
                while (true)
                {
                    var at = open.Peek();
                    if (at.Next == at.Coins.Count)
                    {
                        open.Pop();
                        within.Remove(at.Of);
                        _spendableFrom[at.Of] = at.From;
                        _unasked.Remove(at.Of);
                        if (open.Count == 0) return at.From;
                        continue;
                    }
                    var coin = at.Coins[at.Next];
                    long inputs = 0;
                    if (coin.WaitsFor is { } before && !within.Contains(before) && !_spendableFrom.TryGetValue(before, out inputs))
                    {
                        Open(before); // and this coin is looked at again with its answer
                        continue;
                    }
                    at.From = Math.Max(at.From, Math.Max(coin.Own, inputs));
                    at.Next++;
                }
            }

            /// <summary>
            /// The coins of a vault that a transaction spent, all spent in the block it is in, less those no coin of that block can wait
            /// for: none waits past its own block plus MostRequired, so one whose block is that far below what every coin made here
            /// waits for anyway, or below the height asked about, adds nothing, and the walk back through earlier change stops there. The
            /// first of a vault reads all the coins it spent since then, through their index (a coin is spent no sooner than it is made).
            /// </summary>
            private List<Spent> CoinsOf(SpentCoins of)
            {
                if (!_read.Contains(of.Vault))
                {
                    var spent = BtcAttestStore.CoinsOfVaultSpentAbove(of.Vault, Math.Max(0, _leftOutFrom - MostRequired), _db);
                    foreach (var group in spent.GroupBy(c => new SpentCoins(c.SpentByTxid!, c.SmartContractUID, c.SpentInHeight)))
                        _unasked[group.Key] = group
                            .Where(c => c.CreditedAtVfxHeight != 0 && c.CreatedInHeight + MostRequired > Math.Max(group.Key.Height + BtcAttestRules.Depth, _leftOutFrom))
                            .Select(c => new Spent(c.CreatedInHeight, Own(c), WaitsFor(c))).ToList();
                    _read.Add(of.Vault);
                    _noteRead?.Invoke(of.Vault, spent.Count);
                }
                return _unasked.TryGetValue(of, out var coins) ? coins : new List<Spent>();
            }
        }

        /// <summary>
        /// Whether the vault spent more than <paramref name="few"/> coins in the Bitcoin blocks a <see cref="Reading"/> reads them from now; no
        /// more than that many and one are <paramref name="looked"/> at.
        /// </summary>
        internal static bool SpentMoreLately(string scUID, int few, LiteDatabase? db, out int looked)
        {
            looked = 0;
            return BtcAttestStore.GetMeta(db) is { } meta
                && BtcAttestStore.SpentMoreAbove(scUID, few, Math.Max(0, meta.EventsThroughHeight + BtcAttestRules.Depth - MostRequired), db, out looked);
        }

        /// <summary>
        /// Sats of the vault's held coins (unspent or pinned) not yet buried as deep as they need. Only recent coins are
        /// read: none waits more than <see cref="MostRequired"/> blocks past its own block, change included (it waits for
        /// coins older than itself). A coin under a stranded retired key is left out:
        /// it is taken off the vault's backing already (<see cref="BtcVaultKeys.StrandedSats"/>).
        /// </summary>
        public static long YoungSats(string? scUID, LiteDatabase? db = null) =>
            string.IsNullOrEmpty(scUID) ? 0 : VaultFigureReads.Read("young", scUID, 0, db, () => ReadYoungSats(scUID, db), // once per vault in an operation,
                ofCoins: true);                                            // a block's pins and transfers do not read it again

        /// <summary>
        /// The collections <see cref="ReadYoungSats"/> reads: Bitcoin's height, the coins, what each Bitcoin block credited, and the keys. Its
        /// answer is made of their rows, <see cref="Globals.VaultMadeWithinInputsHeight"/>, <see cref="BtcAttestRules.Depth"/> and nothing else:
        /// <see cref="VaultFigureReads"/> shares it by that.
        /// </summary>
        internal static readonly string[] ReadByYoungSats = { BtcAttestStore.Meta, BtcAttestStore.Coins, VaultFigures.BlockCredits, BtcAttestStore.Scripts };

        private static long ReadYoungSats(string scUID, LiteDatabase? db)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return 0;
            var now = meta.EventsThroughHeight + BtcAttestRules.Depth;
            var reading = new Reading(db);                                                  // each block, and what each vault spent, read once
            var stranded = new Dictionary<string, bool>(StringComparer.Ordinal);
            long young = 0;
            // Only this vault's recent coins are read (indexed by vault and height), not every vault's.
            foreach (var coin in BtcAttestStore.CoinsOfVaultMadeAbove(scUID, now - MostRequired, db))
            {
                if (coin.CreditedAtVfxHeight == 0) continue;
                if (coin.Status != VaultCoinStatus.Unspent && coin.Status != VaultCoinStatus.Pinned) continue;
                if (coin.BacksNothing) continue;                          // not in the backing to begin with
                if (reading.Mature(coin, meta)) continue;
                // Each key's row read once in the call, not once per young coin.
                if (!stranded.TryGetValue(coin.ScriptHex ?? "", out var underStrandedKey))
                    stranded[coin.ScriptHex ?? ""] = underStrandedKey = BtcAttestStore.ScriptRowOfCoin(coin, db)?.StrandedSinceVfxHeight > 0;
                if (underStrandedKey) continue;
                young += coin.ValueSats;
            }
            return young;
        }

        private static ILiteCollection<VaultCoinRow> Coins(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
    }
}
