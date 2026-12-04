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
        public static int ForCredit(long sats) =>
            Math.Max(BtcAttestRules.Depth,
                sats <= 10 * SatsPerBtc ? BtcAttestRules.Depth
                : sats <= 100 * SatsPerBtc ? 12
                : sats <= 1_000 * SatsPerBtc ? 36
                : MostRequired);

        /// <summary>The depth <paramref name="coin"/> needs before its owner can spend it, by its own kind and its block's credits.</summary>
        public static int RequiredDepth(VaultCoinRow coin, LiteDatabase? db = null, Dictionary<long, long>? credits = null)
        {
            if (coin.IsCoinbase) return Math.Max(BtcAttestRules.Depth, BtcAttestRules.CoinbaseMaturity);
            if (coin.VaultMade) return BtcAttestRules.Depth;
            long credit;
            if (credits == null) credit = BlockCreditSats(coin.CreatedInHeight, db);
            else if (!credits.TryGetValue(coin.CreatedInHeight, out credit)) credits[coin.CreatedInHeight] = credit = BlockCreditSats(coin.CreatedInHeight, db);
            return ForCredit(credit);
        }

        /// <summary>
        /// The Bitcoin height (as events-through plus the usual depth) from which the coin's owner can spend it: its block
        /// plus the depth it needs, and for a coin the vault made from waiting coins, no sooner than they could be spent.
        /// 0 for a coin credited before <see cref="Globals.DepositMaturityHeight"/>.
        /// </summary>
        public static long SpendableFrom(VaultCoinRow coin, LiteDatabase? db = null, Dictionary<long, long>? credits = null) =>
            coin.CreditedAtVfxHeight == 0 ? 0
            : Math.Max(coin.CreatedInHeight + RequiredDepth(coin, db, credits), coin.VaultMade ? coin.SpendableFromBitcoinHeight : 0);

        /// <summary>What the Bitcoin block at <paramref name="bitcoinHeight"/> credited to every vault, its vaults' own change left out.</summary>
        public static long BlockCreditSats(long bitcoinHeight, LiteDatabase? db = null) =>
            Coins(db).Find(c => c.CreatedInHeight == bitcoinHeight)
                .Where(c => !c.VaultMade && c.Status != VaultCoinStatus.Orphaned)
                .Sum(c => c.ValueSats);

        /// <summary>
        /// Whether <paramref name="coin"/> is buried as deep as it needs. Depth is read from the events-through height plus
        /// the usual depth (the attested headers bury every reported block that deep): it only moves back in a rewind,
        /// which takes the coins above it back anyway.
        /// </summary>
        public static bool Mature(VaultCoinRow coin, AttestationMetaRow? meta, LiteDatabase? db = null, Dictionary<long, long>? credits = null) =>
            coin.CreditedAtVfxHeight == 0 || meta == null
            || meta.EventsThroughHeight + BtcAttestRules.Depth >= SpendableFrom(coin, db, credits);

        /// <summary>
        /// Sats of the vault's held coins (unspent or pinned) not yet buried as deep as they need. Only recent coins are
        /// read: none waits more than <see cref="MostRequired"/> blocks past its own block, change included (it waits for
        /// coins older than itself). A coin under a stranded retired key is left out:
        /// it is taken off the vault's backing already (<see cref="BtcVaultKeys.StrandedSats"/>).
        /// </summary>
        public static long YoungSats(string? scUID, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID)) return 0;
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return 0;
            var now = meta.EventsThroughHeight + BtcAttestRules.Depth;
            var credits = new Dictionary<long, long>();                                    // each block's credits read once
            long young = 0;
            foreach (var coin in Coins(db).Find(c => c.CreatedInHeight > now - MostRequired))
            {
                if (!string.Equals(coin.SmartContractUID, scUID, StringComparison.Ordinal) || coin.CreditedAtVfxHeight == 0) continue;
                if (coin.Status != VaultCoinStatus.Unspent && coin.Status != VaultCoinStatus.Pinned) continue;
                if (Mature(coin, meta, db, credits)) continue;
                if (BtcAttestStore.ScriptRowOfCoin(coin, db)?.StrandedSinceVfxHeight > 0) continue;
                young += coin.ValueSats;
            }
            return young;
        }

        private static ILiteCollection<VaultCoinRow> Coins(LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
    }
}
