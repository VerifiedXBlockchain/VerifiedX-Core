using System.Globalization;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// One correction (slashing design v1 §7.3): the burn of <paramref name="Amount"/> VFX that the evidence row
    /// <paramref name="OffenceKey"/> made from <paramref name="Address"/> is credited back at block <paramref name="Height"/>.
    /// The amount is pinned with the rest: a row that stores another burns nothing back (a no-op on every node). Pinned in
    /// the release, never read from node configuration.
    /// </summary>
    public sealed record SlashCorrection(string Address, string OffenceKey, long Height, decimal Amount);

    /// <summary>
    /// The pinned correction list (Globals.SlashCorrections): for a burn shown to come from a software bug, decided by Tyler
    /// and Aaron, never for two machines, a restored image or a stolen key. Empty on every network; a custom testnet's list
    /// (Globals.CustomTestNetSlashCorrections) is for the drill. Applied by SlashingEvidence.ApplyCorrections.
    /// </summary>
    public static class SlashCorrections
    {
        /// <summary>The slashing digest entry's source for the correction of <paramref name="offenceKey"/>.</summary>
        public static string SourceOf(string offenceKey) => $"{SlashDigest.CorrectionKind}|{offenceKey}";

        /// <summary>The corrections pinned at <paramref name="height"/>, in list order.</summary>
        public static IEnumerable<SlashCorrection> At(long height) => Globals.SlashCorrections.Where(c => c.Height == height);

        /// <summary>The kinds of offence a burn is recorded under, and so a correction may name: every kind evidence takes.</summary>
        private static readonly string[] OffenceKinds =
        {
            SlashingEvidence.AttestationKind, SlashingEvidence.ElectionKind, SlashingEvidence.FinalityDoubleKind, SlashingEvidence.FinalitySurroundKind,
        };

        /// <summary>
        /// Why <paramref name="key"/> is not an offence key of <paramref name="address"/> as evidence records one, or null:
        /// <c>address|Attestation|height</c>, <c>address|Election|epochHash|rung</c> (the epoch hash 64 lower-case hex characters,
        /// as the V2 election text holds it), <c>address|FinalityDouble|targetEpoch</c> or
        /// <c>address|FinalitySurround|outerTargetEpoch|innerTargetEpoch</c> (the outer target above the inner). Heights, epochs
        /// and rungs are whole numbers of 0 or more, written as the key writes them (no sign, no leading zero). Pure.
        /// </summary>
        internal static string? OffenceKeyRefusal(string address, string key)
        {
            var parts = key.Split('|');
            if (parts.Length < 3 || !string.Equals(parts[0], address, StringComparison.Ordinal) || !OffenceKinds.Contains(parts[1], StringComparer.Ordinal))
                return $"it does not start with {address}| and one of the kinds {string.Join(", ", OffenceKinds)}";
            var kind = parts[1];
            var expected = kind == SlashingEvidence.ElectionKind || kind == SlashingEvidence.FinalitySurroundKind ? 4 : 3;
            if (parts.Length != expected) return $"a {kind} offence has {expected - 2} value(s) after its kind, not {parts.Length - 2}";
            switch (kind)
            {
                case SlashingEvidence.AttestationKind:
                    return WholeNumber(parts[2]) == null ? $"the height '{parts[2]}' is not a whole number" : null;
                case SlashingEvidence.ElectionKind:
                    if (!AttestationV2.IsHash64(parts[2])) return $"the epoch hash '{parts[2]}' is not 64 lower-case hex characters";
                    return WholeNumber(parts[3]) is not { } rung || rung > int.MaxValue ? $"the rung '{parts[3]}' is not a whole number" : null;
                case SlashingEvidence.FinalityDoubleKind:
                    return WholeNumber(parts[2]) == null ? $"the target epoch '{parts[2]}' is not a whole number" : null;
                default:
                    if (WholeNumber(parts[2]) is not { } outer) return $"the outer target epoch '{parts[2]}' is not a whole number";
                    if (WholeNumber(parts[3]) is not { } inner) return $"the inner target epoch '{parts[3]}' is not a whole number";
                    return outer > inner ? null : $"the outer target epoch {outer} is not above the inner {inner}";
            }
        }

        /// <summary>The whole number of 0 or more <paramref name="s"/> writes as a key writes it, or null.</summary>
        private static long? WholeNumber(string s) =>
            long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v.ToString(CultureInfo.InvariantCulture) == s ? v : null;

        /// <summary>
        /// Refuses a list a node cannot apply as every other node does (run where the heights are applied, so a node with one
        /// does not start, as with ChainEpochs): each entry names an address and one of its offences, every part of the key
        /// present and well formed (<see cref="OffenceKeyRefusal"/>), at a block above
        /// <paramref name="burnHeight"/> (nothing is burned at or below it), with the amount it gives back: above 0 and at most
        /// the stake a bond holds (a burn takes no more); heights never go down; no offence is corrected twice, and no address
        /// twice in one block (its one slash is corrected once).
        /// </summary>
        public static void Validate(IReadOnlyList<SlashCorrection>? list, long burnHeight)
        {
            if (list == null || list.Count == 0) return;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var addressesAt = new HashSet<(string, long)>();
            long previous = 0;
            foreach (var c in list)
            {
                if (c == null || string.IsNullOrWhiteSpace(c.Address) || string.IsNullOrWhiteSpace(c.OffenceKey))
                    throw new FormatException("SlashCorrections: an entry names no address or no offence.");
                if (OffenceKeyRefusal(c.Address, c.OffenceKey) is { } malformed)
                    throw new FormatException($"SlashCorrections: '{c.OffenceKey}' is not an offence of {c.Address}: {malformed}.");
                if (burnHeight == long.MaxValue || c.Height <= burnHeight)
                    throw new FormatException($"SlashCorrections: the correction of {c.OffenceKey} at block {c.Height} is not above the burn height ({burnHeight}).");
                if (c.Height < previous)
                    throw new FormatException($"SlashCorrections: the correction of {c.OffenceKey} at block {c.Height} comes after one at block {previous}.");
                if (c.Amount <= 0M || c.Amount > ValidatorService.ValidatorRequiredAmount())
                    throw new FormatException($"SlashCorrections: the correction of {c.OffenceKey} gives back {c.Amount} VFX, not above 0 and at most the {ValidatorService.ValidatorRequiredAmount()} VFX stake a burn takes at most.");
                if (!keys.Add(c.OffenceKey))
                    throw new FormatException($"SlashCorrections: {c.OffenceKey} is corrected twice.");
                if (!addressesAt.Add((c.Address, c.Height)))
                    throw new FormatException($"SlashCorrections: {c.Address} is corrected twice at block {c.Height}.");
                previous = c.Height;
            }
        }
    }

    public static partial class SlashingEvidence
    {
        /// <summary>Test seam: answers a correction's balance write in place of the store.</summary>
        internal static Func<AccountStateTrei, bool>? CorrectionCreditForTests;

        /// <summary>Test seam: a node that stops after a correction's rows are written, before its credit.</summary>
        internal static Action? StopAfterCorrectionWriteForTests;

        /// <summary>
        /// The corrections pinned at <paramref name="height"/> (Globals.SlashCorrections), in list order, at the block's start:
        /// after the block-start steps (the Bitcoin attestation, the bonds and the seats, which judge the block on the slash as
        /// its parent left it) and before its transactions, so the block's evidence is applied after them and their digest
        /// entries come first. Each one whose evidence row burned the pinned amount and slashed the address (and is not corrected
        /// yet) credits back that amount, marks the row and the bond corrected (ValidatorBond.MarkSlashCorrected) and appends a
        /// digest entry of kind Correction; any other (another amount included) is a no-op on every node, logged, writing
        /// nothing. Returns how many applied. Throws on a fault of this node, which flags the block.
        /// </summary>
        public static int ApplyCorrections(long height, string? stateRoot, LiteDatabase? db = null)
        {
            if (Globals.SlashCorrections.Count == 0 || !ValidatorBond.BurnActive(height) || height <= Globals.SlashBurnHeight) return 0;
            var d = db ?? Db;
            var applied = 0;
            foreach (var correction in SlashCorrections.At(height))
                if (ApplyCorrection(correction, height, stateRoot, d)) applied++;
            return applied;
        }

        /// <summary>Why <paramref name="correction"/> changes nothing at <paramref name="height"/>, or null when it applies.</summary>
        internal static string? CorrectionNoOp(SlashCorrection correction, long height, LiteDatabase d) =>
            CorrectionNoOpOf(correction, height, Row(correction.OffenceKey, d), ValidatorBond.Row(correction.Address, d));

        /// <summary>
        /// Test seam: a throw in the plan of a correction or a held burn (the step that works out its writes from the rows read,
        /// reading and writing nothing itself), as data the plan could not work with would throw it on every node.
        /// </summary>
        internal static Action<string>? PlanFaultForTests;

        /// <summary>
        /// From <see cref="Globals.CsReportV3RulesHeight"/>, a correction or held burn whose plan throws is a no-op on every node,
        /// logged, and the block goes on. The plan reads and writes nothing: it works from the rows the step read, the same rows on
        /// every node holding the same state, so what it throws every such node throws alike, and marking the block's apply
        /// incomplete for it halted the chain. A throw while reading those rows, or while writing, is this node's own (its store)
        /// and still flags the block, so no node skips an entry its peers applied. Below the height every throw flags, as before.
        /// </summary>
        internal static bool PlanFaultIsNoOp(long height) => height >= Globals.CsReportV3RulesHeight;

        /// <summary>Why an entry whose plan was refused (<see cref="ValidatorEvidenceRow.PlanRefusedAtHeight"/>) changes nothing.</summary>
        internal static string PlanRefusedReason(long refusedAt) => $"its writes could not be worked out from its rows at block {refusedAt}";

        /// <summary>
        /// Marks <paramref name="row"/>'s entry a no-op from <paramref name="height"/> (<see cref="ValidatorEvidenceRow.PlanRefusedAtHeight"/>),
        /// as every node does for the same rows. The no-op then reads as one to every later look: without the mark the node's
        /// checks took the entry for one crossed unapplied and marked the state incomplete at the next start. A write that
        /// does not land is this node's own and flags the block.
        /// </summary>
        private static void MarkPlanRefused(ValidatorEvidenceRow? row, long height, LiteDatabase d)
        {
            if (row == null || row.PlanRefusedAtHeight != null) return;
            var marked = CopyRow(row);
            marked.PlanRefusedAtHeight = height;
            marked.LastModifiedHeight = StateWriteContext.WriteHeight;
            if (!Rows(d).Update(marked) || Row(row.Key, d)?.PlanRefusedAtHeight != height)
                throw new NodeStateFaultException($"the offence {row.Key} was not marked as refused at block {height}");
        }

        /// <summary>What a correction writes, worked out from the rows read (<see cref="PlanCorrection"/>).</summary>
        private sealed record CorrectionPlan(string? NoOp, ValidatorEvidenceRow? Marked, ValidatorEvidenceRow? Prior, decimal Amount, decimal NewBalance,
            string Source, long BurnHeight, long LiftHeight);

        /// <summary>
        /// The plan of <paramref name="correction"/> at <paramref name="height"/> from its row, the address's bond and its account,
        /// as read: a no-op with its reason, or the row as marked, the amount, the balance after the credit and the digest source.
        /// Reads and writes nothing. A row still owing its debit, or an address with no account, is this node's state (a write cut
        /// off, or its store), and is thrown as such.
        /// </summary>
        private static CorrectionPlan PlanCorrection(SlashCorrection correction, long height, ValidatorEvidenceRow? row, ValidatorBondRow? bond, AccountStateTrei? account)
        {
            PlanFaultForTests?.Invoke(correction.OffenceKey);
            if (CorrectionNoOpOf(correction, height, row, bond) is { } why)
                return new CorrectionPlan(why, null, null, 0M, 0M, "", 0, 0);
            if (row!.DebitPending) throw new NodeStateFaultException($"the burn of {row.Key} still owes its debit at its correction in block {height}");
            if (account == null) throw new NodeStateFaultException($"{correction.Address} has no account at the correction of {row.Key} in block {height}");
            var amount = row.Burned;
            var newBalance = account.Balance + amount;   // decimal: an overflow throws here, before anything is written
            var marked = CopyRow(row);
            marked.CorrectedAtHeight = height;
            marked.CreditPending = true;
            marked.BalanceBeforeCredit = account.Balance;
            marked.LastModifiedHeight = StateWriteContext.WriteHeight;
            var burnHeight = BurnHeightOf(row);
            var lift = ValidatorBond.SlashLiftHeight(new ValidatorBondRow { Address = correction.Address, SlashedAtHeight = burnHeight, SlashCorrectedAtHeight = height });
            return new CorrectionPlan(null, marked, CopyRow(row), amount, newBalance, SlashCorrections.SourceOf(row.Key), burnHeight, lift);
        }

        /// <summary><see cref="CorrectionNoOp"/> from the rows already read.</summary>
        private static string? CorrectionNoOpOf(SlashCorrection correction, long height, ValidatorEvidenceRow? row, ValidatorBondRow? bond)
        {
            if (row == null || row.RecordedAtHeight >= height) return "no such offence is recorded";
            if (!string.Equals(row.Address, correction.Address, StringComparison.Ordinal)) return $"the offence is {row.Address}'s";
            if (row.PlanRefusedAtHeight is long refused && refused <= height) return PlanRefusedReason(refused);
            if (row.CorrectedAtHeight != null) return $"it was corrected at block {row.CorrectedAtHeight}";
            // The pinned amount is the row's burn, and above 0: a row only recorded stores none, so it never matches.
            if (correction.Amount <= 0M) return "it gives nothing back";
            if (row.Burned != correction.Amount) return $"the row burned {row.Burned} VFX, not the {correction.Amount} VFX pinned";
            if (bond == null || bond.SlashedAtHeight != BurnHeightOf(row) || bond.SlashCorrectedAtHeight != null)
                return "the address's bond is not slashed by it";
            return null;
        }

        private static bool ApplyCorrection(SlashCorrection correction, long height, string? stateRoot, LiteDatabase d)
        {
            // Read: the rows the correction names, from this node's stores. A throw here is this node's own and flags the block.
            var read = Row(correction.OffenceKey, d);
            var readBond = ValidatorBond.Row(correction.Address, d);
            var account = StateData.GetSpecificAccountStateTrei(correction.Address);
            // Plan: its writes, from those rows alone (PlanFaultIsNoOp).
            CorrectionPlan plan;
            try { plan = PlanCorrection(correction, height, read, readBond, account); }
            catch (Exception ex) when (ex is not NodeStateFaultException && PlanFaultIsNoOp(height))
            {
                MarkPlanRefused(read, height, d);
                LogUtility.Log($"Correction of {correction.OffenceKey} at block {height} changes nothing: its writes could not be worked out from its rows ({ex.GetType().Name}: {ex.Message}); every node reads the same.", "SlashingEvidence.ApplyCorrections()");
                return false;
            }
            if (plan.NoOp is { } why)
            {
                LogUtility.Log($"Correction of {correction.OffenceKey} at block {height} changes nothing: {why}.", "SlashingEvidence.ApplyCorrections()");
                return false;
            }
            // Write: as planned. A throw from here on is this node's own and flags the block.
            var row = plan.Marked!;
            var prior = plan.Prior!;
            var amount = plan.Amount;
            var source = plan.Source;
            ValidatorBondRow? priorBond = null;
            // One write, as a burn's: the row marked, the bond's slash corrected, and the digest entry. The balance is in another
            // database: credited after them, and a credit that fails takes them off again. The row is written marked as owing its
            // credit, with the balance the credit is added to, so a node stopped in between completes it once (CompletePendingCredits).
            WriteTogether(d, new Action[]
            {
                () =>
                {
                    if (!Rows(d).Update(row) || Row(row.Key, d)?.CorrectedAtHeight != height) throw new NodeStateFaultException($"the row of offence {row.Key} was not marked corrected");
                },
                () => priorBond = ValidatorBond.MarkSlashCorrected(correction.Address, plan.BurnHeight, height, d),
                () => SlashDigest.Append(d, SlashDigest.CorrectionKind, correction.Address, height, amount, source),
            });
            StopAfterCorrectionWriteForTests?.Invoke();
            try
            {
                account!.Balance = plan.NewBalance;
                if (stateRoot != null) account.StateRoot = stateRoot;
                var written = CorrectionCreditForTests?.Invoke(account) ?? StateData.GetAccountStateTrei().UpdateSafe(account);
                if (!written) throw new NodeStateFaultException($"the balance of {correction.Address} was not written");
            }
            catch (Exception credit)
            {
                try
                {
                    WriteTogether(d, new Action[]
                    {
                        () => { if (!Rows(d).Update(prior)) throw new NodeStateFaultException($"the row of offence {prior.Key} was not put back"); },
                        () => ValidatorBond.PutBack(priorBond!, d),
                        () => SlashDigest.Remove(d, source, height),
                    });
                }
                catch (Exception undo)
                {
                    throw new NodeStateFaultException($"the correction of {row.Key} in block {height}: its credit failed ({credit.Message}) and its writes could not be taken off ({undo.Message})", credit);
                }
                throw credit as NodeStateFaultException ?? new NodeStateFaultException($"the correction of {row.Key} in block {height} credited nothing: {credit.Message}", credit);
            }
            MarkCredited(row.Key, d);
            // From what was planned: nothing after the writes reads a row again, so nothing here can throw for a correction applied.
            LogUtility.Log($"Correction at block {height}: {amount} VFX credited back to {correction.Address} for {row.Key} (slashed at block {plan.BurnHeight}); it may register again from block {plan.LiftHeight}, once no membership record names it.", "SlashingEvidence.ApplyCorrections()");
            return true;
        }

        private static ValidatorEvidenceRow CopyRow(ValidatorEvidenceRow r) => new()
        {
            Key = r.Key, Address = r.Address, Kind = r.Kind, MessageHeight = r.MessageHeight, TransactionHash = r.TransactionHash, SubmittedBy = r.SubmittedBy,
            RecordedAtHeight = r.RecordedAtHeight, Evidence = r.Evidence, Burned = r.Burned, DebitPending = r.DebitPending, BalanceBeforeDebit = r.BalanceBeforeDebit,
            CorrectedAtHeight = r.CorrectedAtHeight, CreditPending = r.CreditPending, BalanceBeforeCredit = r.BalanceBeforeCredit, PlanRefusedAtHeight = r.PlanRefusedAtHeight,
            Held = r.Held, HeldBurnedAtHeight = r.HeldBurnedAtHeight, LastModifiedHeight = r.LastModifiedHeight,
        };

        /// <summary>A correction's credit of <paramref name="key"/> has landed: its row's mark comes off. Throws when it cannot.</summary>
        private static void MarkCredited(string key, LiteDatabase d)
        {
            var row = Rows(d).FindById(key) ?? throw new NodeStateFaultException($"the row of offence {key} is gone before its credit was marked");
            row.CreditPending = false;
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            if (!Rows(d).Update(row) || Rows(d).FindById(key)?.CreditPending != false)
                throw new NodeStateFaultException($"the credit of the correction of {key} landed and was not marked on its row");
        }

        /// <summary>
        /// As <see cref="CompletePendingBurns"/>, for a correction a stop cut off before its credit was known to land: the
        /// balance the correction read means the credit is made now, once; that plus the amount means it landed. Either way the
        /// rest of that block's writes may be missing, so the state is flagged as cut off (StateTreiStatus.BurnCutOff) before the
        /// credit or the mark, and the node judges and commits no block until a snapshot restore or a rebuild repairs it
        /// (<see cref="HoldsBlocks"/>): a stop from then on leaves the row still marked or the state held, never neither. A flag
        /// that cannot be written leaves the row marked, to be looked at again. Any other balance proves neither: the row stays
        /// marked, the state is flagged and held. Returns how many credits are still owed.
        /// </summary>
        private static int CompletePendingCredits(LiteDatabase d)
        {
            var pending = Rows(d).Find(x => x.CreditPending).OrderBy(r => r.CorrectedAtHeight).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
            var owed = 0;
            foreach (var row in pending)
            {
                try
                {
                    var account = StateData.GetSpecificAccountStateTrei(row.Address);
                    bool creditNow;
                    string done;
                    if (account != null && account.Balance == row.BalanceBeforeCredit)
                        (creditNow, done) = (true, $"its credit of {row.Burned} VFX had not landed and is made now");
                    else if (account != null && account.Balance == row.BalanceBeforeCredit + row.Burned)
                        (creditNow, done) = (false, "its credit had landed");
                    else
                    {
                        owed++;
                        StateTreiStatusService.SetBurnCutOff(
                            $"The correction of offence {row.Key} in block {row.CorrectedAtHeight} was cut off before its credit was known to land, and the balance of {row.Address} " +
                            $"({account?.Balance.ToString() ?? "no account"}) is neither {row.BalanceBeforeCredit} nor {row.BalanceBeforeCredit + row.Burned}: no block is judged until a snapshot restore or a rebuild ('rebuildstate').");
                        continue;
                    }
                    // The hold is written, and read back, before the credit and the mark. Not written, the row stays marked and
                    // blocks stay held.
                    if (!StateTreiStatusService.SetBurnCutOff($"Block {row.CorrectedAtHeight} was cut off in the correction of offence {row.Key} ({done}); the rest of that block's writes may be missing: no block is judged until a snapshot restore or a rebuild ('rebuildstate')."))
                    {
                        owed++;
                        continue;
                    }
                    if (creditNow)
                    {
                        account!.Balance += row.Burned;
                        if (row.CorrectedAtHeight is long at && BlockchainData.GetBlockByHeight(at)?.GetStateRoot() is { } root) account.StateRoot = root;
                        var written = CorrectionCreditForTests?.Invoke(account) ?? StateData.GetAccountStateTrei().UpdateSafe(account);
                        if (!written) throw new NodeStateFaultException($"the balance of {row.Address} was not written");
                    }
                    MarkCredited(row.Key, d);
                }
                catch (Exception ex)
                {
                    owed++;
                    StateTreiStatusService.SetBurnCutOff($"The correction of offence {row.Key} in block {row.CorrectedAtHeight} owes its credit and could not be completed ({ex.Message}): no block is judged until a snapshot restore or a rebuild ('rebuildstate').");
                }
            }
            return owed;
        }
    }
}
