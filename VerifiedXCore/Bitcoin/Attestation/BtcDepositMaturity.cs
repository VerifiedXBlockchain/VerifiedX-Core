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
        public static long SpendableFrom(VaultCoinRow coin, LiteDatabase? db = null, Dictionary<long, long>? credits = null) =>
            SpendableFrom(coin, new Reading(db, credits ?? new Dictionary<long, long>()));

        /// <summary>What one read keeps: each block's credits, each block's spent coins by spender, each coin's answer.</summary>
        private sealed class Reading
        {
            public readonly LiteDatabase? Db;
            public readonly Dictionary<long, long> Credits;
            public readonly Dictionary<string, long> Known = new(StringComparer.Ordinal);
            /// <summary>Each spending transaction's vault inputs, read once: the outputs of one transaction share them.</summary>
            public readonly Dictionary<string, List<VaultCoinRow>> InputsBySpender = new(StringComparer.Ordinal);
            public Reading(LiteDatabase? db, Dictionary<long, long> credits) { Db = db; Credits = credits; }
        }

        private static long SpendableFrom(VaultCoinRow coin, Reading reading)
        {
            if (coin.CreditedAtVfxHeight == 0) return 0;
            if (reading.Known.TryGetValue(coin.Outpoint, out var known)) return known;
            reading.Known[coin.Outpoint] = 0;                                                  // a coin cannot be its own input
            var from = coin.CreatedInHeight + RequiredDepth(coin, reading.Db, reading.Credits);
            // No coin waits past its own block plus MostRequired, so an input whose block is that far below what this coin
            // waits for already cannot add to it: the walk back through earlier change stops there.
            // From VaultMadeWithinInputsHeight an output past the value its transaction's vault coins carried is a deposit, not
            // vault-made (BtcAttestApply.VaultMadeOutputs), and it waits for those coins all the same: Bitcoin from outside
            // added to a young coin does not shorten its wait. A deposit no vault coin went into has no such inputs.
            if (coin.VaultMade || coin.CreditedAtVfxHeight >= Globals.VaultMadeWithinInputsHeight)
                foreach (var input in InputsOf(coin, reading))
                    if (input.CreatedInHeight + MostRequired > from)
                        from = Math.Max(from, SpendableFrom(input, reading));
            reading.Known[coin.Outpoint] = from;
            return from;
        }

        /// <summary>
        /// The coins of the same vault that the transaction which made <paramref name="coin"/> spent, all spent in the coin's
        /// block. Read through the index on the spending transaction: only that transaction's inputs, not every coin any
        /// vault spent in the block.
        /// </summary>
        private static List<VaultCoinRow> InputsOf(VaultCoinRow coin, Reading reading)
        {
            var txid = coin.Outpoint[..coin.Outpoint.LastIndexOf(':')];
            if (!reading.InputsBySpender.TryGetValue(txid, out var spent))
                reading.InputsBySpender[txid] = spent = Coins(reading.Db).Find(c => c.SpentByTxid == txid).Where(c => c.SpentByTxid == txid).ToList();
            return spent.Where(c => c.SpentInHeight == coin.CreatedInHeight && c.SmartContractUID == coin.SmartContractUID).ToList();
        }

        /// <summary>
        /// Whether <paramref name="coin"/> is buried as deep as it needs. Depth is read from the events-through height plus
        /// the usual depth (the attested headers bury every reported block that deep): it only moves back in a rewind,
        /// which takes the coins above it back anyway.
        /// </summary>
        public static bool Mature(VaultCoinRow coin, AttestationMetaRow? meta, LiteDatabase? db = null, Dictionary<long, long>? credits = null) =>
            Mature(coin, meta, new Reading(db, credits ?? new Dictionary<long, long>()));

        private static bool Mature(VaultCoinRow coin, AttestationMetaRow? meta, Reading reading) =>
            coin.CreditedAtVfxHeight == 0 || meta == null
            // No coin waits past its own block plus MostRequired, so an older one is, whatever its transaction spent (not read then).
            || meta.EventsThroughHeight + BtcAttestRules.Depth >= coin.CreatedInHeight + MostRequired
            || meta.EventsThroughHeight + BtcAttestRules.Depth >= SpendableFrom(coin, reading);

        /// <summary>
        /// Sats of the vault's held coins (unspent or pinned) not yet buried as deep as they need. Only recent coins are
        /// read: none waits more than <see cref="MostRequired"/> blocks past its own block, change included (it waits for
        /// coins older than itself). A coin under a stranded retired key is left out:
        /// it is taken off the vault's backing already (<see cref="BtcVaultKeys.StrandedSats"/>).
        /// </summary>
        public static long YoungSats(string? scUID, LiteDatabase? db = null) =>
            string.IsNullOrEmpty(scUID) ? 0 : VaultFigureReads.Read("young", scUID, 0, db, () => ReadYoungSats(scUID, db), // once per vault in an operation,
                () => BtcAttestStore.HeldCoinsVersion);                    // a block's pins do not read it again

        private static long ReadYoungSats(string scUID, LiteDatabase? db)
        {
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return 0;
            var now = meta.EventsThroughHeight + BtcAttestRules.Depth;
            var reading = new Reading(db, new Dictionary<long, long>());                    // each block, each coin, read once
            var stranded = new Dictionary<string, bool>(StringComparer.Ordinal);
            long young = 0;
            // Only this vault's recent coins are read (indexed by vault and height), not every vault's.
            foreach (var coin in BtcAttestStore.CoinsOfVaultMadeAbove(scUID, now - MostRequired, db))
            {
                if (coin.CreditedAtVfxHeight == 0) continue;
                if (coin.Status != VaultCoinStatus.Unspent && coin.Status != VaultCoinStatus.Pinned) continue;
                if (coin.BacksNothing) continue;                          // not in the backing to begin with
                if (Mature(coin, meta, reading)) continue;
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
