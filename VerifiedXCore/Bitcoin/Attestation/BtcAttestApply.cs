using LiteDB;
using NBitcoin;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The sender-less transaction types of the attestation layer. (<see cref="TransactionType.VBTC_V2_COIN_PIN"/> is
    /// not one: a fee bump is an ordinary transaction signed by the withdrawal's requester.)
    /// </summary>
    public static class BtcAttestTx
    {
        public static bool IsAttestationType(TransactionType type) =>
            type == TransactionType.VBTC_V2_BTC_REPORT || type == TransactionType.VBTC_V2_BTC_REORG || type == TransactionType.VBTC_V2_VAULT_REKEY
            || type == TransactionType.VBTC_V2_PAYMENT_BOOKED || type == TransactionType.VBTC_V2_BURN_ATTESTATION
            || type == TransactionType.FINALITY_VOTES || type == TransactionType.VBTC_V2_BTC_STALLED_REPORT
            || type == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL;
    }

    /// <summary>
    /// Every write to the attestation state. All of it runs inside block application (StateData.UpdateTreis), so a state
    /// replay, a snapshot restore and a live node produce the same tables, and every write carries the block's stamp.
    /// docs/PLAN-vBTC-Bitcoin-Attestation.md, sections 3.5, 4 and 8.
    /// </summary>
    public static class BtcAttestApply
    {
        /// <summary>
        /// Runs before a block's transactions. At the recording height it sets up the Bitcoin view from the checkpoint;
        /// at the first block of every epoch it stores the signer set.
        /// </summary>
        public static void OnBlockStart(long vfxHeight, LiteDatabase? db = null, long blockTimestamp = 0)
        {
            if (!BtcAttestRules.Recording(vfxHeight)) return;
            GiveBackLocks.Forget(); // kept for one block
            try
            {
                if (BtcAttestStore.GetMeta(db) == null)
                    Initialize(vfxHeight, db);
                VaultFigures.OnBlockStart(vfxHeight, db); // first: every write after it moves the totals
                if (BtcAttestRules.IsEpochStart(vfxHeight))
                    StoreSignerSet(vfxHeight, db);
                // Which vault keys have too few holders left (plan 8.8). Every 100 blocks: an exit takes effect in less than
                // an epoch, and a key must be found due while its old holders can still sign.
                // And at RekeyDueTimeBackfillHeight itself, so a key already due has its time from that very block.
                // From KeyClassRecordedHeight a bounded part of the keys in each block of a count, the count begun in such a block.
                if (vfxHeight >= Globals.KeyClassRecordedHeight)
                    BtcVaultKeys.CountHealthSlice(vfxHeight, db, blockTimestamp);
                else if (BtcVaultKeys.IsHealthCheckBlock(vfxHeight))
                    BtcVaultKeys.CheckHealth(vfxHeight, db, blockTimestamp);
                if (vfxHeight == Globals.BridgeVoidKeepsLocksHeight)
                    VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.GiveBackVoidBlacklisted(); // locks blacklisted by voids before it
                BtcWithdrawals.OnBlockStart(vfxHeight, db); // requests never pinned and past their window: closed, refunded
            }
            catch (Exception ex)
            {
                // Logged here and passed on: the caller counts the block's state as incompletely applied on this node.
                ErrorLogUtility.LogError($"Bitcoin attestation block-start step failed at {vfxHeight}: {ex}", "BtcAttestApply.OnBlockStart()");
                throw;
            }
        }

        /// <summary>
        /// The starting point of the Bitcoin view: the twelve checkpoint headers. Normally at the recording height itself;
        /// a state that somehow reached a later block without it (the row is missing) is set up at that block, and the
        /// headers are the same either way because they come from the release's own settings.
        /// </summary>
        private static void Initialize(long vfxHeight, LiteDatabase? db)
        {
            var checkpoint = BtcCheckpoint.Configured(out var reason);
            if (checkpoint == null)
            {
                ErrorLogUtility.LogError($"Bitcoin attestation cannot start at block {vfxHeight}: {reason}. No Bitcoin report can be accepted until the checkpoint settings are valid.", "BtcAttestApply.Initialize()");
                return;
            }
            for (var i = 0; i < BtcCheckpoint.HeaderCount; i++)
            {
                var height = checkpoint.Height - (BtcCheckpoint.HeaderCount - 1) + i;
                BtcAttestStore.SaveHeader(height, checkpoint.Headers[i], Globals.BitcoinAttestationRecordHeight, db);
            }
            BtcAttestStore.SaveMeta(new AttestationMetaRow
            {
                CheckpointHeight = checkpoint.Height, TipHeight = checkpoint.Height, TipHash = checkpoint.Tip.Hash,
                EventsThroughHeight = checkpoint.Height,
            }, db);
            LogUtility.Log($"Bitcoin attestation started at block {vfxHeight}: checkpoint {checkpoint.Height} {checkpoint.Tip.Hash}.", "BtcAttestApply.Initialize()");
        }

        /// <summary>
        /// The validators whose signatures count for this epoch: active at the previous block, and holding the validator
        /// stake in state right now. Registration checks the stake only at the moment of its own transaction, so the
        /// stake is checked again here, at one instant for everyone: one stake backs one signer. From the bond height
        /// that stake is locked (ValidatorBond) and must have been locked for two days before its validator is counted
        /// (<see cref="VerifiedXCore.Services.ValidatorBond.SignerEligible"/>).
        /// </summary>
        private static void StoreSignerSet(long vfxHeight, LiteDatabase? db)
        {
            // The registry reads committed blocks only; the balance is the state after the previous block (this runs
            // before the block's own transactions). Both are the same on every node, live or replaying.
            // From SeatRolesHeight the signers are the seats in force at this block (ValidatorSeats): bonded, aged 30 days,
            // public, and not decided by whose heartbeats were mined. S3C validators are never seats.
            // An epoch that starts at the seats' first change point is drawn before the seats' own step of that block stores the
            // first set (StateData.UpdateTreis), so no set is in force yet: from Globals.TrustModelRepairHeight the seats sign
            // only once a set is in force, and until then the epoch is drawn by the rule before the seats, not left with none.
            var bySeats = vfxHeight >= Globals.SeatRolesHeight
                && (vfxHeight < Globals.TrustModelRepairHeight || VerifiedXCore.Services.ValidatorSeats.SetInForceAt(vfxHeight, db) != null);
            var addresses = bySeats
                ? (VerifiedXCore.Services.ValidatorSeats.SetInForceAt(vfxHeight, db)?.Members ?? new List<string>()).ToList()
                : VerifiedXCore.Services.ValidatorBond.SignerEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(vfxHeight - 1), vfxHeight, db)
                    .Select(v => v.ValidatorAddress)
                    .Where(a => !string.IsNullOrEmpty(a))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            // From SlashBurnHeight an address slashed by a block below this one signs for no epoch: a seat is ejected from P only
            // at its next change point, and until then it is left out here. Read from the bond rows as the block starts, which
            // validation, a rebuild and a restore all carry.
            var slashed = VerifiedXCore.Services.ValidatorBond.SlashedAmong(addresses, vfxHeight, db);
            if (slashed.Count > 0) addresses = addresses.Where(a => !slashed.Contains(a)).ToList();
            // From SignerEndorsementHeight members that did not take part sit out (BtcSignerAttendance): judged before the
            // seats are drawn, so a validator that signs keeps its chance of a seat. Not from SeatRolesHeight: a report then
            // needs two thirds of P itself (a silent seat is suspended by the seats' own rule), and a bench of up to a third
            // would let 4/9 of P pass one. Above BtcAttestRules.MaxSignerSet seats the set is a VRF draw from P, as below.
            List<string>? benched = null;
            if (vfxHeight >= Globals.SignerEndorsementHeight && !bySeats)
            {
                benched = BtcSignerAttendance.Bench(BtcAttestRules.EpochOf(vfxHeight), addresses, db);
                addresses = addresses.Except(benched, StringComparer.Ordinal).ToList();
            }
            if (vfxHeight >= Globals.SignerSetCapHeight && addresses.Count > BtcAttestRules.MaxSignerSet)
                addresses = DrawSeats(addresses, BtcAttestRules.MaxSignerSet, SeatSeed(vfxHeight));
            BtcAttestStore.SaveSignerSet(new AttestationSignerSetRow { Epoch = BtcAttestRules.EpochOf(vfxHeight), AtVfxHeight = vfxHeight, Addresses = addresses, Benched = benched }, db);
        }

        /// <summary>
        /// What an epoch's seats are drawn by when more validators are eligible than the set holds: the chain's VRF mix as
        /// the block before the epoch left it (a producer can withhold its block but not choose that value), or the block's
        /// hash where the chain has no mix. Not known until that block, two days after every eligible stake was locked, so
        /// keys made to score well in an epoch cannot be funded and aged for it in time.
        /// </summary>
        internal static string SeatSeed(long vfxHeight)
        {
            var before = BlockchainData.GetBlockByHeight(vfxHeight - 1);
            return before?.VrfMix ?? before?.Hash ?? "";
        }

        /// <summary>
        /// <paramref name="seats"/> of <paramref name="eligible"/>, each ranked by SHA-256 of the seed and its address, the
        /// lowest taken; returned in address order. The same on every node; every eligible validator has the same chance.
        /// </summary>
        internal static List<string> DrawSeats(IReadOnlyCollection<string> eligible, int seats, string seed) =>
            eligible
                .OrderBy(a => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed + "|" + a))), StringComparer.Ordinal)
                .ThenBy(a => a, StringComparer.Ordinal)
                .Take(seats)
                .OrderBy(a => a, StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// Registers a newly created vault's deposit script so its Bitcoin is watched. Called when a contract creation
        /// is applied at or after the recording height. A vault created before then has no row and is a legacy vault.
        /// A script that already belongs to another vault is not registered again: a contract that copies a vault's
        /// deposit address gets no coins.
        /// </summary>
        public static void RegisterVaultIfAny(string? scUID, long vfxHeight, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID) || !BtcAttestRules.Recording(vfxHeight)) return;
            try
            {
                var vault = VBTCChainView.GetVaultAsWritten(scUID); // the key's row holds what the code names, not what a node keeps of it
                if (vault == null) return;
                var address = vault.Feature.DepositAddress;
                if (string.IsNullOrWhiteSpace(address)) return;

                string scriptHex;
                try { scriptHex = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(address.Trim(), FrostDkgAttestation.ConsensusNetwork).ScriptPubKey.ToHex().ToLowerInvariant(); }
                catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) // passed on below: the vault would go unwatched here
                {
                    ErrorLogUtility.LogError($"Vault {scUID} carries a deposit address that is not valid on this network ({address}); it is not watched.", "BtcAttestApply.RegisterVaultIfAny()");
                    return;
                }

                if (BtcAttestStore.ScriptRowForVault(scUID, db) != null) return;
                var taken = BtcAttestStore.ScriptRow(scriptHex, db);
                if (taken != null)
                {
                    ErrorLogUtility.LogError($"Vault {scUID} carries the deposit address of vault {taken.SmartContractUID}; it is not watched and holds no coins.", "BtcAttestApply.RegisterVaultIfAny()");
                    return;
                }

                var meta = BtcAttestStore.GetMeta(db);
                var watchFrom = meta == null ? 0 : Math.Max(meta.CheckpointHeight + 1, meta.EventsThroughHeight - BtcAttestRules.WatchBackBlocks + 1);
                // The key as its ceremony made it: who holds it and how many of them sign together.
                var holders = (vault.Feature.ValidatorAddressesSnapshot ?? new List<string>())
                    .Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    ScriptHex = scriptHex, SmartContractUID = scUID, DepositAddress = address.Trim(),
                    CreatedAtVfxHeight = vfxHeight, WatchFromBitcoinHeight = watchFrom,
                    Generation = 0, KeyUID = scUID, Holders = holders, GroupKeyHex = vault.Feature.FrostGroupPublicKey,
                    // The threshold the ceremony made the key with, as its participants attested it. (The contract's own
                    // RequiredThreshold is written as 51 by every creation route whatever the ceremony used.)
                    MinSigners = FrostDkgAttestation.ParseProof(vault.Feature.DKGProof)?.Threshold is > 0 and var attested
                        ? attested : FrostDkgAttestation.ThresholdFor(holders.Count, vault.Feature.RequiredThreshold),
                    // Its class, kept from the height for the keys' health count (it reads the vault for a row without it).
                    S3C = vfxHeight >= Globals.KeyClassRecordedHeight ? vault.Feature.IsS3C : null,
                }, db);
            }
            catch (Exception ex)
            {
                // Passed on: a vault this node failed to register would be one it does not watch while every other
                // node does. The creation then counts as not applied here and the node is flagged.
                ErrorLogUtility.LogError($"Registering vault {scUID} for Bitcoin attestation failed: {ex}", "BtcAttestApply.RegisterVaultIfAny()");
                throw;
            }
        }

        /// <summary>
        /// Applies a mined Bitcoin report. The report is verified again here against the state it lands on (the same
        /// function admission and block validation used), and nothing is written unless it is valid. Returns the
        /// outcome so the withdrawal layer can react to the coins spent.
        /// </summary>
        public static BtcReportOutcome ApplyReport(VerifiedXCore.Models.Transaction tx, long vfxHeight, LiteDatabase? db = null)
        {
            if (!BtcReport.TryParse(tx?.Data, out var report, out var parseReason) || report == null)
                return BtcReportOutcome.Fail(parseReason ?? "the Bitcoin report does not parse");
            var outcome = BtcReportVerifier.Verify(report, vfxHeight, tx!.Timestamp, db);
            if (!outcome.Ok)
            {
                ErrorLogUtility.LogError($"Bitcoin report {tx!.Hash} at block {vfxHeight} was not applied: {outcome.Error}", "BtcAttestApply.ApplyReport()");
                return outcome;
            }

            var meta = BtcAttestStore.GetMeta(db)!;

            foreach (var (height, header) in outcome.NewHeaders)
                BtcAttestStore.SaveHeader(height, header, vfxHeight, db);
            if (outcome.ReplacesFromHeight > 0)
            {
                // A replacing branch may be shorter in blocks while heavier in work: retire what it does not overwrite.
                var headers = (db ?? BtcAttestStore.Db).GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers);
                for (var h = outcome.NewTipHeight + 1; h <= meta.TipHeight; h++)
                {
                    var stale = headers.FindById(h);
                    if (stale == null || !stale.Active) continue;
                    stale.Active = false;
                    stale.LastModifiedHeight = StateWriteContext.WriteHeight;
                    headers.Update(stale);
                }
            }

            // From Globals.DepthAtCreditHeight each new coin's depth is fixed from its block's credits as this whole report
            // leaves them (read before any coin of it is written), so outputs of one block written one by one all wait alike.
            Func<long, int>? depthOf = null;
            var shallow = new HashSet<string>(StringComparer.Ordinal);
            var vaultMade = VaultMadeOutputs(outcome.Effects, vfxHeight);
            if (vfxHeight >= Globals.DepthAtCreditHeight)
            {
                var pending = new Dictionary<long, long>();
                foreach (var e in outcome.Effects.Where(e => !e.IsSpend && !e.IsFreeze && !vaultMade(e)))
                    pending[e.BitcoinHeight] = (pending.TryGetValue(e.BitcoinHeight, out var p) ? p : 0) + e.Sats;
                var credits = new Dictionary<long, long>();
                long CreditOf(long h) => credits.TryGetValue(h, out var c) ? c
                    : credits[h] = BtcDepositMaturity.BlockCreditSats(h, db) + (pending.TryGetValue(h, out var more) ? more : 0);
                var depths = new Dictionary<long, int>();
                // From VaultAccountingV3Height a backfill (a report for some vaults, not the forward scan) credits a block after
                // later blocks were fixed without its credit, and the depth at credit looks back only: its coins in a block
                // whose credits ask more than the usual depth wait the most, so registering vaults in any order never
                // shortens a wait below what the forward scan alone would fix.
                var backfillWaitsLongest = report.Scope != BtcReport.ScopeAll && vfxHeight >= Globals.VaultAccountingV3Height;
                depthOf = h => depths.TryGetValue(h, out var d) ? d : depths[h] =
                    backfillWaitsLongest && BtcDepositMaturity.ForCredit(CreditOf(h)) > BtcAttestRules.Depth ? BtcDepositMaturity.MostRequired
                    : BtcDepositMaturity.DepthAtCredit(h, CreditOf);
                foreach (var h in pending.Keys.ToList()) depthOf(h);                       // every credit read before any write
                // From ReportV3RemainderRulesHeight each Bitcoin block has a shallow budget of the usual tier (10 BTC): its new
                // coins, smallest first, take the usual depth while what they hold stays within it, whatever else the block
                // credited, so one large deposit no longer holds up the ordinary ones beside it. No more than the usual tier of a
                // block is ever spendable at the usual depth, as for an ordinary block, so splitting a deposit gains nothing.
                if (vfxHeight >= Globals.ReportV3RemainderRulesHeight)
                    foreach (var block in outcome.Effects.Where(e => !e.IsSpend && !e.IsFreeze && !e.IsCoinbase && !vaultMade(e))
                                 .GroupBy(e => e.BitcoinHeight))
                    {
                        if (VaultFigures.ShallowSats(block.Key, db) is not long used) break; // the totals are not built: none
                        var room = BtcDepositMaturity.UsualTierSats - used;
                        foreach (var e in block.GroupBy(e => e.Outpoint, StringComparer.Ordinal).Select(g => g.First())
                                     .OrderBy(e => e.Sats).ThenBy(e => e.Outpoint, StringComparer.Ordinal))
                        {
                            if (e.Sats > room) break;                                       // smallest first: no larger one fits
                            room -= e.Sats;
                            shallow.Add(e.Outpoint);
                        }
                    }
                // A block too large for one report comes in parts, each with its own credits: a later part of the forward scan
                // raises what the block's earlier parts fixed. None of the block's coins is spendable before its last part
                // moves the events-through height past it, so this makes no spendable coin young. A backfill never does it.
                if (report.Scope == BtcReport.ScopeAll)
                    foreach (var h in pending.Keys.OrderBy(h => h).ToList())
                    {
                        var depth = depthOf(h);
                        foreach (var earlier in BtcAttestStore.CoinsCreatedIn(h, db)
                                     .Where(c => !c.VaultMade && !c.IsCoinbase && c.ShallowBudget != true && c.RequiredDepthAtCredit > 0 && c.RequiredDepthAtCredit < depth)
                                     .OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList())
                        {
                            var raised = Clone(earlier);
                            raised.RequiredDepthAtCredit = depth;
                            BtcAttestStore.SaveCoin(raised, earlier, db);
                        }
                    }
            }

            // Coins confirmed again in another block: the row of a withdrawal fixed on many of them is read once, and their new heights
            // are written on it once, after the last of them.
            using var rowReads = BtcWithdrawals.RowReadsOnce(db);
            // Group the spends once, but look up their backing only at the first output.
            // An earlier transaction in this report can have created one of the inputs.
            ILookup<(string Txid, string Vault), BtcCoinEffect>? inputs = null;
            var fromBacking = new Dictionary<(string Txid, string Vault), bool>();
            bool MadeFromBacking(BtcCoinEffect output)
            {
                var key = (output.Txid, output.SmartContractUID);
                if (!fromBacking.TryGetValue(key, out var backed))
                {
                    inputs ??= outcome.Effects.Where(e => e.IsSpend).ToLookup(e => (e.Txid, e.SmartContractUID));
                    backed = inputs[key].All(e => BtcAttestStore.Coin(e.Outpoint, db)?.BacksNothing != true);
                    fromBacking.Add(key, backed);
                }
                CheckBackingForTests?.Invoke(backed, outcome.Effects
                    .Where(e => e.IsSpend && e.Txid == output.Txid && e.SmartContractUID == output.SmartContractUID)
                    .All(e => BtcAttestStore.Coin(e.Outpoint, db)?.BacksNothing != true));
                return backed;
            }

            var newHeights = new List<VaultCoinRow>();
            using var together = new BtcAttestStore.CoinsTogether(db); // a report can write the coins of thousands of vaults
            foreach (var effect in outcome.Effects)
            {
                together.Next();
                var existing = BtcAttestStore.Coin(effect.Outpoint, db);
                if (effect.IsFreeze)
                {
                    if (existing == null) continue; // a coin is created before anything can freeze it
                    var frozen = Clone(existing);
                    frozen.Status = VaultCoinStatus.Frozen;
                    frozen.SpentByTxid = effect.Txid;
                    frozen.SpentInHeight = effect.BitcoinHeight;
                    BtcAttestStore.SaveCoin(frozen, existing, db); // no longer held: the backing drops by its value; its holders are kept
                    ErrorLogUtility.LogError($"Coin {effect.Outpoint} of vault {effect.SmartContractUID} ({effect.Sats} sats) frozen: spent by {effect.Txid} at Bitcoin {effect.BitcoinHeight}, a transaction too large to prove.",
                        "BtcAttestApply.ApplyReport()");
                    continue;
                }
                if (effect.IsSpend)
                {
                    if (existing == null) continue; // created and spent inside this report: written by the create below, then here
                    var spent = Clone(existing);
                    spent.Status = VaultCoinStatus.Spent;
                    spent.SpentByTxid = effect.Txid;
                    spent.SpentInHeight = effect.BitcoinHeight;
                    BtcAttestStore.SaveCoin(spent, existing, db);
                }
                else
                {
                    // A coin a rewind orphaned, confirmed again: held again for the withdrawal whose pinned transaction
                    // spends it, if that withdrawal is still to be paid.
                    var created = new VaultCoinRow
                    {
                        Outpoint = effect.Outpoint, SmartContractUID = effect.SmartContractUID, ValueSats = effect.Sats,
                        PinnedToRef = existing?.PinnedToRef, AlsoPinnedTo = existing?.AlsoPinnedTo?.ToList(),
                        CreatedInHeight = effect.BitcoinHeight, IsCoinbase = effect.IsCoinbase, ScriptHex = effect.ScriptHex,
                        CreditedAtVfxHeight = vfxHeight >= Globals.DepositMaturityHeight ? vfxHeight : 0,
                        VaultMade = vaultMade(effect),
                    };
                    if (depthOf != null)
                        created.RequiredDepthAtCredit = created.IsCoinbase ? Math.Max(BtcAttestRules.Depth, BtcAttestRules.CoinbaseMaturity)
                            : created.VaultMade ? BtcAttestRules.Depth : depthOf(effect.BitcoinHeight);
                    if (!created.IsCoinbase && !created.VaultMade && shallow.Remove(effect.Outpoint))
                    {
                        created.ShallowBudget = true;                                       // its share is taken as it is saved (VaultFigures.OnCoinSaved)
                        created.RequiredDepthAtCredit = BtcAttestRules.Depth;
                    }
                    created.BacksNothing = vfxHeight >= Globals.CoinBacksHeight
                        && !BtcVaultKeys.Backs(created, BtcAttestStore.ScriptRowOfCoin(created, db), created.VaultMade && MadeFromBacking(effect), vfxHeight);
                    created.Status = BtcWithdrawals.SetHolders(created, db) ? VaultCoinStatus.Pinned : VaultCoinStatus.Unspent;
                    BtcAttestStore.SaveCoin(created, existing, db, newHeights, effect.DepositKey);
                }
            }
            together.Done();
            BtcAttestStore.NoteCoinHeights(newHeights, db);

            meta.TipHeight = outcome.NewTipHeight;
            meta.TipHash = outcome.NewTipHash;
            if (outcome.QuietThroughHeight > 0)
                meta.EventsThroughHeight = outcome.QuietThroughHeight;
            if (report.BlockHeight != 0 && report.Scope == BtcReport.ScopeAll)
            {
                if (outcome.AdvancesEventsThrough)
                {
                    meta.EventsThroughHeight = report.BlockHeight;
                    meta.PendingPartBlockHeight = 0;
                    meta.PendingNextPart = 0;
                    meta.PendingLastPosition = 0;
                }
                else
                {
                    meta.PendingPartBlockHeight = report.BlockHeight;
                    meta.PendingNextPart = report.Part + 1;
                    meta.PendingLastPosition = outcome.LastPosition;
                }
            }
            BtcAttestStore.SaveMeta(meta, db);
            BtcReportOutage.OnReportMined(vfxHeight, db); // a report reached its quorum: the stalled ones say nothing any more
            // The coins have moved: settle what Bitcoin now shows, void what can no longer confirm, pin what was waiting.
            BtcSignerAttendance.OnMined(report, outcome.ReportHash!, vfxHeight, db);
            BtcWithdrawals.OnCoinsChanged(outcome.Effects, tx!, vfxHeight, db);
            return outcome;
        }

        /// <summary>
        /// Applies a mined rewind (transaction type VBTC_V2_BTC_REORG). Verified again here against the state it lands
        /// on. Everything the events of the replaced blocks did is taken back, the headers above the shared height are
        /// replaced, and the events-through height returns to the shared height: the new branch's blocks are then
        /// reported like any others.
        /// </summary>
        public static BtcReportOutcome ApplyRewind(VerifiedXCore.Models.Transaction tx, long vfxHeight, LiteDatabase? db = null)
        {
            if (!BtcReport.TryParse(tx?.Data, out var report, out var parseReason) || report == null)
                return BtcReportOutcome.Fail(parseReason ?? "the Bitcoin rewind does not parse");
            var outcome = BtcReportVerifier.VerifyRewind(report, vfxHeight, tx!.Timestamp, db);
            if (!outcome.Ok)
            {
                ErrorLogUtility.LogError($"Bitcoin rewind {tx!.Hash} at block {vfxHeight} was not applied: {outcome.Error}", "BtcAttestApply.ApplyRewind()");
                return outcome;
            }

            var meta = BtcAttestStore.GetMeta(db)!;
            var to = outcome.ReplacesFromHeight - 1;
            var before = (meta.TipHeight, meta.EventsThroughHeight);

            // The events first, while the state still shows what they did.
            BtcWithdrawals.OnRewind(to, tx!, vfxHeight, db);
            BtcSignerAttendance.OnMined(report, outcome.ReportHash!, vfxHeight, db);

            foreach (var (height, header) in outcome.NewHeaders)
                BtcAttestStore.SaveHeader(height, header, vfxHeight, db);
            var headers = (db ?? BtcAttestStore.Db).GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers);
            for (var h = outcome.NewTipHeight + 1; h <= meta.TipHeight; h++)
            {
                var stale = headers.FindById(h);
                if (stale == null || !stale.Active) continue;
                stale.Active = false;
                stale.LastModifiedHeight = StateWriteContext.WriteHeight;
                headers.Update(stale);
            }

            meta.TipHeight = outcome.NewTipHeight;
            meta.TipHash = outcome.NewTipHash;
            meta.EventsThroughHeight = Math.Min(meta.EventsThroughHeight, to);
            meta.PendingPartBlockHeight = 0;
            meta.PendingNextPart = 0;
            meta.PendingLastPosition = 0;
            BtcAttestStore.SaveMeta(meta, db);
            BtcReportOutage.OnReportMined(vfxHeight, db); // a state the rewind returns to is not the one stalled reports were recorded on
            ErrorLogUtility.LogError($"Bitcoin rewind {tx!.Hash} applied at block {vfxHeight}: Bitcoin reorganised below reported events. Back to block {to} (events were applied through {before.EventsThroughHeight}, attested tip was {before.TipHeight}); the attested tip is now {outcome.NewTipHeight}. The new branch is reported from {to + 1}.",
                "BtcAttestApply.ApplyRewind()");
            return outcome;
        }

        /// <summary>Whether the transaction that made <paramref name="output"/> also spent a coin of the same vault (only its signers could make it).</summary>
        private static bool MadeByTheVault(IEnumerable<BtcCoinEffect> effects, BtcCoinEffect output) =>
            effects.Any(e => e.IsSpend && e.Txid == output.Txid && e.SmartContractUID == output.SmartContractUID);

        /// <summary>
        /// Which new coins of a report the vault made itself. Below <see cref="Globals.VaultMadeWithinInputsHeight"/>: every output
        /// of a transaction that spent one of the same vault's coins (<see cref="MadeByTheVault"/>). From it, such outputs only up
        /// to the value of the vault's coins the transaction spent, taken in the order of the outputs: a coin the vault made
        /// carries value it already held, and Bitcoin from outside added to the transaction did not come from the vault. An
        /// output past that value is judged as a deposit (its block's depth, and backing only when it pays the vault's current
        /// key, <see cref="BtcVaultKeys.Backs"/>), so holders of a retired key cannot mix their own Bitcoin into a vault output
        /// and have it credited as backing at a vault coin's depth. A withdrawal's change and a sweep's output are worth less than
        /// what they spent and are unchanged.
        /// </summary>
        internal static Func<BtcCoinEffect, bool> VaultMadeOutputs(IReadOnlyList<BtcCoinEffect> effects, long vfxHeight)
        {
            if (vfxHeight < Globals.VaultMadeWithinInputsHeight) return output => MadeByTheVault(effects, output);
            var made = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tx in effects.Where(e => !e.IsFreeze).GroupBy(e => (e.Txid, e.SmartContractUID)))
            {
                var spent = tx.Where(e => e.IsSpend).Sum(e => e.Sats);
                if (spent <= 0) continue;
                long used = 0;
                foreach (var output in tx.Where(e => !e.IsSpend))
                {
                    if (output.Sats > spent - used) continue; // past what the vault's coins carried in: from outside
                    used += output.Sats;
                    made.Add(output.Outpoint);
                }
            }
            return output => made.Contains(output.Outpoint);
        }

        /// <summary>Tests compare the saved answer with an independent read for every output.</summary>
        internal static Action<bool, bool>? CheckBackingForTests;

        private static VaultCoinRow Clone(VaultCoinRow c) => new()
        {
            Outpoint = c.Outpoint, SmartContractUID = c.SmartContractUID, ValueSats = c.ValueSats, Status = c.Status, CreatedInHeight = c.CreatedInHeight,
            IsCoinbase = c.IsCoinbase, SpentByTxid = c.SpentByTxid, SpentInHeight = c.SpentInHeight, PinnedToRef = c.PinnedToRef,
            AlsoPinnedTo = c.AlsoPinnedTo?.ToList(), FreeOf = c.FreeOf, ScriptHex = c.ScriptHex, LastModifiedHeight = c.LastModifiedHeight,
            CreditedAtVfxHeight = c.CreditedAtVfxHeight, VaultMade = c.VaultMade, BacksNothing = c.BacksNothing,
            RequiredDepthAtCredit = c.RequiredDepthAtCredit, ShallowBudget = c.ShallowBudget, HoldersToClose = c.HoldersToClose,
        };
    }
}
