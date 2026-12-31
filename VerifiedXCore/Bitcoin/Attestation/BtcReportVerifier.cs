using System.Numerics;
using LiteDB;
using NBitcoin;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>What one reported Bitcoin transaction does to a vault's coins. Derived by the verifier, never stated by the report.</summary>
    public sealed class BtcCoinEffect
    {
        public bool IsSpend { get; init; }
        /// <summary>A recorded coin spent by a transaction too large to prove: frozen, not spent (#171). IsSpend is false.</summary>
        public bool IsFreeze { get; init; }
        public string Outpoint { get; init; } = "";
        public string SmartContractUID { get; init; } = "";
        public long Sats { get; init; }
        /// <summary>The Bitcoin transaction that creates (for a new coin) or spends (for a spend) the coin.</summary>
        public string Txid { get; init; } = "";
        public long BitcoinHeight { get; init; }
        public bool IsCoinbase { get; init; }
        /// <summary>For a new coin: the vault deposit script it pays (which of the vault's keys holds it).</summary>
        public string? ScriptHex { get; init; }
        // The key read for this output, for the coin totals written during the same application.
        internal VaultDepositScriptRow? DepositKey { get; init; }
        /// <summary>
        /// For a spend read from the transaction's bytes: the transaction without witness data and every output it pays,
        /// so that what it paid can be matched to a withdrawal or exit part the chain has not fixed on it
        /// (<see cref="BtcWithdrawals"/>, payment attribution). Null for a spend-only event.
        /// </summary>
        public string? TxHex { get; init; }
        public IReadOnlyList<BtcTxOutput>? Outputs { get; init; }
    }

    /// <summary>One output of a reported Bitcoin transaction: the script it pays and how much.</summary>
    public sealed class BtcTxOutput
    {
        public string ScriptHex { get; set; } = "";
        public long Sats { get; set; }
    }

    public sealed class BtcReportOutcome
    {
        /// <summary>Null when the report is valid.</summary>
        public string? Error { get; init; }
        public string ReportHash { get; init; } = "";
        /// <summary>Headers to store, with their Bitcoin heights.</summary>
        public List<(long Height, BtcHeader Header)> NewHeaders { get; init; } = new();
        /// <summary>The first height whose stored header is replaced (0 when the headers only extend the tip).</summary>
        public long ReplacesFromHeight { get; init; }
        public long NewTipHeight { get; init; }
        public string NewTipHash { get; init; } = "";
        public List<BtcCoinEffect> Effects { get; init; } = new();
        /// <summary>True for the last part of a forward report: the events-through height moves to the report's block.</summary>
        public bool AdvancesEventsThrough { get; init; }
        /// <summary>For a quiet report: the height the events-through height moves to (0 otherwise).</summary>
        public long QuietThroughHeight { get; init; }
        /// <summary>The position of the last event (parts continue in block order).</summary>
        public long LastPosition { get; init; }
        /// <summary>True for a rewind: the events of every block from <see cref="ReplacesFromHeight"/> up are taken back.</summary>
        public bool IsRewind { get; init; }

        public bool Ok => Error == null;
        internal static BtcReportOutcome Fail(string reason) => new() { Error = reason };
    }

    /// <summary>
    /// Decides whether a Bitcoin report is valid, from chain state alone (docs/PLAN-vBTC-Bitcoin-Attestation.md, 3.1-3.3).
    /// The same function runs at mempool admission, in block validation and when the block is applied, so every node
    /// reaches the same verdict and the same effects.
    ///
    /// What a valid report establishes, and by what:
    /// <list type="bullet">
    /// <item>its headers are Bitcoin: each extends the last and meets the target the rules require;</item>
    /// <item>the reported block is buried: <see cref="BtcAttestRules.Depth"/> attested headers sit on top of it;</item>
    /// <item>each event transaction is in that block: a Merkle branch to the header, bound to the coinbase's depth;</item>
    /// <item>what each transaction does to vault coins: read from the transaction's own inputs and outputs;</item>
    /// <item>which Bitcoin branch is followed, and that skipped blocks held nothing: two thirds of the epoch's signers.</item>
    /// </list>
    /// </summary>
    public static class BtcReportVerifier
    {
        /// <param name="stalled">A stalled report (BtcReportOutage): every rule but the count of its signatures, which must be
        /// at least one and fewer than the quorum (<see cref="CheckStalledSignatures"/>).</param>
        public static BtcReportOutcome Verify(BtcReport report, long vfxHeight, long reportTime, LiteDatabase? db = null, bool stalled = false)
        {
            db ??= BtcAttestStore.Db;
            if (report == null) return BtcReportOutcome.Fail("no report");
            if (!BtcAttestRules.Recording(vfxHeight)) return BtcReportOutcome.Fail("Bitcoin reports are not accepted before the recording height");

            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return BtcReportOutcome.Fail("the Bitcoin view has not been initialised (no checkpoint)");

            // ── Shape ───────────────────────────────────────────────────────────────────────────────────────
            if (report.V != 1) return BtcReportOutcome.Fail("unknown report version");
            if (report.Rewind != null) return BtcReportOutcome.Fail("a rewind is carried by its own transaction type, not by a report");
            if (string.IsNullOrEmpty(report.Scope)) return BtcReportOutcome.Fail("a report names its scope");
            if (report.Headers.Count > BtcAttestRules.MaxHeaders) return BtcReportOutcome.Fail($"a report carries at most {BtcAttestRules.MaxHeaders} headers");
            if (report.Events.Count > BtcAttestRules.MaxEventsPerReport) return BtcReportOutcome.Fail($"a report carries at most {BtcAttestRules.MaxEventsPerReport} events");
            if (report.Part < 1) return BtcReportOutcome.Fail("the report's part number is out of range");
            if (report.BlockHeight < 0 || report.ReplaceAbove < 0) return BtcReportOutcome.Fail("heights cannot be negative");
            if (report.Part > 1 && (report.Headers.Count > 0 || report.ReplaceAbove != 0))
                return BtcReportOutcome.Fail("only the first part of a report carries headers");
            var forward = report.Scope == BtcReport.ScopeAll;
            // From the rule every Merkle proof sibling has one spelling: lowercase hex, as honest builders write it. The
            // siblings decode either case, and the report's hash is taken over the text, so one uppercase letter made a
            // true report a different report (a new hash for the same block).
            if (vfxHeight >= Globals.StalledReportEvidenceHeight && !ProofsSpelledOnce(report))
                return BtcReportOutcome.Fail("every Merkle proof sibling is 64 lowercase hex characters");

            // ── What state alone refuses, before the signatures: a copy of a report already mined (anyone can wrap one
            // with a new timestamp) costs a node nothing but this. The same conditions are checked again below. ─────
            if (report.ReplaceAbove == 0 && report.BlockHeight > 0)
            {
                if (report.BlockHeight <= meta.CheckpointHeight) return BtcReportOutcome.Fail("blocks at or below the checkpoint are not reported");
                if (report.Scope == BtcReport.ScopeAll)
                {
                    if (meta.PendingNextPart == 0)
                    {
                        if (report.Part != 1) return BtcReportOutcome.Fail("the first part of this block's report has not been applied");
                        if (report.BlockHeight <= meta.EventsThroughHeight)
                            return BtcReportOutcome.Fail($"block {report.BlockHeight} is at or below the events-through height {meta.EventsThroughHeight}");
                    }
                    else if (report.BlockHeight != meta.PendingPartBlockHeight || report.Part != meta.PendingNextPart)
                        return BtcReportOutcome.Fail($"part {meta.PendingNextPart} for block {meta.PendingPartBlockHeight} is expected next");
                }
                else if (report.BlockHeight > meta.EventsThroughHeight)
                    return BtcReportOutcome.Fail("a backfill report is for a block whose events were already reported");
            }
            if (report.ReplaceAbove == 0 && report.BlockHeight == 0 && QuietRangeRefusal(report, meta, db) is { } quietRefusal)
                return BtcReportOutcome.Fail(quietRefusal);
            if (report.ReplaceAbove != 0)
            {
                // A header replacement's copy: its headers are now the stored ones (fourth review, round 4).
                if (meta.PendingNextPart != 0) return BtcReportOutcome.Fail("a header replacement cannot interrupt a multi-part report");
                if (report.ReplaceAbove < meta.EventsThroughHeight || report.ReplaceAbove < meta.CheckpointHeight)
                    return BtcReportOutcome.Fail("headers at or below the events-through height cannot be replaced by this report (that takes a rewind)");
                if (report.ReplaceAbove >= meta.TipHeight) return BtcReportOutcome.Fail("there is nothing above that height to replace");
                if (report.Headers.Count > 0 && BtcHeader.TryParse(report.Headers[0], out var firstReplacing) && firstReplacing != null
                    && string.Equals(BtcAttestStore.HeaderAt(report.ReplaceAbove + 1, db)?.Hash, firstReplacing.Hash, StringComparison.Ordinal))
                    return BtcReportOutcome.Fail("the replacing headers do not carry more work than the headers they replace");
            }

            // ── Signatures (checked before the heavier work; they bind every field through the hash) ─────────
            var hash = report.Hash();
            var signatureError = stalled ? CheckStalledSignatures(report, hash, vfxHeight, db) : CheckSignatures(report, hash, vfxHeight, db);
            if (signatureError != null) return BtcReportOutcome.Fail(signatureError);

            // ── Headers ─────────────────────────────────────────────────────────────────────────────────────
            var rules = BtcChainRules.Current;
            var accepted = new Dictionary<long, BtcHeader>();
            var baseHeight = meta.TipHeight;
            long replacesFrom = 0;
            if (report.ReplaceAbove != 0)
            {
                // A reorganisation of headers whose blocks have had no events reported: nothing but headers changes.
                if (report.BlockHeight != 0 || !forward || report.Events.Count != 0 || report.Part != 1 || !report.Final
                    || report.CarriesCoinbaseProof || report.BlockHash != null)
                    return BtcReportOutcome.Fail("a header replacement carries headers only");
                if (meta.PendingNextPart != 0) return BtcReportOutcome.Fail("a header replacement cannot interrupt a multi-part report");
                if (report.ReplaceAbove < meta.EventsThroughHeight || report.ReplaceAbove < meta.CheckpointHeight)
                    return BtcReportOutcome.Fail("headers at or below the events-through height cannot be replaced by this report (that takes a rewind)");
                if (report.ReplaceAbove >= meta.TipHeight) return BtcReportOutcome.Fail("there is nothing above that height to replace");
                if (report.Headers.Count == 0) return BtcReportOutcome.Fail("a header replacement carries the replacing headers");
                baseHeight = report.ReplaceAbove;
                replacesFrom = report.ReplaceAbove + 1;
            }

            // Below the base, the stored chain; above it, only what this report has brought so far.
            BtcHeader? Lookup(long h) => h > baseHeight ? (accepted.TryGetValue(h, out var a) ? a : null) : BtcAttestStore.HeaderAt(h, db);

            var newHeaders = new List<(long, BtcHeader)>(report.Headers.Count);
            var height = baseHeight;
            foreach (var hex in report.Headers)
            {
                if (!BtcHeader.TryParse(hex, out var header) || header == null || !string.Equals(header.Hex, hex, StringComparison.Ordinal))
                    return BtcReportOutcome.Fail("a header is not 80 bytes of lowercase hex");
                height++;
                var reason = rules.Validate(header, height, Lookup)
                    ?? (vfxHeight >= Globals.BtcHeaderLimitsHeight ? BtcChainRules.LimitsRefusal(header, height, reportTime) : null);
                if (reason != null) return BtcReportOutcome.Fail(reason);
                accepted[height] = header;
                newHeaders.Add((height, header));
            }
            var newTip = height;
            var newTipHash = newHeaders.Count > 0 ? newHeaders[^1].Item2.Hash : meta.TipHash;

            if (report.ReplaceAbove != 0)
            {
                // The replacing branch leaves the stored chain at its base and carries more work than what it replaces.
                var branchRefusal = BtcChainRules.BranchRefusal(baseHeight, meta.TipHeight, newHeaders, h => BtcAttestStore.HeaderAt(h, db), mustDiverge: true);
                if (branchRefusal != null) return BtcReportOutcome.Fail(branchRefusal);
                return new BtcReportOutcome { ReportHash = hash, NewHeaders = newHeaders, ReplacesFromHeight = replacesFrom, NewTipHeight = newTip, NewTipHash = newTipHash };
            }

            // ── A quiet report: the next QuietBlocks blocks hold no vault event ─────────────────────────────
            if (report.BlockHeight == 0)
            {
                if (!forward || report.Events.Count != 0 || report.Part != 1 || !report.Final || report.CarriesCoinbaseProof)
                    return BtcReportOutcome.Fail("a report without a block carries headers only");
                if (meta.PendingNextPart != 0) return BtcReportOutcome.Fail("a quiet report cannot interrupt a multi-part report");
                // The range is fixed by state: exactly the next QuietBlocks blocks, buried like any reported block. It
                // carries the headers that bury them and no others, so every validator builds the same report.
                var quietThrough = meta.EventsThroughHeight + BtcAttestRules.QuietBlocks;
                // Already buried by the attested headers: it carries none. Otherwise it carries the headers up to the
                // one that completes the burial, and that one is its last.
                var exact = rules.BuriedAt(quietThrough, meta.TipHeight, BtcAttestRules.Depth, Lookup) != null
                    ? report.Headers.Count == 0
                    : rules.BuriedAt(quietThrough, newTip, BtcAttestRules.Depth, Lookup) == newTip;
                // It names the last block of its range, so that it is a statement about those blocks and no others.
                if (report.BlockHash == null || !string.Equals(Lookup(quietThrough)?.Hash, report.BlockHash, StringComparison.Ordinal))
                    return BtcReportOutcome.Fail($"a quiet report names the hash of the last block of its range (block {quietThrough})");
                if (!exact)
                    return BtcReportOutcome.Fail($"a quiet report covers blocks {meta.EventsThroughHeight + 1} to {quietThrough} and carries the headers through the one that buries them ({BtcAttestRules.Depth} of full difficulty), no more and no fewer");
                return new BtcReportOutcome { ReportHash = hash, NewHeaders = newHeaders, NewTipHeight = newTip, NewTipHash = newTipHash, QuietThroughHeight = quietThrough };
            }

            // ── The reported block ──────────────────────────────────────────────────────────────────────────
            var block = report.BlockHeight;
            if (block <= meta.CheckpointHeight) return BtcReportOutcome.Fail("blocks at or below the checkpoint are not reported");
            // The one report about a block that may be empty: a last part that only closes the block (what was left
            // for it when the earlier parts were built has since been reported another way).
            if (report.Events.Count == 0 && !(forward && report.Part > 1 && report.Final))
                return BtcReportOutcome.Fail("a report about a block carries at least one event");

            VaultDepositScriptRow? scopedVault = null;
            long afterPosition = -1;
            if (forward)
            {
                if (meta.PendingNextPart == 0)
                {
                    if (report.Part != 1) return BtcReportOutcome.Fail("the first part of this block's report has not been applied");
                    if (block <= meta.EventsThroughHeight) return BtcReportOutcome.Fail($"block {block} is at or below the events-through height {meta.EventsThroughHeight}");
                }
                else
                {
                    if (block != meta.PendingPartBlockHeight || report.Part != meta.PendingNextPart)
                        return BtcReportOutcome.Fail($"part {meta.PendingNextPart} for block {meta.PendingPartBlockHeight} is expected next");
                    afterPosition = meta.PendingLastPosition;
                }
            }
            else
            {
                if (report.Part != 1 || !report.Final) return BtcReportOutcome.Fail("a backfill report has one part");
                scopedVault = BtcAttestStore.ScriptRowForVault(report.Scope, db);
                if (scopedVault == null) return BtcReportOutcome.Fail($"no vault {report.Scope} is known to the Bitcoin view");
                if (block > meta.EventsThroughHeight) return BtcReportOutcome.Fail("a backfill report is for a block whose events were already reported");
                // From the earliest of its keys: a deposit to a replaced key that the forward reports missed is still the vault's.
                var watchedFrom = BtcAttestStore.ScriptRowsForVault(report.Scope, db).Min(k => k.WatchFromBitcoinHeight);
                if (block < watchedFrom) return BtcReportOutcome.Fail($"block {block} is before vault {report.Scope} is watched from ({watchedFrom})");
            }

            // Burial: enforced here, not left to the signers.
            if (rules.BuriedAt(block, newTip, BtcAttestRules.Depth, Lookup) == null)
                return BtcReportOutcome.Fail($"block {block} is not under {BtcAttestRules.Depth} attested headers of full difficulty (attested tip {newTip})");

            var blockHeader = Lookup(block);
            if (blockHeader == null) return BtcReportOutcome.Fail($"the header of block {block} is not attested");
            if (!string.Equals(blockHeader.Hash, report.BlockHash, StringComparison.Ordinal))
                return BtcReportOutcome.Fail($"a report about a block names that block's hash (block {block} is {blockHeader.Hash})");

            // The coinbase proof fixes the depth of the block's tree for every event: the coinbase itself, or, when a
            // miner made it too large to carry, its last block and its length. A part with no events (one that only
            // closes the block) has nothing to bind and carries none.
            var depth = 0;
            if (report.Events.Count > 0)
            {
                string? coinbaseError;
                if (report.CoinbaseTxHex != null)
                {
                    if (report.CoinbaseState != null || report.CoinbaseTailHex != null || report.CoinbaseBytes != null)
                        return BtcReportOutcome.Fail("a report carries one coinbase proof");
                    coinbaseError = BtcTxInclusion.VerifyCoinbase(blockHeader, report.CoinbaseTxHex, report.CoinbaseBranch, out depth, out _, out _);
                }
                else
                    coinbaseError = BtcTxInclusion.VerifyCoinbaseTail(blockHeader, report.CoinbaseState, report.CoinbaseTailHex, report.CoinbaseBytes, report.CoinbaseBranch, out depth);
                if (coinbaseError != null) return BtcReportOutcome.Fail($"coinbase proof: {coinbaseError}");
            }
            else if (report.CarriesCoinbaseProof)
                return BtcReportOutcome.Fail("a report with no events carries no coinbase proof");

            // ── Events ──────────────────────────────────────────────────────────────────────────────────────
            var effects = new List<BtcCoinEffect>();
            var overlay = new Dictionary<string, VaultCoinStatus>(StringComparer.Ordinal); // coins touched earlier in this report
            var lastPosition = afterPosition;
            var onePosition = vfxHeight >= Globals.BtcEventProofHeight;
            foreach (var ev in report.Events)
            {
                if (ev == null) return BtcReportOutcome.Fail("an event is empty");
                if (ev.Position <= lastPosition) return BtcReportOutcome.Fail("events are in block order, each transaction once");
                lastPosition = ev.Position;

                // Every event is a transaction with its bytes and its proof. What it does is read from those bytes;
                // nothing about it is taken on the signers' word. Except a transaction too large to carry: its id is
                // proven, and the coins it spends, on the signers' word, are frozen rather than spent (#171).
                if (ev.TxHex == null)
                {
                    if (ev.Txid == null && ev.Spends == null) return BtcReportOutcome.Fail("an event carries its transaction and its proof");
                    var spendOnly = VerifySpendOnly(ev, blockHeader, depth, block, scopedVault?.SmartContractUID, overlay, effects, db, vfxHeight);
                    if (spendOnly != null) return BtcReportOutcome.Fail($"spend-only event at position {ev.Position}: {spendOnly}");
                    continue;
                }
                if (ev.Txid != null || ev.Spends != null)
                    return BtcReportOutcome.Fail("an event with its transaction names no txid or coins: they are read from the transaction");
                var inclusion = BtcTxInclusion.Verify(blockHeader, ev.TxHex, ev.Position, ev.Branch, depth, out var tx, out var id, onePosition);
                if (inclusion != null) return BtcReportOutcome.Fail($"event at position {ev.Position}: {inclusion}");
                var txid = id!;
                // A transaction Bitcoin refuses on its own sits only in a block Bitcoin refuses, however much work is on it.
                if (vfxHeight >= Globals.BtcTxMoneyRangeHeight && BtcTxRules.Refusal(tx!) is { } refused)
                    return BtcReportOutcome.Fail($"transaction {txid} is not valid Bitcoin: {refused}");
                var isCoinbase = tx!.IsCoinBase;
                if (isCoinbase != (ev.Position == 0)) return BtcReportOutcome.Fail("only the transaction at position 0 is a coinbase");
                var spends = isCoinbase ? new List<string>() : tx.Inputs.Select(i => BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N)).ToList();
                var outputs = tx.Outputs.Select((o, i) => ((long)i, o.ScriptPubKey.ToHex().ToLowerInvariant(), o.Value.Satoshi)).ToList();

                var added = DeriveEffects(txid, isCoinbase, spends, outputs, block, scopedVault?.SmartContractUID, overlay, effects, db, ev.TxHex);
                if (added == 0)
                    return BtcReportOutcome.Fail($"transaction {txid} touches no vault coin{(scopedVault != null ? " of " + scopedVault.SmartContractUID : "")}; a report carries only transactions that do");
            }

            // No vault holds more than can exist: its totals stay within a long, and no credit is unbounded. What it holds is
            // followed through the effects in order, so a payment that spends its coins and returns change counts once.
            if (vfxHeight >= Globals.BtcTxMoneyRangeHeight)
            {
                var held = new Dictionary<string, long>(StringComparer.Ordinal);
                var status = new Dictionary<string, VaultCoinStatus?>(StringComparer.Ordinal); // each coin as this report leaves it so far
                foreach (var effect in effects)
                {
                    if (!held.TryGetValue(effect.SmartContractUID, out var sats)) sats = BtcAttestStore.Total(effect.SmartContractUID, db).HeldSats;
                    // As applying moves the totals (SaveCoin): a new coin counts; a spent or frozen one stops counting only if
                    // it counted (unspent or pinned), not when it was frozen already. Each is at most MaxMoney, so no step overflows.
                    if (effect.IsSpend || effect.IsFreeze)
                    {
                        var before = status.TryGetValue(effect.Outpoint, out var touched) ? touched : BtcAttestStore.Coin(effect.Outpoint, db)?.Status;
                        if (before is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned) sats -= effect.Sats;
                        status[effect.Outpoint] = effect.IsSpend ? VaultCoinStatus.Spent : VaultCoinStatus.Frozen;
                    }
                    else
                    {
                        sats += effect.Sats;
                        status[effect.Outpoint] = VaultCoinStatus.Unspent;
                    }
                    if (sats > BtcTxRules.MaxMoney) return BtcReportOutcome.Fail($"vault {effect.SmartContractUID} would hold more than {BtcTxRules.MaxMoney} satoshis");
                    held[effect.SmartContractUID] = sats;
                }
            }

            return new BtcReportOutcome
            {
                ReportHash = hash, NewHeaders = newHeaders, NewTipHeight = newTip, NewTipHash = newTipHash, Effects = effects,
                AdvancesEventsThrough = forward && report.Final, LastPosition = lastPosition,
            };
        }

        /// <summary>
        /// What state alone refuses of a quiet report, before its signatures: the checks the quiet branch below makes, read
        /// from the same values. Its range is fixed by state, so a copy of one already mined names a block its range has
        /// moved past. The header it must name is the stored one, or the one of its own headers that lands at that height
        /// (the branch below reads the same one once its headers are accepted). Null when these checks pass.
        /// </summary>
        private static string? QuietRangeRefusal(BtcReport report, AttestationMetaRow meta, LiteDatabase db)
        {
            if (report.Scope != BtcReport.ScopeAll || report.Events.Count != 0 || report.Part != 1 || !report.Final || report.CarriesCoinbaseProof)
                return "a report without a block carries headers only";
            if (meta.PendingNextPart != 0) return "a quiet report cannot interrupt a multi-part report";
            var quietThrough = meta.EventsThroughHeight + BtcAttestRules.QuietBlocks;
            string? named = null;
            if (quietThrough <= meta.TipHeight)
                named = BtcAttestStore.HeaderAt(quietThrough, db)?.Hash;
            else if (quietThrough - meta.TipHeight - 1 < report.Headers.Count
                     && BtcHeader.TryParse(report.Headers[(int)(quietThrough - meta.TipHeight - 1)], out var carried) && carried != null)
                named = carried.Hash;
            if (report.BlockHash == null || !string.Equals(named, report.BlockHash, StringComparison.Ordinal))
                return $"a quiet report names the hash of the last block of its range (block {quietThrough})";
            return null;
        }

        /// <summary>
        /// Decides whether a rewind is valid (plan section 7). A rewind is for a Bitcoin reorganisation that reaches
        /// blocks whose vault events this chain has already applied: it names the last height the two branches share,
        /// carries the headers of the branch that replaced the rest, and takes the applied events back. It rests on
        /// the same things as a report: the headers are Bitcoin (each extends the last and meets its target), the
        /// replacing branch carries more work than the one it replaces, and two thirds of the epoch's signers say this
        /// is the branch to follow. It carries no events; the new branch's blocks are reported afterwards like any others.
        /// </summary>
        public static BtcReportOutcome VerifyRewind(BtcReport report, long vfxHeight, long reportTime, LiteDatabase? db = null)
        {
            db ??= BtcAttestStore.Db;
            if (report == null) return BtcReportOutcome.Fail("no rewind");
            if (!BtcAttestRules.Recording(vfxHeight)) return BtcReportOutcome.Fail("Bitcoin rewinds are not accepted before the recording height");
            var meta = BtcAttestStore.GetMeta(db);
            if (meta == null) return BtcReportOutcome.Fail("the Bitcoin view has not been initialised (no checkpoint)");

            if (report.V != 1) return BtcReportOutcome.Fail("unknown rewind version");
            if (report.Rewind != true) return BtcReportOutcome.Fail("a rewind says that it is one");
            if (report.Scope != BtcReport.ScopeAll || report.BlockHeight != 0 || report.Events.Count != 0 || report.Part != 1 || !report.Final
                || report.CarriesCoinbaseProof || report.BlockHash != null)
                return BtcReportOutcome.Fail("a rewind carries a height and headers only");
            if (report.Headers.Count == 0) return BtcReportOutcome.Fail("a rewind carries the replacing headers");
            if (report.Headers.Count > BtcAttestRules.MaxHeaders) return BtcReportOutcome.Fail($"a rewind carries at most {BtcAttestRules.MaxHeaders} headers");

            var to = report.ReplaceAbove;
            if (to < meta.CheckpointHeight) return BtcReportOutcome.Fail("a rewind cannot go below the checkpoint");
            if (to >= meta.TipHeight) return BtcReportOutcome.Fail("there is nothing above that height to rewind");
            // Needed only when something of the replaced blocks was applied: their events, or the mined parts of a
            // block's report that is still under way. Otherwise a report's header replacement does it.
            var appliedAbove = to < meta.EventsThroughHeight || (meta.PendingNextPart != 0 && to < meta.PendingPartBlockHeight);
            if (!appliedAbove) return BtcReportOutcome.Fail("no events were applied above that height; a report's header replacement is enough");

            var hash = report.Hash();
            var signatureError = CheckSignatures(report, hash, vfxHeight, db);
            if (signatureError != null) return BtcReportOutcome.Fail(signatureError);

            if (BtcAttestStore.HeaderAt(to, db) == null) return BtcReportOutcome.Fail($"the header at {to} is not attested");
            var rules = BtcChainRules.Current;
            var accepted = new Dictionary<long, BtcHeader>();
            BtcHeader? Lookup(long h) => h > to ? (accepted.TryGetValue(h, out var a) ? a : null) : BtcAttestStore.HeaderAt(h, db);
            var newHeaders = new List<(long, BtcHeader)>(report.Headers.Count);
            var height = to;
            foreach (var hex in report.Headers)
            {
                if (!BtcHeader.TryParse(hex, out var header) || header == null || !string.Equals(header.Hex, hex, StringComparison.Ordinal))
                    return BtcReportOutcome.Fail("a header is not 80 bytes of lowercase hex");
                height++;
                var reason = rules.Validate(header, height, Lookup)
                    ?? (vfxHeight >= Globals.BtcHeaderLimitsHeight ? BtcChainRules.LimitsRefusal(header, height, reportTime) : null);
                if (reason != null) return BtcReportOutcome.Fail(reason);
                accepted[height] = header;
                newHeaders.Add((height, header));
            }

            // The same rule as a report's header replacement: from RewindMustDivergeHeight the branch must also leave the
            // stored chain at the rewind point, so stored headers re-carried with one more on top undo nothing.
            var branchRefusal = BtcChainRules.BranchRefusal(to, meta.TipHeight, newHeaders, h => BtcAttestStore.HeaderAt(h, db),
                mustDiverge: vfxHeight >= Globals.RewindMustDivergeHeight);
            if (branchRefusal != null) return BtcReportOutcome.Fail(branchRefusal);

            return new BtcReportOutcome
            {
                ReportHash = hash, NewHeaders = newHeaders, ReplacesFromHeight = to + 1, NewTipHeight = height, NewTipHash = newHeaders[^1].Item2.Hash, IsRewind = true,
            };
        }

        /// <summary>
        /// What one Bitcoin transaction of block <paramref name="block"/> does to vault coins, appended to
        /// <paramref name="effects"/>; returns how many effects it has. The rule is the whole of "what counts":
        /// an input that is a coin this layer holds (and has not seen spent) spends it; an output that pays the deposit
        /// script of a vault watched at this block creates a coin, once. <paramref name="overlay"/> carries the coins
        /// touched earlier in the same report, so a coin created and spent within one block is followed.
        /// The verifier and the scanner that builds reports both call this, so they cannot disagree.
        /// </summary>
        internal static int DeriveEffects(string txid, bool isCoinbase, IReadOnlyList<string> spends, IReadOnlyList<(long Vout, string ScriptHex, long Sats)> outputs,
            long block, string? scopedVault, Dictionary<string, VaultCoinStatus> overlay, List<BtcCoinEffect> effects, LiteDatabase? db, string? txHex = null)
        {
            var before = effects.Count;
            IReadOnlyList<BtcTxOutput>? paid = null; // built once, for the first spend

            foreach (var outpoint in spends)
            {
                var coin = BtcAttestStore.Coin(outpoint, db);
                var status = overlay.TryGetValue(outpoint, out var touched) ? touched : coin?.Status;
                if (status == null || status == VaultCoinStatus.Spent || status == VaultCoinStatus.Orphaned) continue;
                var created = coin == null ? effects.First(e => !e.IsSpend && !e.IsFreeze && e.Outpoint == outpoint) : null;
                var owner = coin?.SmartContractUID ?? created!.SmartContractUID;
                if (scopedVault != null && owner != scopedVault) continue;
                paid ??= outputs.Select(o => new BtcTxOutput { ScriptHex = o.ScriptHex, Sats = o.Sats }).ToList();
                effects.Add(new BtcCoinEffect { IsSpend = true, Outpoint = outpoint, SmartContractUID = owner, Sats = coin?.ValueSats ?? created!.Sats, Txid = txid, BitcoinHeight = block, TxHex = txHex, Outputs = paid });
                overlay[outpoint] = VaultCoinStatus.Spent;
            }

            foreach (var (vout, scriptHex, sats) in outputs)
            {
                if (sats <= 0) continue;
                var row = BtcAttestStore.ScriptRow(scriptHex, db);
                if (row == null || row.WatchFromBitcoinHeight > block) continue;
                if (scopedVault != null && row.SmartContractUID != scopedVault) continue;
                var outpoint = BtcAttestStore.OutpointKey(txid, vout);
                // Already known: one coin, once. (A coin a rewind orphaned is not known: its transaction confirming again creates it again.)
                if (overlay.ContainsKey(outpoint) || BtcAttestStore.Coin(outpoint, db) is { Status: not VaultCoinStatus.Orphaned }) continue;
                effects.Add(new BtcCoinEffect { Outpoint = outpoint, SmartContractUID = row.SmartContractUID, Sats = sats, Txid = txid, BitcoinHeight = block, IsCoinbase = isCoinbase, ScriptHex = row.ScriptHex, DepositKey = row });
                overlay[outpoint] = VaultCoinStatus.Unspent;
            }

            return effects.Count - before;
        }

        /// <summary>
        /// A spend-only event (#171): the transaction's id at a proven non-coinbase position of the block, and the vault
        /// coins it spends, each a recorded coin that is unspent or pinned (of the scoped vault, for a backfill), listed
        /// once, in ordinal order. Null when it holds.
        /// </summary>
        private static string? VerifySpendOnly(BtcReportEvent ev, BtcHeader header, int depth, long block, string? scopedVault,
            Dictionary<string, VaultCoinStatus> overlay, List<BtcCoinEffect> effects, LiteDatabase db, long vfxHeight)
        {
            if (ev.Txid == null || ev.Spends == null || ev.Spends.Count == 0) return "it names its txid and the vault coins it spends";
            if (ev.Spends.Count > BtcAttestRules.MaxSpendsPerEvent) return $"it names at most {BtcAttestRules.MaxSpendsPerEvent} coins";
            var inclusion = BtcTxInclusion.VerifyTxid(header, ev.Txid, ev.Position, ev.Branch, depth, vfxHeight >= Globals.BtcEventProofHeight);
            if (inclusion != null) return inclusion;
            for (var i = 0; i < ev.Spends.Count; i++)
            {
                if (!IsOutpointKey(ev.Spends[i])) return $"{ev.Spends[i]} is not an outpoint (lowercase txid:vout)";
                if (i > 0 && string.CompareOrdinal(ev.Spends[i - 1], ev.Spends[i]) >= 0) return "the coins are listed once each, in ordinal order";
            }
            var added = DeriveFreezes(ev.Txid, ev.Spends, block, scopedVault, overlay, effects, db, int.MaxValue, RecreatedCoinIsOfThisBlock(vfxHeight));
            return added == ev.Spends.Count ? null
                : $"it names a coin that is not a recorded unspent or pinned coin{(scopedVault != null ? " of " + scopedVault : "")}";
        }

        /// <summary>Whether a block at <paramref name="vfxHeight"/> takes a coin made again by its report as of the report's block (<see cref="Globals.FreezeRecreatedCoinHeight"/>).</summary>
        internal static bool RecreatedCoinIsOfThisBlock(long vfxHeight) => vfxHeight >= Globals.FreezeRecreatedCoinHeight;

        /// <summary>
        /// The coins of <paramref name="spends"/> that are recorded (or created earlier in this report) and unspent or
        /// pinned, as freeze effects, in the order given, at most <paramref name="max"/>; returns how many. The verifier and
        /// the scanner both call this, so they cannot disagree.
        /// </summary>
        internal static int DeriveFreezes(string txid, IReadOnlyList<string> spends, long block, string? scopedVault,
            Dictionary<string, VaultCoinStatus> overlay, List<BtcCoinEffect> effects, LiteDatabase? db, int max, bool recreatedIsOfThisBlock = false)
        {
            var before = effects.Count;
            foreach (var outpoint in spends)
            {
                if (effects.Count - before >= max) break;
                var coin = BtcAttestStore.Coin(outpoint, db);
                var status = overlay.TryGetValue(outpoint, out var touched) ? touched : coin?.Status;
                if (status != VaultCoinStatus.Unspent && status != VaultCoinStatus.Pinned) continue; // unknown, spent, orphaned or frozen already
                // A transaction cannot spend a coin made after its block (#293). A coin whose stored row is orphaned gets here
                // only because this report made it again: its stored height is the block of the branch a rewind dropped, and
                // the coin is of this block (from FreezeRecreatedCoinHeight; before it, the old height skipped the freeze).
                if (coin != null && !(recreatedIsOfThisBlock && coin.Status == VaultCoinStatus.Orphaned) && coin.CreatedInHeight > block) continue;
                var created = coin == null ? effects.First(e => !e.IsSpend && !e.IsFreeze && e.Outpoint == outpoint) : null;
                var owner = coin?.SmartContractUID ?? created!.SmartContractUID;
                if (scopedVault != null && owner != scopedVault) continue;
                effects.Add(new BtcCoinEffect { IsFreeze = true, Outpoint = outpoint, SmartContractUID = owner, Sats = coin?.ValueSats ?? created!.Sats, Txid = txid, BitcoinHeight = block });
                overlay[outpoint] = VaultCoinStatus.Frozen;
            }
            return effects.Count - before;
        }

        /// <summary>Whether every sibling of the coinbase's and each event's Merkle proof is 64 lowercase hex characters.</summary>
        internal static bool ProofsSpelledOnce(BtcReport report) =>
            (report.CoinbaseBranch ?? new List<string>()).All(IsLowerHex64)
            && report.Events.All(ev => (ev?.Branch ?? new List<string>()).All(IsLowerHex64));

        internal static bool IsLowerHex64(string? s) => s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        /// <summary>"txid:vout" as the store writes it: a lowercase txid and the output's index in plain digits.</summary>
        private static bool IsOutpointKey(string? o) =>
            o != null && o.Length >= 66 && o.Length <= 75 && o[64] == ':' && IsLowerHex64(o[..64]) && (o.Length == 66 || o[65] != '0')
            && uint.TryParse(o.AsSpan(65), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);

        /// <summary>
        /// The signatures: distinct members of the stored signer set of the report's epoch (the current epoch or the one
        /// before it), every one valid over the report hash, and at least two thirds of the set. From SlashBurnHeight a member
        /// slashed by a block below <paramref name="vfxHeight"/> (as of the block's parent) counts for nothing, while the two
        /// thirds stay those of the whole stored set: a slash never lowers the count a report needs.
        /// </summary>
        public static string? CheckSignatures(BtcReport report, string reportHash, long vfxHeight, LiteDatabase? db = null)
        {
            var current = BtcAttestRules.EpochOf(vfxHeight);
            if (report.SignerEpoch != current && report.SignerEpoch != current - 1)
                return $"the report is signed under epoch {report.SignerEpoch}; the current epoch is {current}";
            var set = BtcAttestStore.SignerSet(report.SignerEpoch, db);
            if (set == null || set.Addresses.Count < BtcAttestRules.MinSigners)
                return $"epoch {report.SignerEpoch} has no signer set of at least {BtcAttestRules.MinSigners} validators";

            var signatures = report.Signatures ?? new List<BtcReportSignature>();
            if (signatures.Count > set.Addresses.Count) return "more signatures than signers";
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var message = BtcReport.SigningMessage(reportHash);
            foreach (var s in signatures)
            {
                if (s == null || string.IsNullOrEmpty(s.ValidatorAddress) || string.IsNullOrEmpty(s.Signature)) return "a signature is empty";
                if (!members.Contains(s.ValidatorAddress)) return $"{s.ValidatorAddress} is not a signer in epoch {report.SignerEpoch}";
                if (!seen.Add(s.ValidatorAddress)) return $"{s.ValidatorAddress} signed twice";
            }
            var required = BtcAttestRules.RequiredSignatures(set.Addresses.Count);
            var slashed = VerifiedXCore.Services.ValidatorBond.SlashedAmong(seen, vfxHeight, db);
            var counted = seen.Count - slashed.Count;
            // Too few signers count whatever their signatures say: refused before any of them is checked.
            if (counted < required)
                return slashed.Count == 0
                    ? $"{seen.Count} signature(s); {required} of {set.Addresses.Count} are required"
                    : $"{counted} signature(s) count, and {slashed.Count} more from slashed signers count for nothing; {required} of {set.Addresses.Count} are required";
            foreach (var s in signatures)
                if (!SignatureHolds(s.ValidatorAddress, message, s.Signature)) return $"the signature of {s.ValidatorAddress} is not valid";
            return null;
        }

        /// <summary>
        /// The signatures of a stalled report (BtcReportOutage): distinct members of the stored signer set of the report's epoch
        /// (the current epoch or the one before it), every one valid over the report hash, at least one, and fewer than the
        /// two thirds a report needs (a report with them is mined as a report). A slashed member's signature counts for nothing.
        /// </summary>
        public static string? CheckStalledSignatures(BtcReport report, string reportHash, long vfxHeight, LiteDatabase? db = null)
        {
            var current = BtcAttestRules.EpochOf(vfxHeight);
            if (report.SignerEpoch != current && report.SignerEpoch != current - 1)
                return $"the report is signed under epoch {report.SignerEpoch}; the current epoch is {current}";
            var set = BtcAttestStore.SignerSet(report.SignerEpoch, db);
            if (set == null || set.Addresses.Count < BtcAttestRules.MinSigners)
                return $"epoch {report.SignerEpoch} has no signer set of at least {BtcAttestRules.MinSigners} validators";
            var signatures = report.Signatures ?? new List<BtcReportSignature>();
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in signatures)
            {
                if (s == null || string.IsNullOrEmpty(s.ValidatorAddress) || string.IsNullOrEmpty(s.Signature)) return "a signature is empty";
                if (!members.Contains(s.ValidatorAddress)) return $"{s.ValidatorAddress} is not a signer in epoch {report.SignerEpoch}";
                if (!seen.Add(s.ValidatorAddress)) return $"{s.ValidatorAddress} signed twice";
                var halves = s.Signature.Split('.', 2);
                if (halves.Length != 2 || !VerifiedXCore.Services.SignatureSpelling.IsCanonical(halves[0], halves[1])) return "a signature is not in its one spelling";
            }
            seen.ExceptWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(seen, vfxHeight, db));
            if (seen.Count == 0) return "a stalled report carries at least one signature that counts";
            if (seen.Count >= BtcAttestRules.RequiredSignatures(set.Addresses.Count))
                return "it carries the quorum: it is mined as a report";
            var message = BtcReport.SigningMessage(reportHash);
            foreach (var s in signatures)
                if (!SignatureHolds(s.ValidatorAddress, message, s.Signature)) return $"the signature of {s.ValidatorAddress} is not valid";
            return null;
        }

        /// <summary>
        /// Signatures found valid over a report or a payment booking's attestation, by message, signer and signature, so
        /// that each is checked once however many transactions carry it: these transactions have no sender and pay no fee,
        /// and anyone can wrap a public one (or the signatures of one still short of its quorum) in new transactions. A check under way is shared by every copy
        /// that asks for the same signature meanwhile. Only signatures in their one spelling are kept: their verdict does
        /// not depend on the height they are judged at. One found not valid is not kept.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<bool>> CheckedSignatures = new(StringComparer.Ordinal);
        internal const int MaxCheckedSignatures = 32_768;

        internal static bool SignatureHolds(string address, string message, string signature)
        {
            if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(signature))
                return SignatureService.VerifySignature(address, message, signature);
            var halves = signature.Split('.', 2);
            if (halves.Length != 2 || !VerifiedXCore.Services.SignatureSpelling.IsCanonical(halves[0], halves[1]))
                return SignatureService.VerifySignature(address, message, signature);
            var key = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{message}|{address}|{signature}")));
            if (CheckedSignatures.Count >= MaxCheckedSignatures) CheckedSignatures.Clear();
            var check = CheckedSignatures.GetOrAdd(key, _ => new Lazy<bool>(() => SignatureService.VerifySignature(address, message, signature), LazyThreadSafetyMode.ExecutionAndPublication));
            var valid = check.Value;
            if (!valid) CheckedSignatures.TryRemove(new KeyValuePair<string, Lazy<bool>>(key, check));
            return valid;
        }
    }
}
