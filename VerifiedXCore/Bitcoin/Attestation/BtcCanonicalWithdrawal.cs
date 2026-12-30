using LiteDB;
using NBitcoin;
using VerifiedXCore.Bitcoin.FROST;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>The one Bitcoin transaction that pays a withdrawal, as every node works it out.</summary>
    public sealed class BtcCanonicalTx
    {
        /// <summary>The transaction id. A Taproot key-path signature goes in the witness and does not change it, so it is known before anyone signs.</summary>
        public string Txid { get; init; } = "";
        /// <summary>The unsigned transaction without witness data, hex: what the vault's signers sign.</summary>
        public string TxHex { get; init; } = "";
        /// <summary>The vault coins it spends, in input order.</summary>
        public List<string> Inputs { get; init; } = new();
        public long InputSats { get; init; }
        public long DestinationSats { get; init; }
        /// <summary>What returns to the vault's own deposit script as output 1 (0 when there is no change output).</summary>
        public long ChangeSats { get; init; }
        public long FeeSats { get; init; }
    }

    /// <summary>
    /// Builds the Bitcoin transaction for a withdrawal from a vault's attested coins, by fixed rules
    /// (docs/PLAN-vBTC-Bitcoin-Attestation.md, 5.2). Because nothing in it is chosen, consensus can record which coins a
    /// withdrawal will spend, and under which transaction id, before any signature exists; the signers then build the
    /// same bytes from state and sign them.
    ///
    /// The rules:
    /// <list type="bullet">
    /// <item>Coins: the vault's unspent coins (never a coinbase output younger than 100 blocks, and one pinned to
    /// another withdrawal only under the rule of <see cref="BuildTaking"/>). If a single coin covers the amount, the smallest such coin, so a small withdrawal does not tie
    /// up the vault's largest coin. Otherwise the largest coins first until the amount is covered. Ties go to the older
    /// coin, then the lower outpoint.</item>
    /// <item>Fee: the request's fee rate times the size estimate the wallet has always used (57.5 vB per input, 43 per
    /// output for two outputs, 10.5 overhead, rounded down), taken out of the amount.</item>
    /// <item>Outputs: the destination gets the amount less the fee; the rest of the coins (inputs less the amount)
    /// returns to the vault's deposit script. A remainder under 546 sats is too small to be an output: the change is
    /// made up to 546 out of the payout, so nothing of the vault's goes to the miners.</item>
    /// <item>Version 2, lock time 0, empty input scripts, and every input with sequence fffffffd: the transaction says
    /// it may be replaced, so that Bitcoin nodes relay a replacement that pays a higher fee
    /// (<see cref="BuildReplacement"/>).</item>
    /// </list>
    /// </summary>
    public static class BtcCanonicalWithdrawal
    {
        /// <summary>The smallest payout and the smallest change output created: relayable for every standard output type.</summary>
        public const long DustSats = 546;
        /// <summary>A withdrawal that would need more coins than this is not pinned until the vault's coins allow fewer.</summary>
        public const int MaxInputs = 50;
        /// <summary>The sequence of every input: replaceable (BIP 125), with no effect on the lock time.</summary>
        public const uint InputSequence = 0xFFFFFFFD;

        /// <summary>
        /// The size estimate, in virtual bytes: 57.5 per input + 2 x 43 + 10.5, rounded up (154 for one input, 212 for
        /// two). Rounded down, a transaction with an even number of inputs paid a fraction under its fee rate, and at
        /// 1 sat/vB that is under what Bitcoin nodes relay.
        /// </summary>
        public static long VSize(int inputs) => (115L * inputs + 194) / 2;

        /// <summary>
        /// A transaction's virtual size on Bitcoin once the vault has signed it. Every input is a Taproot key-path spend
        /// whose witness is one 64-byte signature (the default sighash), so the size is known before anyone signs: the
        /// unsigned bytes, the segwit marker and flag, and 66 witness bytes an input. A transaction Bitcoin showed with its
        /// witness is measured as it is. Never above <see cref="VSize"/>, which assumes two of the largest outputs; a
        /// transaction with one output, or a smaller one, is smaller. The estimate when the bytes cannot be read; a lack of this
        /// node's own memory is passed on, as what is worked out here is kept.
        /// </summary>
        public static long SignedVSize(string? txHex, int inputs)
        {
            Interlocked.Increment(ref _signedSizes);
            try
            {
                if (string.IsNullOrEmpty(txHex)) return VSize(inputs);
                var tx = Transaction.Parse(txHex, FrostDkgAttestation.ConsensusNetwork);
                if (tx.HasWitness) return tx.GetVirtualSize();
                var weight = 4L * (txHex.Length / 2) + 2 + 66L * tx.Inputs.Count;
                return (weight + 3) / 4;
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { return VSize(inputs); }
        }

        private static long _signedSizes;
        /// <summary>Tests only: how many times a transaction's signed size was worked out.</summary>
        internal static long SignedSizesForTests => Interlocked.Read(ref _signedSizes);

        /// <summary>
        /// Whether Bitcoin nodes take <paramref name="replacement"/> in place of <paramref name="replaced"/>, which spends
        /// some of the same coins: it pays a higher fee rate by their real signed sizes (<see cref="SignedVSize"/>). A rate
        /// named for both is not enough: the estimate they share is the real size of neither, and a payment with one small
        /// output is so much smaller that a release, a takeover or a sweep at a higher named rate could pay less per byte.
        /// The fee in all is checked by each caller against the estimate, which no real size exceeds.
        /// </summary>
        public static bool Outbids(BtcCanonicalTx replacement, VaultPin replaced) =>
            replacement.FeeSats * SignedVSize(replaced.TxHex, replaced.Inputs.Count) > replaced.FeeSats * SignedVSize(replacement.TxHex, replacement.Inputs.Count);

        /// <summary>
        /// The first of <paramref name="replaced"/> that <paramref name="replacement"/> does not outbid (<see cref="Outbids"/>),
        /// or null; always null below <see cref="Globals.ReplacementRealSizeHeight"/>, where named rates were compared.
        /// </summary>
        /// <remarks>
        /// The same answer as <see cref="Outbids"/> pin by pin, with the replacement's own size worked out once and each held
        /// pin's once for as long as its row is held in memory (<see cref="SignedVSizeOf"/>): every request a pass tries on the
        /// same stopped withdrawals checked the same pins, each parsed again, for each request.
        /// </remarks>
        public static VaultPin? NotOutbid(BtcCanonicalTx replacement, IEnumerable<VaultPin> replaced, long vfxHeight)
        {
            if (vfxHeight < Globals.ReplacementRealSizeHeight) return null;
            long? ownSize = null;
            foreach (var pin in replaced)
            {
                ownSize ??= SignedVSize(replacement.TxHex, replacement.Inputs.Count);
                if (!(replacement.FeeSats * SignedVSizeOf(pin) > pin.FeeSats * ownSize.Value)) return pin;
            }
            return null;
        }

        /// <summary>
        /// <see cref="SignedVSize"/> of a pinned transaction, worked out once per pin object. A pin's bytes and inputs are fixed
        /// when it is made and never written again; a row read again from the store is new objects, and works it out again.
        /// </summary>
        private static long SignedVSizeOf(VaultPin pin) =>
            SignedSizes.GetValue(pin, p => new System.Runtime.CompilerServices.StrongBox<long>(SignedVSize(p.TxHex, p.Inputs.Count))).Value;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VaultPin, System.Runtime.CompilerServices.StrongBox<long>> SignedSizes = new();

        /// <summary>
        /// The lowest rate, sat/vB, at which a transaction built like <paramref name="replacement"/> (its fee the rate times
        /// <see cref="VSize"/>) outbids <paramref name="replaced"/>.
        /// </summary>
        public static long LowestOutbiddingRate(BtcCanonicalTx replacement, VaultPin replaced) =>
            replaced.FeeSats * SignedVSize(replacement.TxHex, replacement.Inputs.Count)
                / (VSize(replacement.Inputs.Count) * SignedVSize(replaced.TxHex, replaced.Inputs.Count)) + 1;

        /// <summary>
        /// The highest fee rate a withdrawal's Bitcoin transaction may be fixed at, sat/vB. Above anything Bitcoin has
        /// asked for, and under the 10,000 sat/vB at which Bitcoin nodes refuse to send a transaction on as a likely
        /// mistake: a withdrawal fixed above that could not be broadcast, and every way out of it (a raise, a release,
        /// a takeover) needs a still higher rate, so its coins and its requester's vBTC were held with no way out
        /// (second path audit, 14 October 2026). It also bounds what a mistyped rate can cost.
        /// </summary>
        public const long MaxFeeRate = 5_000;

        /// <summary>
        /// The longest a Bitcoin address can be: a Bech32 string is at most 90 characters, and a Base58 string longer
        /// than that decodes to more than an address's 25 bytes. The decoder's cost grows with the square of the length.
        /// </summary>
        public const int MaxAddressChars = VerifiedXCore.Utilities.BoundedDecode.MaxBitcoinAddressChars;

        /// <summary>The script a Bitcoin address pays to, on the network this chain follows; false when it is not an address there.</summary>
        public static bool TryDestinationScript(string? address, out string scriptHex)
        {
            scriptHex = "";
            if (string.IsNullOrWhiteSpace(address)) return false;
            var trimmed = address.Trim();
            if (trimmed.Length > MaxAddressChars) return false; // not an address, and not decoded to find that out
            try
            {
                scriptHex = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(trimmed, FrostDkgAttestation.ConsensusNetwork).ScriptPubKey.ToHex().ToLowerInvariant();
                return scriptHex.Length > 0;
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return false; }
        }

        /// <summary>
        /// The transaction for a withdrawal of <paramref name="amountSats"/> from this vault as its coins stand now, or
        /// null with the reason when none can be built (not enough free coins, or the fee leaves too little to pay).
        /// </summary>
        public static BtcCanonicalTx? Build(string scUID, string destinationScriptHex, long amountSats, long feeRate, long vfxHeight, out string? reason, LiteDatabase? db = null)
        {
            reason = null;
            if (amountSats <= 0 || feeRate <= 0) { reason = "the amount and the fee rate must be positive"; return null; }
            if (vfxHeight >= Globals.CoinsInValueOrderHeight && !BearsItsFee(amountSats, feeRate, 1, out _, out reason)) return null;
            var vault = BtcWithdrawals.CurrentKeyRead(scUID, db); // once per pass
            if (vault == null) { reason = "the vault is not watched"; return null; }
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) { reason = "the Bitcoin view has not started"; return null; }

            var chosen = Choose(FreeCoinsFor(vault, meta, amountSats, vfxHeight, db), amountSats, out reason);
            return chosen == null ? null : Assemble(vault, destinationScriptHex, amountSats, feeRate, chosen, out reason);
        }

        /// <summary>
        /// The vault's coins no withdrawal holds, under its current key, less coinbase outputs too young to spend. A
        /// transaction spends the coins of one key only: each input is signed by its own key's holders, and a key on
        /// its way out (its coins are being moved to the new one, plan 8.8) is not mixed into a payment. Less, for a coin
        /// whose depth was fixed when credited (<see cref="VaultCoinRow.RequiredDepthAtCredit"/>, from
        /// <see cref="Globals.DepthAtCreditHeight"/>), one not yet that deep: a withdrawal paid from a deposit its owner cannot
        /// spend yet would let the owner spend as much elsewhere, and leave the loss on that withdrawal if the deposit is undone.
        /// </summary>
        /// <remarks>Read once per vault and key in a withdrawal retry pass (BtcWithdrawals.FreeCoinsRead).</remarks>
        private static List<VaultCoinRow> FreeCoins(VaultDepositScriptRow vault, AttestationMetaRow meta, LiteDatabase? db) =>
            BtcWithdrawals.FreeCoinsRead(vault.SmartContractUID, vault.ScriptHex, db, () =>
            {
                // Each coin's key looked up once per script in the read, not once per coin: a vault's coins share a few
                // keys, and a vault of many coins read every one of them again for each withdrawal applied in a block.
                var keyOfScript = new Dictionary<string, string?>(StringComparer.Ordinal);
                bool Under(VaultCoinRow c)
                {
                    var script = c.ScriptHex ?? "\0" + c.SmartContractUID;   // a coin with no script is its vault's first key's
                    if (!keyOfScript.TryGetValue(script, out var keyScript))
                        keyOfScript[script] = keyScript = BtcAttestStore.ScriptRowOfCoin(c, db)?.ScriptHex;
                    return string.Equals(keyScript, vault.ScriptHex, StringComparison.Ordinal);
                }
                var all = BtcAttestStore.FreeCoinsOf(vault.SmartContractUID, db);
                return BtcWithdrawals.ReadingHowLongCoinsWait(vault.SmartContractUID, db, waits => (all
                    .Where(c => c.ValueSats > 0)
                    .Where(c => !c.IsCoinbase || meta.TipHeight >= c.CreatedInHeight + BtcAttestRules.CoinbaseMaturity)
                    .Where(Under)
                    .Where(c => c.RequiredDepthAtCredit == 0 || waits.Mature(c, meta))
                    .ToList(), all.Count, false));
            }).Coins;

        /// <summary>
        /// The most coins of a key one search looks at (<see cref="BtcAttestStore.FreeCoinsInValueOrder"/>). Coins too young to be
        /// spent are passed over as it goes; past this many it makes do with what it has, and a withdrawal that needs more waits.
        /// </summary>
        public const int MostCoinsLookedAt = 2_000;

        /// <summary>
        /// The coins the coin rule (<see cref="Choose"/>) could choose for <paramref name="amountSats"/> out of the vault's free
        /// coins (<see cref="FreeCoins"/>). From Globals.CoinsInValueOrderHeight only those are read, in value order: the largest
        /// <see cref="MaxInputs"/>, and when even the last of them covers the amount, the smallest coin that does. The rule
        /// chooses the same coins from them as from all of the vault's, with coins a withdrawal may take added or not: one coin
        /// that covers the amount is the smallest that does, and several are the largest. Reading and sorting them all, a vault
        /// of many small coins made each of its withdrawals cost every node all of them.
        /// </summary>
        private static List<VaultCoinRow> FreeCoinsFor(VaultDepositScriptRow vault, AttestationMetaRow meta, long amountSats, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.CoinsInValueOrderHeight) return FreeCoins(vault, meta, db);
            var largest = LargestFreeCoins(vault, meta, db);
            // Every usable coin, or every one that covers the amount, is among them.
            if (!largest.StoppedEarly && (largest.Coins.Count < MaxInputs || largest.Coins[^1].ValueSats < amountSats)) return largest.Coins;
            var covering = BtcWithdrawals.CoveringCoinRead(vault.SmartContractUID, vault.ScriptHex, amountSats, vfxHeight, db, () => InValueOrder(vault, meta, largestFirst: false, amountSats, 1, db));
            return covering.Coins.Count > 0 ? covering.Coins : largest.Coins;
        }

        /// <summary>The key's largest free coins that can be spent now, up to <see cref="MaxInputs"/>.</summary>
        /// <remarks>Read once per vault and key in a withdrawal retry pass (BtcWithdrawals.FreeCoinsRead).</remarks>
        private static (List<VaultCoinRow> Coins, int Read, bool StoppedEarly) LargestFreeCoins(VaultDepositScriptRow key, AttestationMetaRow meta, LiteDatabase? db) =>
            BtcWithdrawals.FreeCoinsRead(key.SmartContractUID, key.ScriptHex, db, () => InValueOrder(key, meta, largestFirst: true, 0, MaxInputs, db));

        /// <summary>The key's free coins <see cref="FreeCoins"/> would return, in value order, the first <paramref name="want"/>.</summary>
        private static (List<VaultCoinRow> Coins, int Read, bool StoppedEarly) InValueOrder(VaultDepositScriptRow key, AttestationMetaRow meta, bool largestFirst,
            long fromSats, int want, LiteDatabase? db)
        {
            return BtcWithdrawals.ReadingHowLongCoinsWait(key.SmartContractUID, db, waits =>
                BtcAttestStore.FreeCoinsInValueOrder(key.SmartContractUID, key.ScriptHex, BtcWithdrawals.IsFirstKey(key, db), largestFirst, fromSats, want, MostCoinsLookedAt,
                    c => (!c.IsCoinbase || meta.TipHeight >= c.CreatedInHeight + BtcAttestRules.CoinbaseMaturity)
                         && (c.RequiredDepthAtCredit == 0 || waits.Mature(c, meta)), db));
        }

        /// <summary>The coin rule: the smallest single coin that covers the amount, otherwise the largest coins first.</summary>
        private static List<VaultCoinRow>? Choose(List<VaultCoinRow> coins, long amountSats, out string? reason)
        {
            reason = null;
            var covering = coins.Where(c => c.ValueSats >= amountSats)
                .OrderBy(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal)
                .FirstOrDefault();
            if (covering != null) return new List<VaultCoinRow> { covering };

            var chosen = new List<VaultCoinRow>();
            long sum = 0;
            foreach (var coin in coins.OrderByDescending(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal))
            {
                chosen.Add(coin);
                sum += coin.ValueSats;
                if (sum >= amountSats) break;
                if (chosen.Count == MaxInputs) break;
            }
            if (sum >= amountSats) return chosen;
            reason = chosen.Count == MaxInputs
                ? $"the vault's {MaxInputs} largest free coins do not cover the amount"
                : "the vault's free coins do not cover the amount (others are held by withdrawals not yet confirmed)";
            return null;
        }

        /// <summary>
        /// The transaction for a withdrawal that the vault's free coins cannot pay, built on those and on coins held by
        /// withdrawals that have stopped moving (<see cref="BtcWithdrawals.TakeableCoins"/>): the same coin rule over
        /// both. It must be able to replace, on Bitcoin, every transaction it conflicts with: its fee rate is above
        /// theirs (the caller offers only such coins) and its fee is at least the fees of the newest transaction of
        /// each withdrawal it takes from plus one sat per virtual byte of its own size. Null with the reason when no
        /// coin is takeable, the coins still do not cover the amount, or the fee is too small to replace them.
        /// <paramref name="takenFrom"/> names the withdrawals whose coins it spends.
        /// </summary>
        public static BtcCanonicalTx? BuildTaking(string scUID, string destinationScriptHex, long amountSats, long feeRate, long vfxHeight,
            out List<string> takenFrom, out string? reason, LiteDatabase? db = null)
        {
            reason = null;
            takenFrom = new List<string>();
            if (amountSats <= 0 || feeRate <= 0) { reason = "the amount and the fee rate must be positive"; return null; }
            if (vfxHeight >= Globals.CoinsInValueOrderHeight && !BearsItsFee(amountSats, feeRate, 1, out _, out reason)) return null;
            var vault = BtcWithdrawals.CurrentKeyRead(scUID, db); // once per pass
            if (vault == null) { reason = "the vault is not watched"; return null; }
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) { reason = "the Bitcoin view has not started"; return null; }

            // Under the vault's current key only: each coin's key is looked up once per script when the coins are read, not
            // again for every request.
            var takeable = vfxHeight >= Globals.CoinsInValueOrderHeight
                ? BtcWithdrawals.TakeableCoinsFor(scUID, amountSats, feeRate, vfxHeight, db, under: vault)
                : BtcWithdrawals.TakeableCoins(scUID, feeRate, vfxHeight, db, under: vault);
            if (takeable.Count == 0) { reason = "no coin of the vault is held by a withdrawal that has stopped moving and pays a lower fee rate"; return null; }

            var chosen = Choose(FreeCoinsFor(vault, meta, amountSats, vfxHeight, db).Concat(takeable.Select(t => t.Coin)).ToList(), amountSats, out reason);
            if (chosen == null) return null;
            var tx = Assemble(vault, destinationScriptHex, amountSats, feeRate, chosen, out reason);
            if (tx == null) return null;

            // The takeable coins it spends, each found by its outpoint once (not compared with every coin it spends).
            var spends = new HashSet<string>(chosen.Select(c => c.Outpoint), StringComparer.Ordinal);
            var replaced = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var (coin, holders) in takeable.Where(t => spends.Contains(t.Coin.Outpoint)))
                foreach (var holder in holders)
                    replaced[holder.Ref] = holder.Says.NewestFeeSats;
            if (replaced.Count == 0) { reason = "the vault's free coins cover it"; return null; } // the caller builds from free coins first
            var needed = replaced.Values.Sum() + VSize(chosen.Count);
            if (tx.FeeSats < needed)
            {
                reason = $"its Bitcoin fee of {tx.FeeSats} sats could not replace the transaction(s) holding the coins ({needed} sats needed)";
                return null;
            }
            // And a higher rate than each of them by real sizes: otherwise Bitcoin keeps whichever of them it has. Each holder's
            // transactions once, at its first coin (a holder of many of the coins was checked again for each of them).
            if (NotOutbid(tx, takeable.Where(t => spends.Contains(t.Coin.Outpoint)).SelectMany(t => t.Holders).DistinctBy(h => h.Ref, StringComparer.Ordinal)
                    .SelectMany(h => h.Whole(db).Pins.Where(p => !p.Dead)), vfxHeight) is { } holding)
            {
                reason = $"at {feeRate} sat/vB it pays less per byte on Bitcoin than transaction {holding.Txid}, which holds the coins";
                return null;
            }
            takenFrom = replaced.Keys.ToList();
            return tx;
        }

        /// <summary>
        /// The transaction that moves a replaced key's coins to the vault's current key (plan 8.8): the old key's free
        /// coins, largest first (up to <see cref="MaxInputs"/>), and the coins of withdrawals on that key that have
        /// stopped moving (<see cref="BtcWithdrawals.TakeableCoins"/>), as for a withdrawal that takes them; one output,
        /// everything less the fee, to the current key. Null with the reason when there is nothing to move or the fee
        /// leaves less than an output. Without the coins it would take when its fee could not replace their transactions.
        /// </summary>
        /// <summary>Whether a coin of <paramref name="sats"/> is worth more than the fee its input adds (57.5 vB) at <paramref name="feeRate"/>.</summary>
        public static bool WorthItsInput(long sats, long feeRate) => sats * 2 > 115L * feeRate;

        private static long _sweepWalks;
        internal static void NoteSweepWalk() => Interlocked.Increment(ref _sweepWalks);
        internal static long SweepWalksForTests => Interlocked.Read(ref _sweepWalks);

        /// <summary>
        /// The sweeps that could move coins of these values under one key at <paramref name="feeRate"/>, as
        /// <see cref="BuildSweep"/> chooses them: the coins worth their input, largest first, up to <see cref="MaxInputs"/> a
        /// transaction, each transaction only if what it moves pays its fee and leaves an output. A coin under 2,086 sats
        /// alone at 10 sat/vB is in none. Once one transaction cannot pay, none of the smaller coins after it can.
        /// </summary>
        public static IEnumerable<(int Inputs, long Sats)> MovableSweeps(IEnumerable<long> values, long feeRate)
        {
            NoteSweepWalk();
            var worth = values.Where(v => WorthItsInput(v, feeRate)).OrderByDescending(v => v).ToList();
            for (var i = 0; i < worth.Count; i += MaxInputs)
            {
                var chunk = worth.Skip(i).Take(MaxInputs).ToList();
                var sats = chunk.Sum();
                if (VSize(chunk.Count) * feeRate > sats - DustSats) yield break;
                yield return (chunk.Count, sats);
            }
        }

        /// <remarks><paramref name="takeableAt"/>: the coins it may take at a fee rate, as <see cref="BtcWithdrawals.TakeableCoins"/> or
        /// <see cref="BtcWithdrawals.TakeableCoinsFor"/> gives them, from a caller that has read the vault's fixed withdrawals already.</remarks>
        public static BtcCanonicalTx? BuildSweep(VaultDepositScriptRow from, VaultDepositScriptRow to, long feeRate, long vfxHeight,
            out List<string> takenFrom, out string? reason, LiteDatabase? db = null, Func<long, List<(VaultCoinRow Coin, List<FixedWithdrawal> Holders)>>? takeableAt = null)
        {
            reason = null;
            takenFrom = new List<string>();
            if (feeRate <= 0) { reason = "the fee rate must be positive"; return null; }
            if (from.ScriptHex == to.ScriptHex || from.SmartContractUID != to.SmartContractUID) { reason = "a sweep moves coins from one key of a vault to another"; return null; }
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) { reason = "the Bitcoin view has not started"; return null; }

            // A coin worth no more than the fee its input adds is left where it is: anyone could send a vault dust and have
            // every sweep spend more on it than it holds (fourth review, round 3). It goes with a later sweep when fees fall.
            // A sweep takes the largest, so from Globals.CoinsInValueOrderHeight only those are read.
            var free = (vfxHeight >= Globals.CoinsInValueOrderHeight ? LargestFreeCoins(from, meta, db).Coins : FreeCoins(from, meta, db))
                .Where(c => WorthItsInput(c.ValueSats, feeRate)).ToList();
            // From Globals.ReplacedKeyCoinsHeight the coin of an exit part that can be raised no further is taken too, as a
            // withdrawal paying more takes it on the current key: on a replaced key no withdrawal can, and the sweep is its
            // only way out. When the sweep confirms the part is void and fixed again on the vault's coins, as for any taker.
            var exitsToo = vfxHeight >= Globals.ReplacedKeyCoinsHeight;
            var takeable = (takeableAt != null ? takeableAt(feeRate) : vfxHeight >= Globals.CoinsInValueOrderHeight
                    ? BtcWithdrawals.TakeableCoinsFor(from.SmartContractUID, long.MaxValue, feeRate, vfxHeight, db, under: from, ofExits: exitsToo) // no one coin covers it: the largest
                    : BtcWithdrawals.TakeableCoins(from.SmartContractUID, feeRate, vfxHeight, db, under: from))
                .Where(t => t.Holders.All(h => !h.IsSweep && (!h.IsBridgeExit || exitsToo))).ToList();
            BtcCanonicalTx? Try(List<VaultCoinRow> coins, out string? why)
            {
                var chosen = coins.OrderByDescending(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).Take(MaxInputs).ToList();
                if (chosen.Count == 0) { why = "the key holds no free coin"; return null; }
                return Assemble(to, to.ScriptHex, chosen.Sum(c => c.ValueSats), feeRate, chosen, out why);
            }

            if (takeable.Count > 0)
            {
                var withTaken = Try(free.Concat(takeable.Select(t => t.Coin)).ToList(), out reason);
                if (withTaken != null)
                {
                    var replaced = new SortedDictionary<string, long>(StringComparer.Ordinal);
                    foreach (var (coin, holders) in takeable.Where(t => withTaken.Inputs.Contains(t.Coin.Outpoint)))
                        foreach (var holder in holders)
                            replaced[holder.Ref] = holder.Says.NewestFeeSats;
                    if (replaced.Count == 0 || (withTaken.FeeSats >= replaced.Values.Sum() + VSize(withTaken.Inputs.Count)
                        && NotOutbid(withTaken, takeable.Where(t => withTaken.Inputs.Contains(t.Coin.Outpoint)).SelectMany(t => t.Holders).SelectMany(h => h.Whole(db).Pins.Where(p => !p.Dead)), vfxHeight) == null))
                    {
                        takenFrom = replaced.Keys.ToList();
                        return withTaken;
                    }
                }
            }
            return Try(free, out reason);
        }

        /// <summary>
        /// The replacement for a withdrawal's pinned transaction at a higher fee rate: the same coins in the same order,
        /// the same outputs, with the larger fee taken out of the amount paid to the destination. Null with the reason
        /// when the coins are no longer held for this withdrawal or the fee leaves too little to pay.
        /// </summary>
        public static BtcCanonicalTx? BuildReplacement(string scUID, string destinationScriptHex, long amountSats, long feeRate, IReadOnlyList<string> inputs,
            string reference, out string? reason, LiteDatabase? db = null, Dictionary<string, VaultCoinRow>? coins = null)
        {
            reason = null;
            if (amountSats <= 0 || feeRate <= 0) { reason = "the amount and the fee rate must be positive"; return null; }
            var vault = BtcWithdrawals.CurrentKeyRead(scUID, db); // once per pass, check or block's apply
            if (vault == null) { reason = "the vault is not watched"; return null; }
            var chosen = HeldCoins(vault, inputs, reference, out reason, db, coins);
            return chosen == null ? null : Assemble(vault, destinationScriptHex, amountSats, feeRate, chosen, out reason);
        }

        /// <summary>The coins of a withdrawal's newest transaction, as state holds them; null when one is no longer held for it.</summary>
        private static List<VaultCoinRow>? HeldCoins(VaultDepositScriptRow vault, IReadOnlyList<string> inputs, string reference, out string? reason, LiteDatabase? db,
            Dictionary<string, VaultCoinRow>? coins = null)
        {
            reason = null;
            if (inputs == null || inputs.Count == 0 || inputs.Count > MaxInputs) { reason = "the transaction it replaces has no coins"; return null; }

            var chosen = new List<VaultCoinRow>();
            coins ??= BtcAttestStore.CoinsAt(inputs, db); // read at once
            foreach (var outpoint in inputs)
            {
                var coin = coins.GetValueOrDefault(outpoint ?? "");
                // Frozen too (#293): a frozen coin keeps its holders, and a false freeze must not strand a fee raise or release.
                if (coin == null || coin.Status is not (VaultCoinStatus.Pinned or VaultCoinStatus.Frozen) || !BtcWithdrawals.RefsOn(coin).Contains(reference, StringComparer.Ordinal) || coin.SmartContractUID != vault.SmartContractUID)
                {
                    reason = $"coin {outpoint} is not held for this withdrawal";
                    return null;
                }
                chosen.Add(coin);
            }
            return chosen;
        }

        /// <summary>
        /// The transaction that ends a withdrawal without paying it: the same coins in the same order, and one output,
        /// everything less the fee, back to the vault's own deposit script. It conflicts with every payment fixed for
        /// the withdrawal, so once Bitcoin shows it none of them can confirm. Null with the reason when the coins are
        /// no longer held for this withdrawal or the fee leaves less than a dust output.
        /// </summary>
        public static BtcCanonicalTx? BuildRelease(string scUID, long feeRate, IReadOnlyList<string> inputs, string reference, out string? reason, LiteDatabase? db = null)
        {
            reason = null;
            if (feeRate <= 0) { reason = "the fee rate must be positive"; return null; }
            var vault = BtcWithdrawals.CurrentKeyRead(scUID, db); // once per pass, check or block's apply
            if (vault == null) { reason = "the vault is not watched"; return null; }
            var chosen = HeldCoins(vault, inputs, reference, out reason, db);
            if (chosen == null) return null;

            var inputSats = chosen.Sum(c => c.ValueSats);
            long feeSats;
            try { feeSats = checked(VSize(chosen.Count) * feeRate); }
            catch (OverflowException) { reason = "the fee rate is out of range"; return null; }
            if (feeSats > inputSats - DustSats)
            {
                reason = $"a fee of {feeSats} sats ({chosen.Count} input(s) at {feeRate} sat/vB) leaves less than {DustSats} sats of the coins";
                return null;
            }
            return Serialize(chosen, new[] { (vault.ScriptHex, inputSats - feeSats) }, inputSats, 0, inputSats - feeSats, feeSats, out reason);
        }

        /// <summary>
        /// Whether an amount pays the Bitcoin fee of a transaction of <paramref name="inputs"/> coins at this rate and leaves an
        /// output. One that does not for one coin does not for any: from Globals.CoinsInValueOrderHeight no coin is looked for.
        /// </summary>
        private static bool BearsItsFee(long amountSats, long feeRate, int inputs, out long feeSats, out string? reason)
        {
            (feeSats, reason) = (0, null);
            try { feeSats = checked(VSize(inputs) * feeRate); }
            catch (OverflowException) { reason = "the fee rate is out of range"; return false; }
            if (feeSats <= amountSats - DustSats) return true;
            reason = $"a fee of {feeSats} sats ({inputs} input(s) at {feeRate} sat/vB) leaves less than {DustSats} sats to pay out of {amountSats}";
            return false;
        }

        /// <summary>
        /// Whether a replacement of <paramref name="inputs"/> coins at this rate can leave an output, and one of at least
        /// <paramref name="leastSats"/>. When not, <see cref="BuildReplacement"/> gives none that does, whatever the coins are.
        /// </summary>
        public static bool CanPayAtLeast(long amountSats, long feeRate, int inputs, long leastSats) =>
            BearsItsFee(amountSats, feeRate, inputs, out var feeSats, out _) && amountSats - feeSats >= leastSats;

        private static BtcCanonicalTx? Assemble(VaultDepositScriptRow vault, string destinationScriptHex, long amountSats, long feeRate, List<VaultCoinRow> chosen, out string? reason)
        {
            var inputSats = chosen.Sum(c => c.ValueSats);
            if (!BearsItsFee(amountSats, feeRate, chosen.Count, out var feeSats, out reason)) return null;

            var destinationSats = amountSats - feeSats;
            var changeSats = inputSats - amountSats;
            if (changeSats > 0 && changeSats < DustSats)
            {
                // What the coins hold beyond the amount is the vault's, and too little to be an output. It is not
                // given to the miners (nobody was debited for it; any holder could have burned the owner's remainder
                // a few hundred sats at a time): the change is made up to the smallest output out of the payout, so
                // the cost of an amount that leaves an awkward remainder is the requester's.
                var topUp = DustSats - changeSats;
                if (destinationSats - topUp < DustSats)
                {
                    reason = $"the coins hold {changeSats} sats more than the amount, too little for a change output; making it up from the payout leaves less than {DustSats} sats to pay";
                    return null;
                }
                destinationSats -= topUp;
                changeSats = DustSats;
            }

            var outputs = new List<(string ScriptHex, long Sats)> { (destinationScriptHex, destinationSats) };
            if (changeSats > 0) outputs.Add((vault.ScriptHex, changeSats));
            return Serialize(chosen, outputs, inputSats, destinationSats, changeSats, feeSats, out reason);
        }

        private static BtcCanonicalTx? Serialize(List<VaultCoinRow> chosen, IReadOnlyList<(string ScriptHex, long Sats)> outputs, long inputSats,
            long destinationSats, long changeSats, long feeSats, out string? reason)
        {
            reason = null;
            try
            {
                var network = FrostDkgAttestation.ConsensusNetwork;
                var tx = network.CreateTransaction();
                tx.Version = 2;
                tx.LockTime = LockTime.Zero;
                foreach (var coin in chosen)
                {
                    var split = coin.Outpoint.IndexOf(':');
                    tx.Inputs.Add(new TxIn(new OutPoint(uint256.Parse(coin.Outpoint.Substring(0, split)), uint.Parse(coin.Outpoint.Substring(split + 1))))
                    {
                        Sequence = new Sequence(InputSequence),
                    });
                }
                foreach (var (scriptHex, sats) in outputs)
                    tx.Outputs.Add(Money.Satoshis(sats), Script.FromHex(scriptHex));

                var bytes = tx.WithOptions(TransactionOptions.None).ToBytes();
                return new BtcCanonicalTx
                {
                    Txid = BtcMerkle.TxidOfStripped(bytes),
                    TxHex = Convert.ToHexString(bytes).ToLowerInvariant(),
                    Inputs = chosen.Select(c => c.Outpoint).ToList(),
                    InputSats = inputSats, DestinationSats = destinationSats, ChangeSats = changeSats, FeeSats = feeSats,
                };
            }
            catch (Exception ex)
            {
                reason = $"the transaction could not be built: {ex.Message}";
                return null;
            }
        }
    }
}
