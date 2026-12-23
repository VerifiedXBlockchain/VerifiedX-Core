using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Moving a vault's coins from a key that was replaced to its current key (docs/PLAN-vBTC-Bitcoin-Attestation.md,
    /// 8.8). A sweep takes the path of a withdrawal: the transaction is worked out from state and pinned, the old key's
    /// holders sign exactly that one, and Bitcoin showing it settles the sweep, its output a coin of the vault under the
    /// new key.
    ///
    /// <list type="bullet">
    /// <item><b>When.</b> When a key is replaced, and every <see cref="BtcAttestRules.TakeRetryBlocks"/> blocks after
    /// that for whatever the old key holds and no transaction holds: change of a withdrawal fixed before the re-key, a
    /// deposit somebody still sent to the old address.</item>
    /// <item><b>What.</b> The old key's free coins (up to <see cref="BtcCanonicalWithdrawal.MaxInputs"/>, largest first)
    /// in one transaction with one output to the current key, at <see cref="SweepFeeRate"/>. A withdrawal fixed on the
    /// old key's coins that has stopped moving gives its coins up to the sweep as it would to another withdrawal: the
    /// two conflict on Bitcoin, and if the sweep confirms the withdrawal is void and refunded in full.</item>
    /// <item><b>Its fee</b> is raised by rule like a bridge exit's: doubled after <see cref="BtcAttestRules.StuckPinBlocks"/>
    /// blocks unconfirmed. Nobody can cancel or release a sweep.</item>
    /// <item><b>Who pays.</b> The Bitcoin fee leaves the vault; no ledger row moves, so it falls on the vault's owner's
    /// figure, which is what is left of the vault's Bitcoin after every holder's claim. It is recorded on the vault's
    /// totals (<see cref="VaultDepositTotalRow.SweepFeeSats"/>).</item>
    /// </list>
    /// </summary>
    public static partial class BtcWithdrawals
    {
        /// <summary>The lowest fee rate a sweep is fixed at, sat/vB: a bridge exit's.</summary>
        public const long SweepFeeRate = ExitFeeRate;

        /// <summary>The highest fee rate a sweep is first fixed at, and the highest it is raised to, sat/vB.</summary>
        public const long SweepMaxFeeRate = 1_000;

        /// <summary>From Globals.SweepRateRingHeight the highest rate a sweep is first fixed at, sat/vB; raises still go to <see cref="SweepMaxFeeRate"/>.</summary>
        public const long SweepSampledMaxFeeRate = 100;

        /// <summary>Requesters whose paid withdrawals a sweep's rate needs; with fewer it starts at <see cref="SweepFeeRate"/> and is raised by rule.</summary>
        public const int SweepRateSamples = 5;

        /// <summary>VFX blocks a sweep's newest transaction may wait unconfirmed before its fee is doubled (about 72 minutes, some seven Bitcoin blocks).</summary>
        public const int SweepStuckBlocks = 360;

        /// <summary>
        /// The fee rate a new sweep is fixed at: what Bitcoin accepted from withdrawals requested in the last thousand
        /// blocks (the middle rate of the transactions that paid them), between <see cref="SweepFeeRate"/> and
        /// <see cref="SweepMaxFeeRate"/>. It follows Bitcoin's fee market from chain state alone; a sweep fixed at a rate
        /// Bitcoin ignores would leave the old key's coins there while its holders keep leaving. Only paid withdrawals
        /// count: requests that wait or are pinned can be cancelled or never paid, and anyone could steer every sweep's
        /// rate with a few of them at no cost but VFX fees (fourth review, round 2). A paid one costs its Bitcoin fee.
        /// </summary>
        /// <remarks>
        /// From <see cref="Globals.SweepRateRingHeight"/> the rate is read from the last paid withdrawals kept in state
        /// (VaultFigures.SweepRates, one row): their median weighted by amount, between <see cref="SweepFeeRate"/> and
        /// <see cref="SweepSampledMaxFeeRate"/>. Reading every withdrawal of the last thousand blocks let request spam slow
        /// every node every thirtieth block, and one sample per requester let fresh addresses set every sweep's rate.
        /// </remarks>
        public static long SweepRateAt(long vfxHeight, LiteDatabase? db = null)
        {
            if (vfxHeight >= Globals.SweepRateRingHeight && VaultFigures.SweepRateRing(db) is { } ring)
            {
                var live = ring.Samples.Where(s => s.Height > vfxHeight - VaultFigures.SweepRateWindowBlocks).ToList();
                if (live.Count < SweepRateSamples) return SweepFeeRate;
                var ordered = live.OrderBy(s => s.Rate).ThenBy(s => s.Ref, StringComparer.Ordinal).ToList();
                var half = (ordered.Sum(s => s.Weight) + 1) / 2;
                long seen = 0, median = SweepFeeRate;
                foreach (var s in ordered)
                {
                    seen += s.Weight;
                    if (seen >= half) { median = s.Rate; break; }
                }
                return Math.Clamp(median, SweepFeeRate, SweepSampledMaxFeeRate);
            }
            // Only the last thousand blocks' rows are read (indexed): every settled row ever kept was read before, for
            // every re-keyed vault every 30 blocks (fourth review).
            var since = vfxHeight - 1_000;
            var rates = (db ?? BtcAttestStore.Db).GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Find(x => x.RequestVfxHeight > since)
                .Where(w => w.State == VaultWithdrawalState.Settled && !w.IsSweep && !w.IsBridgeExit)
                // One sample a requester (its most recent), and at least five of them, read at the lower quartile: one
                // paid withdrawal at a high rate set every sweep's rate while it was the only one (fourth review, round 4).
                .GroupBy(w => w.Requester ?? "", StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(w => w.RequestVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal).First())
                .Select(w => w.Pins.FirstOrDefault(p => p.Txid == w.SettledTxid)?.FeeRate is > 0 and var r ? r : w.FeeRate)
                .OrderBy(r => r).ToList();
            var quartile = rates.Count < SweepRateSamples ? SweepFeeRate : rates[(rates.Count - 1) / 4];
            return Math.Clamp(quartile, SweepFeeRate, SweepMaxFeeRate);
        }

        /// <summary>
        /// The sats of a withdrawal or exit part of <paramref name="amountSats"/> that stay in the vault to make good what
        /// the vault lacks. The owner's figure is what is left of the vault's Bitcoin after every other claim; below zero,
        /// the vault holds less than its holders' claims by the difference (the shortfall), whether a sweep's fee the
        /// owner could not carry made it or Bitcoin took a coin or a deposit back. Each payment then leaves its share of
        /// the shortfall in the vault (its amount over all claims). 0 while the owner's figure covers it.
        /// For a payment fixed or settled in a block below <see cref="Globals.VaultShortfallSharedFromStartHeight"/>
        /// (<paramref name="vfxHeight"/> is that block's height), 0 as well until the vault has paid a sweep's fee, and
        /// what a payment leaves is the owner's for good. Either way it counts for the owner's figure, so the shortfall
        /// closes as the vault pays out and every payment is cut by the same part of its amount, in whatever order
        /// they are made. From that height what a payment leaves is also recorded as owed to who asked for it
        /// (<see cref="NoteShareToReturn"/>), a claim that ranks behind every holder's: it is paid back only once the
        /// vault holds more than it owes (<see cref="PayBackShares"/>).
        /// <paramref name="paidOutSats"/> is Bitcoin that has left the vault in a payment being matched to this very
        /// withdrawal: until the withdrawal is settled by it the owner's figure carries it as a loss, and it is not one,
        /// so the share is worked out as if it were still held.
        /// </summary>
        internal static long ShortfallShare(string scUID, long amountSats, long vfxHeight, LiteDatabase? db = null, long paidOutSats = 0) =>
            amountSats <= 0 ? 0 : ShareOf(ShortfallOf(scUID, vfxHeight, db), amountSats, paidOutSats);

        /// <summary>
        /// What <see cref="ShortfallShare"/> reads of a vault, read once: whether a shortfall is shared at all, the owner's
        /// figure and the vault's backing. A caller that works out the shares of many rows of one vault with nothing
        /// written in between (matching a payment to the vault's open rows, or a row to the vault's kept payments) reads
        /// these once, not once per row: each read of the owner's figure reads the vault's deposits, young coins and paid
        /// withdrawals.
        /// </summary>
        private static long _ownerFigureReads;
        /// <summary>How many times a vault's owner figure has been worked out in this process (a test counts the reads one block makes).</summary>
        internal static long OwnerFigureReads => System.Threading.Interlocked.Read(ref _ownerFigureReads);

        internal readonly record struct VaultShortfall(decimal? Owner, long BackingSats);

        /// <summary>The vault's <see cref="VaultShortfall"/> as it stands, for payments fixed or settled at <paramref name="vfxHeight"/>.</summary>
        /// <remarks>Read once per vault in a retry pass (<see cref="RetryReadsOnce"/>).</remarks>
        internal static VaultShortfall ShortfallOf(string scUID, long vfxHeight, LiteDatabase? db = null)
        {
            if (KeptShortfall(scUID, vfxHeight, db) is { } kept) return kept;
            var figure = ReadShortfall(scUID, vfxHeight, db);
            KeepShortfall(scUID, vfxHeight, db, figure);
            return figure;
        }

        private static VaultShortfall ReadShortfall(string scUID, long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.VaultShortfallSharedFromStartHeight && BtcAttestStore.Total(scUID, db).SweepFeeSats <= 0) return default;
            if (OwnerFigure(scUID) is not { } owner || owner >= 0M) return default;
            // The same backing figure as the owner's: Bitcoin under a stranded retired key backs no claim (BtcVaultKeys.BackingSats).
            return new VaultShortfall(owner, BtcVaultKeys.BackingSats(scUID, db));
        }

        /// <summary>The sats the vault holds less than it owes, as payments fixed or settled at <paramref name="vfxHeight"/> share it; 0 when none is shared.</summary>
        internal static long ShortfallSatsOf(string scUID, long vfxHeight, LiteDatabase? db = null) =>
            ShortfallOf(scUID, vfxHeight, db).Owner is decimal owner && owner < 0M ? (long)Math.Ceiling(-owner * BtcAttestBalance.SatsPerBtc) : 0;

        /// <summary>A payment's share of the shortfall <paramref name="figure"/> describes (<see cref="ShortfallShare"/>).</summary>
        internal static long ShareOf(VaultShortfall figure, long amountSats, long paidOutSats = 0)
        {
            if (amountSats <= 0 || figure.Owner is not { } owner || owner >= 0M) return 0;
            var shortfall = (long)Math.Ceiling(-owner * BtcAttestBalance.SatsPerBtc) - Math.Max(0, paidOutSats);
            if (shortfall <= 0) return 0;
            var held = figure.BackingSats + Math.Max(0, paidOutSats);
            var claims = held + shortfall;
            if (claims <= 0) return 0;
            var share = (long)Math.Ceiling((decimal)shortfall * amountSats / claims);
            return Math.Min(share, shortfall);
        }

        /// <summary>
        /// The owner's figure of a vault, in BTC: what is left of the vault's Bitcoin after every holder's claim, below
        /// zero when the vault holds less than it owes them. What is recorded as owed back ranks behind those claims and
        /// is not taken off here, as it is off what the owner can spend. Null for a vault with no state or no owner.
        /// </summary>
        /// <remarks>
        /// <paramref name="withYoungCoins"/>: whether coins not yet buried as deep as their value asks count (BtcDepositMaturity).
        /// They do when a shortfall is shared (a young coin is the vault's, it is no shortfall), and not when the surplus pays
        /// back what is owed: a payback becomes spendable at once, and a young deposit could still be undone.
        /// </remarks>
        private static decimal? OwnerFigure(string scUID, LiteDatabase? db = null, bool withYoungCoins = true, bool withSweepFees = true)
        {
            System.Threading.Interlocked.Increment(ref _ownerFigureReads);
            var state = SmartContractStateTrei.GetSmartContractState(scUID);
            if (state == null || string.IsNullOrEmpty(state.OwnerAddress)) return null;
            // A coin not yet deep enough is the vault's all the same: it waits to be spent by its owner, it is no shortfall.
            var height = StateWriteContext.StampHeight > 0 ? StateWriteContext.StampHeight : (Globals.LastBlock?.Height ?? 0);
            // With both counted, what the owner can spend is less the young coins and the sweep fees, and each is added back below: the
            // same figure without either, which are read from the vault's coins (its recent ones, and every free one of a vault with a
            // replaced key) and were read again after each withdrawal a block fixed.
            if (withYoungCoins && withSweepFees)
                return BtcVaultKeys.BackingSats(state.SmartContractUID) / BtcAttestBalance.SatsPerBtc
                       + VBTCService.GetOwnerLedgerBalance(state, state.OwnerAddress, height, feesFromHeight: -1) + BtcAttestBalance.OwedBackBtc(scUID, db);
            // The sweep fees kept back from what the owner can spend are not paid yet: until they are, they are no shortfall.
            return VBTCService.AttestedOwnerSpendable(state, state.OwnerAddress, height)
                   + BtcAttestBalance.OwedBackBtc(scUID, db) + (withYoungCoins ? BtcAttestBalance.YoungBtc(scUID, db) : 0M)
                   + (withSweepFees && height >= Globals.VaultFeesBookedHeight ? SweepFeesAhead(scUID, db, height) / BtcAttestBalance.SatsPerBtc : 0M);
        }

        /// <summary>
        /// What a withdrawal of <paramref name="amountSats"/> from the vault would be paid, before its Bitcoin fee, were it
        /// fixed in the block at <paramref name="vfxHeight"/>: its amount less its share of the vault's shortfall
        /// (<see cref="ShortfallShare"/>). The whole amount for a vault the chain does not watch. For a request not yet
        /// made this is what the vault would pay as it stands now: the share is worked out when the request is fixed.
        /// The rest of the amount is recorded as owed to the requester, and comes back as vBTC if the vault later holds
        /// more than it owes.
        /// </summary>
        public static long ExpectedPayoutSats(string scUID, long amountSats, long vfxHeight, LiteDatabase? db = null) =>
            BtcAttestBalance.IsAttestedVault(scUID, db) ? amountSats - ShortfallShare(scUID, amountSats, vfxHeight, db) : amountSats;

        /// <summary>
        /// The Bitcoin fees the vault's sweeps will pay, in sats: each fixed sweep's newest transaction's fee, and for coins a
        /// sweep will move that none is fixed for yet (free coins worth their input under a replaced key, or under the current
        /// key once it is due; not under a stranded key, which no sweep can move; and the change a payment fixed on such a key's
        /// coins will return to it) the fee of sweeping them at
        /// <see cref="SweepFeeRate"/>. From <see cref="Globals.VaultFeesBookedHeight"/> it is kept back from what the owner can
        /// spend (VBTCService.AttestedOwnerSpendable): a sweep's fee falls on the owner's figure when it is paid, and an owner
        /// who had spent it all left the vault short and every later payment cut. 0 for a vault with one key not due.
        /// </summary>
        /// <remarks>From <see cref="Globals.SweepAndStepAgreeHeight"/> (<paramref name="vfxHeight"/>) only coins a sweep could move
        /// are counted (BtcCanonicalWithdrawal.MovableSweeps): a coin no sweep can take, such as one of 576 to 2,085 sats left alone
        /// under a key, kept a fee back from the owner forever that no sweep would pay.</remarks>
        public static long SweepFeesAhead(string? scUID, LiteDatabase? db = null, long vfxHeight = 0) =>
            string.IsNullOrEmpty(scUID) ? 0 : VaultFigureReads.Read("sweepfees", scUID, vfxHeight, db, () => ReadSweepFeesAhead(scUID, db, vfxHeight)); // once per vault in an operation

        private static long ReadSweepFeesAhead(string scUID, LiteDatabase? db, long vfxHeight)
        {
            var keys = BtcAttestStore.ScriptRowsForVault(scUID, db);
            if (keys.Count == 0) return 0;
            var current = keys[^1];
            var currentDue = current.RekeyDueSinceVfxHeight > 0;
            if (keys.Count < 2 && !currentDue) return 0;
            long fees = 0;
            // From VaultAccountingV3Height at the most a sweep of those coins can be fixed or raised to: SweepMaxFeeRate, or
            // BtcCanonicalWithdrawal.MaxFeeRate for a key one of whose coins an exit part holds (a sweep outbids a stuck exit
            // part up to it, StalledOnKeyRate); and never more than the coins can pay, less the dust a sweep must leave. Kept
            // back at the floor, a sweep fixed or raised above it took the difference from the holders after the owner had
            // spent it.
            var atCeiling = vfxHeight >= Globals.VaultAccountingV3Height;
            var exitHeld = new HashSet<string>(StringComparer.Ordinal);
            // A vault with an open bridge lock can have an exit part pinned on a moving key's coins at any block, and a sweep then
            // outbids it up to BtcCanonicalWithdrawal.MaxFeeRate once it stalls: its moving keys are kept back at that ceiling
            // from the start. Kept back at SweepMaxFeeRate until a part was pinned, an owner that spent its surplus first left
            // the difference to the holders. A vault no lock draws on keeps SweepMaxFeeRate.
            var exitsCanDraw = atCeiling && VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.OpenLocksOf(scUID).Any(l => l.RemainingAmount > 0);
            long CeilingOf(string script) => exitsCanDraw || exitHeld.Contains(script) ? BtcCanonicalWithdrawal.MaxFeeRate : SweepMaxFeeRate;
            long Payable(long feeSats, long sats) => Math.Max(0, Math.Min(feeSats, sats - BtcCanonicalWithdrawal.DustSats));
            var fixedFor = new HashSet<string>(StringComparer.Ordinal);
            var toMove = new Dictionary<string, List<long>>(StringComparer.Ordinal);
            void Add(string script, long sats)
            {
                if (!toMove.TryGetValue(script, out var values)) toMove[script] = values = new List<long>();
                values.Add(sats);
            }
            bool Moves(VaultDepositScriptRow? key) =>
                key != null && key.StrandedSinceVfxHeight <= 0 && (key.RetiredAtVfxHeight > 0 || (currentDue && key.ScriptHex == current.ScriptHex));
            // Each coin's key looked up once per script in the read, not once per coin: a vault's coins share a few keys, and a
            // vault of many pinned or free coins looked every one of them up again each time its figure was read.
            var keyOfScript = new Dictionary<string, VaultDepositScriptRow?>(StringComparer.Ordinal);
            VaultDepositScriptRow? KeyOf(VaultCoinRow? coin)
            {
                if (coin == null) return null;
                var script = coin.ScriptHex ?? "\0" + coin.SmartContractUID;   // a coin with no script is its vault's first key's
                if (!keyOfScript.TryGetValue(script, out var key))
                    keyOfScript[script] = key = BtcAttestStore.ScriptRowOfCoin(coin, db);
                return key;
            }
            var payments = new List<(VaultWithdrawalRow Row, VaultPin Live)>();
            var fixedRows = BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Pinned, db)
                .Select(r => (Row: r, Live: r.Pins.LastOrDefault(p => !p.Dead))).Where(r => r.Live != null).ToList();
            // The coins they spend, read at once: one search of the store each was most of the read.
            var coinsOfFixed = BtcAttestStore.CoinsAt(fixedRows.SelectMany(r => atCeiling ? r.Live!.Inputs : r.Live!.Inputs.Take(1)), db);
            VaultCoinRow? CoinOfFixed(string outpoint) => string.IsNullOrEmpty(outpoint) ? null : coinsOfFixed.GetValueOrDefault(outpoint);
            foreach (var (pinned, newest) in fixedRows)
            {
                var live = newest!;
                if (!pinned.IsSweep) { payments.Add((pinned, live)); continue; }
                if (atCeiling)
                {
                    var held = live.Inputs.Sum(i => CoinOfFixed(i)?.ValueSats ?? 0);
                    fees += Math.Max(live.FeeSats, Payable(BtcCanonicalWithdrawal.VSize(live.Inputs.Count) * SweepMaxFeeRate, held));
                }
                else fees += live.FeeSats;
                fixedFor.UnionWith(live.Inputs);
            }
            var paymentCoins = new HashSet<string>(StringComparer.Ordinal); // a coin two payments hold (a takeover) is one coin
            foreach (var (pinned, live) in payments)
            {
                if (atCeiling)
                {
                    // From VaultAccountingV3Height a payment fixed on a moving key's coins is booked by those coins: once it
                    // stalls a sweep outbids it and takes them in its place (StalledOnKeyRate, BtcCanonicalWithdrawal.BuildSweep),
                    // and its change, the other way it can end, is fewer and smaller coins than those. Booked by its change, a
                    // payment with little or none kept back little or nothing for a sweep of its coins. Not the coins a sweep
                    // already fixed holds (counted above).
                    foreach (var input in live.Inputs)
                    {
                        var held = CoinOfFixed(input);
                        var heldKey = KeyOf(held);
                        if (held == null || fixedFor.Contains(input) || !Moves(heldKey)) continue;
                        if (pinned.IsBridgeExit) exitHeld.Add(heldKey!.ScriptHex);
                        if (paymentCoins.Add(input) && BtcCanonicalWithdrawal.WorthItsInput(held.ValueSats, SweepFeeRate)) Add(heldKey!.ScriptHex, held.ValueSats);
                    }
                    continue;
                }
                // A payment fixed on coins of a key that is moving returns its change to that key, and a sweep moves it on.
                var key = live.Inputs.Count == 0 ? null : KeyOf(CoinOfFixed(live.Inputs[0]));
                if (atCeiling && pinned.IsBridgeExit && Moves(key)) exitHeld.Add(key!.ScriptHex);
                if (Moves(key) && BtcCanonicalWithdrawal.WorthItsInput(live.ChangeSats, SweepFeeRate))
                    Add(key!.ScriptHex, live.ChangeSats);
            }
            foreach (var coin in BtcAttestStore.FreeCoinsOf(scUID, db))
            {
                if (fixedFor.Contains(coin.Outpoint) || !BtcCanonicalWithdrawal.WorthItsInput(coin.ValueSats, SweepFeeRate)) continue;
                var key = KeyOf(coin);
                if (Moves(key))
                    Add(key!.ScriptHex, coin.ValueSats);
            }
            var movableOnly = vfxHeight >= Globals.SweepAndStepAgreeHeight;
            foreach (var (script, values) in toMove)
            {
                var rate = atCeiling ? CeilingOf(script) : SweepFeeRate;
                if (movableOnly)
                {
                    foreach (var (inputs, sats) in BtcCanonicalWithdrawal.MovableSweeps(values, SweepFeeRate))
                        fees += atCeiling ? Payable(BtcCanonicalWithdrawal.VSize(inputs) * rate, sats) : BtcCanonicalWithdrawal.VSize(inputs) * rate;
                    continue;
                }
                for (var from = 0; from < values.Count; from += BtcCanonicalWithdrawal.MaxInputs)
                {
                    var inputs = Math.Min(values.Count - from, BtcCanonicalWithdrawal.MaxInputs);
                    // At the ceiling never more than the coins can pay: kept back beyond them, the owner's figure went below
                    // zero and every holder's payment was cut by a shortfall no sweep would take.
                    fees += atCeiling ? Payable(BtcCanonicalWithdrawal.VSize(inputs) * rate, values.Skip(from).Take(inputs).Sum())
                        : BtcCanonicalWithdrawal.VSize(inputs) * rate;
                }
            }
            return fees;
        }

        /// <summary>
        /// What would be recorded as owed to the requester of a withdrawal that is paid <paramref name="payoutSats"/> of
        /// <paramref name="amountSats"/>: the rest, from <see cref="Globals.VaultShortfallSharedFromStartHeight"/>; nothing
        /// below it, where what a payment leaves is the owner's for good. It is paid back only if the vault later holds
        /// more than it owes.
        /// </summary>
        public static long ExpectedReturnSats(long amountSats, long payoutSats, long vfxHeight) =>
            vfxHeight >= Globals.VaultShortfallSharedFromStartHeight ? Math.Max(0, amountSats - payoutSats) : 0;

        /// <summary>The reason of the Base refund of what an exit part was not paid of its share, written by the chain under "{burn}#{vault}#share".</summary>
        public const string ExitPartShareReason = "EXIT_PART_SHARE";

        /// <summary>The id of the refund of the share one vault's part of an exit left unpaid: the part's own refund id and "#share".</summary>
        public static string ShareRefundId(string burnId, string scUID) => VBTCBridgeRefundState.PartRefundId(burnId, scUID) + "#share";

        /// <summary>
        /// From <see cref="Globals.VaultShortfallSharedFromStartHeight"/>, as a withdrawal or exit part is settled: what
        /// its transaction did not pay of its amount, up to its share of the vault's shortfall, is recorded on the row as
        /// owed to who asked for the payment. The part stays in the vault and counts for the owner's figure, so the
        /// shortfall closes as below the height; but the owner cannot spend it (it is taken off what the owner can spend
        /// until it is paid back). The record is a claim behind every holder's, paid back by <see cref="PayBackShares"/>.
        /// Nothing is recorded for a sweep, or for a row whose share has been paid back already.
        /// </summary>
        private static void NoteShareToReturn(VaultWithdrawalRow row, string txid, long vfxHeight, LiteDatabase? db)
        {
            if (row.ShareReturnedAtVfxHeight > 0) return; // settled again after its share was paid back: counted as given
            row.ShareReturnSats = 0;
            row.ShareReturnDueBitcoinHeight = 0;
            if (vfxHeight < Globals.VaultShortfallSharedFromStartHeight || row.IsSweep || row.ShortfallShareSats <= 0) return;
            var paid = row.Pins.FirstOrDefault(p => p.Txid == txid);
            if (paid == null) return;
            var back = Math.Min(row.ShortfallShareSats, row.AmountSats - (paid.DestinationSats + paid.FeeSats));
            if (back <= 0) return;
            if (row.IsBridgeExit && !(VBTCBridgeBtcExitState.GetByBurnHash(row.ExitBurnHash ?? "") is { } exit && IsPartOf(row, exit))) return;
            var settledIn = paid.Inputs.Select(i => BtcAttestStore.Coin(i, db)?.SpentInHeight ?? 0).DefaultIfEmpty(0).Max();
            if (settledIn <= 0) settledIn = BtcAttestStore.GetMeta(db)?.EventsThroughHeight ?? 0;
            row.ShareReturnSats = back;
            row.ShareReturnDueBitcoinHeight = settledIn + BtcAttestRules.ShareReturnBlocks;
            BtcAttestStore.AddShareOwed(row.SmartContractUID, back, db);
        }

        /// <summary>
        /// Every <see cref="BtcAttestRules.TakeRetryBlocks"/> blocks from <see cref="Globals.VaultShortfallSharedFromStartHeight"/>:
        /// a vault that holds more than it owes pays back what its settled payments recorded as owed
        /// (<see cref="NoteShareToReturn"/>), out of that surplus and before any of it is the owner's. Oldest first (by the
        /// Bitcoin height each was due, then by reference), each in full, and none before its settling transaction is
        /// buried <see cref="BtcAttestRules.ShareReturnBlocks"/> Bitcoin blocks; it stops at the first the surplus does
        /// not cover, so a later one is never paid ahead of an earlier one. A withdrawal's requester is credited vBTC. A
        /// bridge exit's burner is refunded on Base: the chain records the refund under <see cref="ShareRefundId"/> for
        /// the validators to sign, the same amount is given back on the part's locks so that what is minted stays backed,
        /// and the exit counts as having paid that much less. An exit recorded without a burner has nobody to refund:
        /// the amount is given back on its locks alone. Only what its locks can take back is refunded (a lock that is
        /// gone or out of use takes nothing), and the rest of the record lapses to the owner. What is paid back comes off
        /// the owner's figure.
        /// A function of state and height: every node pays the same records back in the same block.
        /// </summary>
        private static void PayBackShares(long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.VaultShortfallSharedFromStartHeight || vfxHeight % BtcAttestRules.TakeRetryBlocks != 0) return;
            var through = BtcAttestStore.GetMeta(db)?.EventsThroughHeight ?? 0;
            foreach (var vault in BtcAttestStore.ShareReturnsDue(through, db).GroupBy(r => r.SmartContractUID, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                // From VaultAccountingV3Height the sweep fees kept back are spoken for: no surplus to pay back from. Counted as
                // the owner's, a payback spent them, and the sweep's fee then fell on the holders.
                if (OwnerFigure(vault.Key, db, withYoungCoins: false, withSweepFees: vfxHeight < Globals.VaultAccountingV3Height) is not { } owner || owner <= 0M) continue;
                var surplus = (long)Math.Floor(owner * BtcAttestBalance.SatsPerBtc);
                foreach (var due in vault.OrderBy(r => r.ShareReturnDueBitcoinHeight).ThenBy(r => r.Ref, StringComparer.Ordinal))
                {
                    var row = BtcAttestStore.Withdrawal(due.Ref, db);
                    if (row == null || row.State != VaultWithdrawalState.Settled || row.ShareReturnedAtVfxHeight > 0 || row.ShareReturnSats <= 0) continue;
                    var back = row.ShareReturnSats;
                    if (back > surplus) break;
                    if (row.IsBridgeExit)
                    {
                        var exit = VBTCBridgeBtcExitState.GetByBurnHash(row.ExitBurnHash ?? "");
                        if (exit == null || !IsPartOf(row, exit)) break; // nothing later is paid ahead of it
                        // One pass: what each lock takes back is read before any is given back. Below BridgeGiveBackMinimumHeight
                        // a lock gives back no more than it has drawn now, and the rest lapses to the owner. From it each lock is
                        // asked for what the part drew there, whatever another give-back left drawn on it: the pass gives what a
                        // lock took in for others back to them, places a give-back too small to reopen its lock by its rule (on
                        // this part's own locks too, recorded there), and the share is given back whole or stays owed. A
                        // blacklisted lock takes nothing on either side of the height; what it would have taken lapses, as before.
                        var whole = vfxHeight >= Globals.BridgeGiveBackMinimumHeight && BtcAttestBalance.IsAttestedVault(row.SmartContractUID, db);
                        var plan = new List<(string LockId, long Sats)>();
                        var planned = 0L;
                        var onItsLocks = GivenBackAllocationsOf(exit, vfxHeight).Where(a => VaultOfLock(a) == row.SmartContractUID);
                        if (whole) onItsLocks = LessSharesGivenBack(onItsLocks, new[] { row }); // what it drew, less a share already given back
                        foreach (var allocation in onItsLocks.OrderBy(a => a.LockId, StringComparer.Ordinal))
                        {
                            var held = VBTCBridgeLockState.GetByLockId(allocation.LockId);
                            if (held == null || held.IsBlacklisted) continue;
                            var sats = Math.Min(back - planned, whole ? SatsOf(allocation.UnlockAmount) : Math.Min(SatsOf(allocation.UnlockAmount), held.UnlockedAmountSats));
                            if (sats <= 0) continue;
                            plan.Add((allocation.LockId, sats));
                            planned += sats;
                        }
                        var givenOnLocks = VBTCBridgeLockState.RestoreUnlocks(plan.Select(p => (p.LockId, p.Sats / BtcAttestBalance.SatsPerBtc, p.Sats)).ToList(), vfxHeight, allOrNothing: whole,
                            outstandingByVault: whole ? OutstandingOnVaults(exit, new[] { row }, vfxHeight) : null);
                        if (whole && givenOnLocks.Any(g => !g))
                        {
                            // Its locks could not take it back: it stays owed and is tried again at the next look. Those after it
                            // are not held up by it, as they are by one the vault's surplus does not cover.
                            ErrorLogUtility.LogError($"Bridge exit for burn {exit.BaseBurnTxHash}: the {back} sats its part on vault {row.SmartContractUID} was not paid could not be given back on the vault's locks at block {vfxHeight}; it stays owed.",
                                "BtcWithdrawals.PayBackShares()");
                            continue;
                        }
                        var restored = 0L;
                        for (var i = 0; i < plan.Count; i++)
                        {
                            if (!givenOnLocks[i]) continue;
                            restored += plan[i].Sats;
                            if (vfxHeight >= Globals.ExitShareGivenBackHeight)
                                (row.ShareGivenBackOnLocks ??= new()).Add(new PoolUnlockAllocation
                                    { LockId = plan[i].LockId, SmartContractUID = row.SmartContractUID, UnlockAmount = plan[i].Sats / BtcAttestBalance.SatsPerBtc });
                        }
                        if (restored > 0)
                        {
                            BtcAttestStore.AddSettledExit(row.SmartContractUID, -restored, db);
                            if (!string.IsNullOrEmpty(exit.BaseBurner))
                                VBTCBridgeRefundState.TryInsert(new VBTCBridgeRefundState
                                {
                                    RefundId = ShareRefundId(exit.BaseBurnTxHash, row.SmartContractUID),
                                    BaseBurnTxHash = exit.BaseBurnTxHash,
                                    BaseBurner = exit.BaseBurner!,
                                    AmountSats = restored,
                                    Reason = ExitPartShareReason,
                                    VfxTxHash = exit.ExitTxHash,
                                    VfxHeight = vfxHeight,
                                });
                        }
                        surplus -= restored;
                        SCLogUtility.Log($"Bridge exit for burn {exit.BaseBurnTxHash}: of the {back} sats its part on vault {row.SmartContractUID} was not paid, {restored} are given back on its locks at block {vfxHeight}" +
                            (string.IsNullOrEmpty(exit.BaseBurner) || restored <= 0 ? "." : $" and refunded to {exit.BaseBurner}."), "BtcWithdrawals.PayBackShares()");
                    }
                    else
                    {
                        var amount = back / BtcAttestBalance.SatsPerBtc;
                        if (!StateData.RefundVbtcWithdrawalEscrow(row.SmartContractUID, row.Requester, amount))
                        {
                            ErrorLogUtility.LogError($"The {amount} withdrawal {row.Ref} was not paid could not be credited to {row.Requester} on {row.SmartContractUID}.", "BtcWithdrawals.PayBackShares()");
                            break; // nothing later is paid ahead of it
                        }
                        BtcAttestStore.AddShareReturn(row.SmartContractUID, back, db);
                        surplus -= back;
                        SCLogUtility.Log($"vBTC withdrawal {row.RequestHash} on {row.SmartContractUID}: {amount} it was not paid is credited back to {row.Requester} at block {vfxHeight}.", "BtcWithdrawals.PayBackShares()");
                    }
                    BtcAttestStore.AddShareOwed(row.SmartContractUID, -back, db);
                    row.ShareReturnedAtVfxHeight = vfxHeight;
                    row.ShareReturnDueBitcoinHeight = 0;
                    BtcAttestStore.SaveWithdrawal(row, db);
                }
            }
        }

        /// <summary>
        /// What was given back of a bridge exit part's share, in sats: refunded to its burner and restored on its locks
        /// (<see cref="PayBackShares"/>, recorded from <see cref="Globals.ExitShareGivenBackHeight"/>). The part owes that
        /// much less from then on: a Bitcoin reorganisation deeper than the share's wait can undo its payment, and paying,
        /// refunding or giving it back again in full would count the share twice. 0 for any other row.
        /// </summary>
        internal static long ShareGivenBackSats(VaultWithdrawalRow row) => row.ShareGivenBackOnLocks?.Sum(a => SatsOf(a.UnlockAmount)) ?? 0;

        /// <summary>What a withdrawal or exit part still owes its requester or burner: its amount less a share given back (<see cref="ShareGivenBackSats"/>).</summary>
        internal static long OwedSats(VaultWithdrawalRow row) => row.AmountSats - ShareGivenBackSats(row);

        /// <summary>
        /// The part of a row's amount a transaction fixed for it now leaves unpaid (<see cref="VaultWithdrawalRow.ShortfallShareSats"/>):
        /// a share already given back (<see cref="ShareGivenBackSats"/>) and the row's share of the vault's shortfall on what
        /// it still owes (<see cref="ShortfallShare"/>). A transaction fixed before the share was given back keeps the share it
        /// was fixed with, which holds what was given back: its payout is unchanged by the giving back, a fee raise included.
        /// </summary>
        internal static long ShareLeftUnpaid(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db = null, long paidOutSats = 0) =>
            ShareGivenBackSats(row) + ShortfallShare(row.SmartContractUID, OwedSats(row), vfxHeight, db, paidOutSats);

        /// <summary><see cref="ShareLeftUnpaid(VaultWithdrawalRow, long, LiteDatabase?, long)"/> with the vault's figures already read.</summary>
        internal static long ShareLeftUnpaid(VaultWithdrawalRow row, VaultShortfall figure, long paidOutSats) =>
            ShareGivenBackSats(row) + ShareOf(figure, OwedSats(row), paidOutSats);

        /// <summary>
        /// The locks an exit gives back for <paramref name="parts"/>, less what their shares given back already restored on
        /// each lock (<see cref="ShareGivenBackSats"/>): restored twice, a lock would be freed of a draw another exit made. An
        /// allocation nothing was given back on is returned as it is.
        /// </summary>
        private static List<PoolUnlockAllocation> LessSharesGivenBack(IEnumerable<PoolUnlockAllocation> allocations, IEnumerable<VaultWithdrawalRow> parts)
        {
            var given = parts.SelectMany(p => p.ShareGivenBackOnLocks ?? new List<PoolUnlockAllocation>())
                .GroupBy(a => a.LockId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(a => SatsOf(a.UnlockAmount)), StringComparer.Ordinal);
            var left = new List<PoolUnlockAllocation>();
            foreach (var allocation in allocations)
            {
                if (!given.TryGetValue(allocation.LockId, out var already) || already <= 0)
                {
                    left.Add(allocation);
                    continue;
                }
                var sats = SatsOf(allocation.UnlockAmount);
                var taken = Math.Min(already, sats);
                given[allocation.LockId] = already - taken;
                if (sats - taken > 0)
                    left.Add(new PoolUnlockAllocation { LockId = allocation.LockId, SmartContractUID = allocation.SmartContractUID, UnlockAmount = (sats - taken) / BtcAttestBalance.SatsPerBtc });
            }
            return left;
        }

        /// <summary>
        /// A withdrawal that is closed unpaid after its share had been paid back to its requester: what was paid back, in
        /// sats, taken out of the row and of the vault's total as it is counted against the refund. 0 for any other row.
        /// </summary>
        private static long TakeBackReturnedShare(VaultWithdrawalRow row, LiteDatabase? db)
        {
            if (row.ShareReturnedAtVfxHeight == 0 || row.ShareReturnSats <= 0 || row.IsBridgeExit || row.IsSweep) return 0;
            var given = row.ShareReturnSats;
            BtcAttestStore.AddShareReturn(row.SmartContractUID, -given, db);
            row.ShareReturnSats = 0;
            row.ShareReturnedAtVfxHeight = 0;
            BtcAttestStore.SaveWithdrawal(row, db);
            return given;
        }

        /// <summary>Every sweep's reference starts with this, and the signing ceremony is told it as the withdrawal it signs for.</summary>
        public const string SweepPrefix = "sweep:";

        public static bool IsSweepReference(string? reference) => reference != null && reference.StartsWith(SweepPrefix, StringComparison.Ordinal);

        /// <summary>A sweep's reference: the vault, the generation it moves from, the block, and a number for a second sweep in one block.</summary>
        private static string SweepRefOf(string scUID, int generation, long vfxHeight, int n) => $"{SweepPrefix}{scUID}|g{generation}@{vfxHeight}#{n}";

        /// <summary>
        /// Fixes a sweep for every replaced key of the vault that holds free coins. A function of state and height: every
        /// node fixes the same transactions at the same block.
        /// </summary>
        public static void PlanSweeps(string? scUID, long vfxHeight, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID)) return;
            var keys = BtcAttestStore.ScriptRowsForVault(scUID, db);
            if (keys.Count < 2) return;
            var outerPlan = _planReads;
            _planReads = new PlanReads(scUID, db); // what the plan reads, kept for all its replaced keys
            if (PlanReadsOf(scUID, db) is { } plan) plan.Keys = keys;
            try { PlanSweepsOfKeys(scUID, keys, vfxHeight, db); }
            finally { _planReads = outerPlan; }
        }

        private static void PlanSweepsOfKeys(string scUID, List<VaultDepositScriptRow> keys, long vfxHeight, LiteDatabase? db)
        {
            var current = keys[^1];
            long? market = null;
            // What withdrawals hold, read once for all its replaced keys (fourth review, round 3: once per key).
            var coinsHeld = BtcAttestStore.CoinsAt(PinnedOfPlan(scUID, db).Where(r => !r.IsSweep)
                .SelectMany(r => r.Pins.Where(p => !p.Dead).SelectMany(p => p.Inputs)), db);
            var heldCoins = coinsHeld.Values.Where(c => c.Status == VaultCoinStatus.Pinned).ToList();
            var keyOf = new Dictionary<string, string?>(StringComparer.Ordinal); // each coin's key, once per script
            foreach (var old in keys.Take(keys.Count - 1))
            {
                // A replaced key with no free coin and no coin a withdrawal holds has nothing a sweep could take: the
                // same answer as building one, without reading the market (most re-keyed vaults, most of the time).
                if (!heldCoins.Any(c => string.Equals(KeyScriptOf(c, keyOf, db), old.ScriptHex, StringComparison.Ordinal))
                    && BtcAttestStore.FreeCoinsInValueOrder(scUID, old.ScriptHex, withScriptless: old.ScriptHex == keys[0].ScriptHex, largestFirst: true, 0, want: 1, most: 1, _ => true, db).Read == 0) continue;
                var marketRate = market ??= SweepRateAt(vfxHeight, db);
                // A withdrawal on the replaced key that has gone unconfirmed past the stopped window gives its coins up
                // at double its own rate, even when that rate is above the market's: otherwise one that never confirms
                // keeps its coins (with the vault's change) under a key whose holders are leaving. Only when it is
                // actually taken; free coins alone go at the market rate.
                var rate = marketRate;
                var stalled = StalledOnKeyRate(scUID, old, vfxHeight, db, coinsHeld);
                List<string> takenFrom = new();
                string? reason = null;
                var tx = stalled > marketRate ? BtcCanonicalWithdrawal.BuildSweep(old, current, stalled, vfxHeight, out takenFrom, out reason, db) : null;
                if (tx != null && takenFrom.Count > 0) rate = stalled;
                else tx = BtcCanonicalWithdrawal.BuildSweep(old, current, rate, vfxHeight, out takenFrom, out reason, db);
                if (tx == null) continue;
                var n = 0;
                string reference;
                do reference = SweepRefOf(scUID, old.Generation, vfxHeight, n++); while (BtcAttestStore.Withdrawal(reference, db) != null);
                var row = new VaultWithdrawalRow
                {
                    Ref = reference, SmartContractUID = scUID, RequestHash = "", Requester = "", AmountSats = tx.InputSats,
                    DestinationScriptHex = current.ScriptHex, FeeRate = rate, RequestVfxHeight = vfxHeight,
                    State = VaultWithdrawalState.Waiting, IsSweep = true, SweepFromScriptHex = old.ScriptHex,
                };
                PinInPlan(scUID, row, tx, vfxHeight, db); // what the plan keeps stays, as the sweep's fix leaves it
                SCLogUtility.Log($"Vault {scUID}: {tx.Inputs.Count} coin(s) of key generation {old.Generation} ({tx.InputSats} sats) fixed on Bitcoin transaction {tx.Txid} to the current key (generation {current.Generation}), {tx.FeeSats} sats of fee"
                    + (takenFrom.Count > 0 ? $"; taken from {string.Join(", ", takenFrom)}, which had stopped moving." : "."), "BtcWithdrawals.PlanSweeps()");
            }
        }

        /// <summary>
        /// The rate at which a sweep of <paramref name="old"/> takes the coins of a withdrawal fixed on that key that has
        /// gone <see cref="BtcAttestRules.StuckPinBlocks"/> blocks without confirming (counted as for a takeover): double
        /// the highest such withdrawal's rate, at most <see cref="SweepMaxFeeRate"/>. 0 when there is none, or when double
        /// its rate would pass the ceiling (it pays enough to be confirmed). <paramref name="coinsRead"/>: coins the caller has read
        /// already; a coin's key does not change.
        /// </summary>
        /// <remarks>
        /// In a sweep plan (<see cref="PlanReads"/>) it is worked out for every key of the vault at once, the pinned withdrawals gone
        /// through once, and kept until the store is written: worked out for one key at a time, every pinned withdrawal was read and
        /// gone through again for each replaced key that holds a coin. Each key gets the rate it got alone.
        /// </remarks>
        internal static long StalledOnKeyRate(string scUID, VaultDepositScriptRow old, long vfxHeight, LiteDatabase? db, Dictionary<string, VaultCoinRow>? coinsRead = null)
        {
            if (PlanReadsOf(scUID, db) is not { } plan) return StalledRatesByKey(scUID, vfxHeight, db, coinsRead, BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Pinned, db), false, out _).GetValueOrDefault(old.ScriptHex);
            if (plan.StalledRates == null || plan.StalledHeight != vfxHeight)
            {
                plan.StalledRates = StalledRatesByKey(scUID, vfxHeight, db, coinsRead, PinnedOfPlan(scUID, db), true, out plan.StalledMixed);
                plan.StalledHeight = vfxHeight;
            }
            return plan.StalledRates.GetValueOrDefault(old.ScriptHex);
        }

        /// <summary><see cref="StalledOnKeyRate"/> of every key a stopped withdrawal of the vault spends a coin of; a key not in it has 0.</summary>
        /// <remarks><paramref name="mixedKeys"/>: whether a pinned withdrawal spends coins of more than one key (then a sweep of one key
        /// writes coins another key's rate is worked out from).</remarks>
        private static Dictionary<string, long> StalledRatesByKey(string scUID, long vfxHeight, LiteDatabase? db, Dictionary<string, VaultCoinRow>? coinsRead, List<VaultWithdrawalRow> pinned,
            bool askMixed, out bool mixedKeys)
        {
            var best = new Dictionary<string, long>(StringComparer.Ordinal);
            VaultCoinRow? CoinOf(string outpoint) => !string.IsNullOrEmpty(outpoint) && coinsRead?.GetValueOrDefault(outpoint) is { } read ? read : BtcAttestStore.Coin(outpoint, db);
            var keyOf = new Dictionary<string, string?>(StringComparer.Ordinal); // each coin's key, once per script
            mixedKeys = askMixed && pinned.Any(r => !r.IsSweep && r.Pins.LastOrDefault(p => !p.Dead) is { } live
                && live.Inputs.Select(i => KeyScriptOf(CoinOf(i), keyOf, db)).Distinct(StringComparer.Ordinal).Skip(1).Any());
            // The rate offered to each key one of these coins is held under.
            void Offer(IEnumerable<string> inputs, long rate)
            {
                foreach (var key in inputs.Select(i => KeyScriptOf(CoinOf(i), keyOf, db)).Distinct(StringComparer.Ordinal))
                    if (key != null) best[key] = Math.Max(best.GetValueOrDefault(key), rate);
            }
            foreach (var row in pinned)
            {
                if (row.IsSweep) continue;
                if (row.IsBridgeExit)
                {
                    // From Globals.ReplacedKeyCoinsHeight an exit part on the replaced key that can be raised no further: the sweep
                    // outbids it at twice its rate, at most the rate any withdrawal may pay (an exit part is raised up to that one,
                    // past the sweep's own ceiling); BtcCanonicalWithdrawal.BuildSweep takes its coin. Its fee falls on the owner's
                    // figure, as every sweep's does; the coin otherwise paid nobody.
                    if (vfxHeight < Globals.ReplacedKeyCoinsHeight || !IsStuck(row, long.MaxValue, vfxHeight, db)) continue;
                    var live = row.Pins.LastOrDefault(p => !p.Dead);
                    if (live == null) continue;
                    var pays = live.FeeRate > 0 ? live.FeeRate : row.FeeRate;
                    var outbid = Math.Min(2 * pays, BtcCanonicalWithdrawal.MaxFeeRate);
                    if (outbid > pays) Offer(live.Inputs, outbid);
                    continue;
                }
                var newest = row.Pins.LastOrDefault(p => !p.Dead);
                if (newest == null || vfxHeight < MovingSince(row) + BtcAttestRules.StuckPinBlocks) continue;
                var doubled = 2 * (newest.FeeRate > 0 ? newest.FeeRate : row.FeeRate);
                if (doubled <= SweepMaxFeeRate) Offer(newest.Inputs, doubled);
            }
            return best;
        }

        /// <summary>
        /// What a vault's sweep plan (<see cref="PlanSweeps"/>) reads, kept for all its replaced keys while the store is not written:
        /// the vault's pinned withdrawals, the rate at which a sweep of each key takes the coins of stopped ones
        /// (<see cref="StalledOnKeyRate"/>) and the coins a sweep may take (<see cref="TakeableCoins"/>). Read for each replaced key
        /// that holds a coin, a vault of many keys and stopped withdrawals read them all again for each key, in every plan. What
        /// is kept is what a read now would return: all of it is read again once the store has been written
        /// (<see cref="BtcAttestStore.WritesVersion"/>; a sweep fixed for one key, for instance), and it is dropped when the plan
        /// ends. It lives only in memory, on the thread running the plan.
        /// </summary>
        private sealed class PlanReads
        {
            public readonly string Vault;
            public readonly LiteDatabase? Db;
            public long Version = -1;
            public List<VaultWithdrawalRow>? Pinned;
            public Dictionary<string, long>? StalledRates;
            public long StalledHeight = -1;
            public List<TakeableFact>? Takeable;
            /// <summary>Whether a pinned withdrawal of the plan's vault spends coins of more than one key (<see cref="StalledRatesByKey"/>).</summary>
            public bool StalledMixed;
            /// <summary>The vault's keys, as the plan read them (<see cref="PlanSweeps"/>).</summary>
            public List<VaultDepositScriptRow>? Keys;
            public long TakeableHeight = -1;
            public PlanReads(string vault, LiteDatabase? db) => (Vault, Db) = (vault, db);
        }

        [ThreadStatic] private static PlanReads? _planReads;

        /// <summary>What the open sweep plan keeps of this vault, current with the store; null outside a plan, or for another vault or database.</summary>
        private static PlanReads? PlanReadsOf(string scUID, LiteDatabase? db)
        {
            var plan = _planReads;
            if (plan == null || !string.Equals(plan.Vault, scUID, StringComparison.Ordinal) || !ReferenceEquals(plan.Db, db)) return null;
            var version = BtcAttestStore.WritesVersion;
            if (plan.Version != version)
            {
                plan.Version = version;
                (plan.Pinned, plan.StalledRates, plan.StalledHeight, plan.Takeable, plan.TakeableHeight, plan.Keys) = (null, null, -1, null, -1, null);
            }
            return plan;
        }

        /// <summary>
        /// A sweep fixed in the open plan (<see cref="Pin"/>). Of what the plan keeps, the fix writes only the coins its transaction
        /// spends (each now held by the sweep too, or by it alone) and the sweep's own row, now pinned. So, unless something else
        /// was written meanwhile or one of its writes failed quietly, a read now gives: the pinned withdrawals as kept, with the
        /// sweep's row added; the coins a sweep may take as kept, less those it spends (a coin a sweep holds is never one to take,
        /// as a sweep never stops moving); and the rates stopped withdrawals give each key, worked out again from those pinned
        /// rows (they depend only on those rows and their coins' keys, which the fix does not change). Kept so, and the plan's
        /// next replaced keys do not read the vault's pinned withdrawals and the stopped ones' coins again; otherwise all of it
        /// is read again, as before. The same sweeps are fixed on the same coins.
        /// </summary>
        private static void PinInPlan(string scUID, VaultWithdrawalRow row, BtcCanonicalTx tx, long vfxHeight, LiteDatabase? db)
        {
            var plan = PlanReadsOf(scUID, db);
            var version = BtcAttestStore.WritesVersion;
            var ownWrites = BtcAttestStore.WritesOnThisThread;
            using var quietFailures = new VerifiedXCore.Extensions.DbExtensions.FailureScope(
                BtcAttestStore.AllCollections.Concat(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.StoreCollections).ToArray());
            Pin(row, tx, vfxHeight, db);
            var afterFix = version + (BtcAttestStore.WritesOnThisThread - ownWrites);
            if (plan == null || plan.Version != version || quietFailures.Count > 0 || BtcAttestStore.WritesVersion != afterFix
                || !row.IsSweep || row.State != VaultWithdrawalState.Pinned) return;
            var spent = new HashSet<string>(tx.Inputs, StringComparer.Ordinal);
            plan.Version = afterFix;
            plan.Pinned?.Add(row);
            // The rates stopped withdrawals give each key: a sweep spends coins of its own replaced key only, so every other key's
            // rate stands, unless a withdrawal spends coins of more than one key; then they are worked out again from the rows.
            if (plan.StalledMixed) (plan.StalledRates, plan.StalledHeight) = (null, -1);
            if (plan.Takeable != null) plan.Takeable = plan.Takeable.Where(f => !spent.Contains(f.Coin.Outpoint)).ToList();
            PlanKeptAcrossSweeps++;
        }

        /// <summary>How many times a sweep plan kept what it read across a sweep it fixed (tests).</summary>
        internal static long PlanKeptAcrossSweeps;

        /// <summary>The vault's keys as the open sweep plan read them; null outside one.</summary>
        private static List<VaultDepositScriptRow>? KeysOfPlan(string scUID, LiteDatabase? db) => PlanReadsOf(scUID, db)?.Keys;

        /// <summary>The vault's pinned withdrawals, read once for the open sweep plan.</summary>
        private static List<VaultWithdrawalRow> PinnedOfPlan(string scUID, LiteDatabase? db) =>
            PlanReadsOf(scUID, db) is { } plan
                ? plan.Pinned ??= BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Pinned, db)
                : BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Pinned, db);

        /// <summary>The coins a sweep may take (<see cref="TakeableCoins"/> outside a retry pass), read once for the open sweep plan.</summary>
        private static List<TakeableFact> TakeableOfPlan(string scUID, long vfxHeight, LiteDatabase? db, Func<List<TakeableFact>> read)
        {
            if (PlanReadsOf(scUID, db) is not { } plan) return read();
            if (plan.Takeable == null || plan.TakeableHeight != vfxHeight)
            {
                plan.Takeable = read();
                plan.TakeableHeight = vfxHeight;
            }
            return plan.Takeable;
        }

        /// <summary>
        /// The script of the key a coin is held under (<see cref="BtcAttestStore.ScriptRowOfCoin"/>), looked up once per script in
        /// <paramref name="known"/>: a vault's coins share a few keys, and nothing written while one plan runs changes a key.
        /// </summary>
        private static string? KeyScriptOf(VaultCoinRow? coin, Dictionary<string, string?> known, LiteDatabase? db)
        {
            if (coin == null) return null;
            var script = coin.ScriptHex ?? "\0" + coin.SmartContractUID;   // a coin with no script is its vault's first key's
            if (!known.TryGetValue(script, out var key))
                known[script] = key = BtcAttestStore.ScriptRowOfCoin(coin, db)?.ScriptHex;
            return key;
        }

        /// <summary>Every <see cref="BtcAttestRules.TakeRetryBlocks"/> blocks: the sweeps of every vault with a replaced key.</summary>
        private static void PlanAllSweeps(long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight % BtcAttestRules.TakeRetryBlocks != 0) return;
            var vaults = (db ?? BtcAttestStore.Db).GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts)
                .Find(x => x.RetiredAtVfxHeight > 0).Select(x => x.SmartContractUID).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            foreach (var vault in vaults)
                PlanSweeps(vault, vfxHeight, db);
        }

        /// <summary>As <see cref="MaySign"/>, for a sweep (its reference is what the ceremony is told it signs for).</summary>
        public static (bool Ok, string Reason) MaySignSweep(string reference, string scUID, string txid)
        {
            var row = BtcAttestStore.Withdrawal(reference);
            if (row == null || !row.IsSweep || !string.Equals(row.SmartContractUID, scUID, StringComparison.Ordinal))
                return (false, "This sweep is not recorded for the vault in state");
            return IsPinnedTransactionOf(reference, txid, Globals.LastBlock?.Height ?? 0);
        }

        /// <summary>A sweep is settled: Bitcoin shows its transaction, and its output is the vault's coin under the current key.</summary>
        private static void SettleSweep(VaultWithdrawalRow row, string txid, long vfxHeight, LiteDatabase? db)
        {
            var pin = row.Pins.FirstOrDefault(p => p.Txid == txid);
            if (pin != null) BtcAttestStore.AddSweepFee(row.SmartContractUID, pin.FeeSats, db);
            SCLogUtility.Log($"Vault {row.SmartContractUID}: sweep {row.Ref} settled by Bitcoin transaction {txid} at block {vfxHeight} ({pin?.FeeSats} sats of fee).", "BtcWithdrawals.SettleSweep()");
        }
    }
}
