using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>One held offence a resume burns: the evidence row <paramref name="OffenceKey"/> recorded against <paramref name="Address"/>.</summary>
    public sealed record SlashHeldBurn(string Address, string OffenceKey);

    /// <summary>
    /// One resume of burning after a pause (Globals.SlashEjectionCapHeight), pinned at block <paramref name="Height"/>. That
    /// block writes only the resume's digest entry; everything the resume changes takes effect from the next block
    /// (<see cref="SlashResumes.EffectiveFrom"/>), whose texts sign a digest that covers the entry: burning is no longer
    /// paused, the window's count starts again, a held offender it does not list is free, and each offence of
    /// <paramref name="HeldBurns"/> that was held burns there, once, in list order. Pinned in the release after review of the
    /// pause, never read from node configuration: with no held burns when the pause came from a bug (its burns are given
    /// back by Globals.SlashCorrections), or with the held offenders that burn when it is activated.
    /// </summary>
    public sealed record SlashResume(long Height, IReadOnlyList<SlashHeldBurn> HeldBurns);

    /// <summary>The pinned resume list (Globals.SlashResumes): empty on every network. Applied by SlashingEvidence.ApplyResumes.</summary>
    public static class SlashResumes
    {
        /// <summary>The slashing digest entry's source for the hold of <paramref name="offenceKey"/>.</summary>
        public static string HeldSourceOf(string offenceKey) => $"{SlashDigest.HeldKind}|{offenceKey}";

        /// <summary>The slashing digest entry's source for the resume's burn of <paramref name="offenceKey"/>.</summary>
        public static string HeldBurnSourceOf(string offenceKey) => $"{SlashDigest.HeldBurnKind}|{offenceKey}";

        /// <summary>The slashing digest entry's source for the resume at <paramref name="height"/>.</summary>
        public static string ResumeSourceOf(long height) => $"{SlashDigest.ResumeKind}|{height.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

        /// <summary>The resume pinned at <paramref name="height"/>, or null.</summary>
        public static SlashResume? At(long height) => Globals.SlashResumes.FirstOrDefault(r => r.Height == height);

        /// <summary>
        /// The block a resume pinned at <paramref name="resumeHeight"/> takes effect from: the next one. The resume's block
        /// writes its digest entry and nothing else, so a block's transactions are never judged under a resume its parent's
        /// digest does not cover: a node without the resume is outvoted on the digest at this block, before any of them.
        /// </summary>
        public static long EffectiveFrom(long resumeHeight) => resumeHeight + 1;

        /// <summary>The resume that takes effect at <paramref name="height"/> (pinned at the block below), or null.</summary>
        public static SlashResume? TakingEffectAt(long height) => height == long.MinValue ? null : At(height - 1);

        /// <summary>
        /// The block the last resume in effect at <paramref name="height"/> took effect from (<see cref="EffectiveFrom"/>, at
        /// that block's start, before its evidence), or null when none is: the pause, the window's count and the freeze read
        /// from it.
        /// </summary>
        public static long? LastEffectiveAtOrBelow(long height)
        {
            long? last = null;
            foreach (var r in Globals.SlashResumes)
            {
                var from = EffectiveFrom(r.Height);
                if (from <= height && (last == null || from > last)) last = from;
            }
            return last;
        }

        /// <summary>
        /// Refuses a list a node cannot apply as every other node does (run where the heights are applied, so a node with one
        /// does not start, as with SlashCorrections): each resume at a block above <paramref name="burnHeight"/> (nothing is held
        /// at or below it) with a next block to take effect from, the blocks rising strictly; each held burn names an address and one of its offences, every part of
        /// the key well formed (SlashCorrections.OffenceKeyRefusal); no offence listed twice in the whole list, and no address
        /// twice in one resume (its one slash is made once).
        /// </summary>
        public static void Validate(IReadOnlyList<SlashResume>? list, long burnHeight)
        {
            if (list == null || list.Count == 0) return;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            long previous = 0;
            foreach (var resume in list)
            {
                if (resume == null || resume.HeldBurns == null)
                    throw new FormatException("SlashResumes: an entry names no block or no list of held burns.");
                if (burnHeight == long.MaxValue || resume.Height <= burnHeight)
                    throw new FormatException($"SlashResumes: the resume at block {resume.Height} is not above the burn height ({burnHeight}).");
                if (resume.Height == long.MaxValue)
                    throw new FormatException($"SlashResumes: the resume at block {resume.Height} has no next block to take effect from.");
                if (resume.Height <= previous)
                    throw new FormatException($"SlashResumes: the resume at block {resume.Height} comes after one at block {previous}.");
                var addresses = new HashSet<string>(StringComparer.Ordinal);
                foreach (var held in resume.HeldBurns)
                {
                    if (held == null || string.IsNullOrWhiteSpace(held.Address) || string.IsNullOrWhiteSpace(held.OffenceKey))
                        throw new FormatException($"SlashResumes: a held burn of the resume at block {resume.Height} names no address or no offence.");
                    if (SlashCorrections.OffenceKeyRefusal(held.Address, held.OffenceKey) is { } malformed)
                        throw new FormatException($"SlashResumes: '{held.OffenceKey}' is not an offence of {held.Address}: {malformed}.");
                    if (!keys.Add(held.OffenceKey))
                        throw new FormatException($"SlashResumes: {held.OffenceKey} is listed twice.");
                    if (!addresses.Add(held.Address))
                        throw new FormatException($"SlashResumes: {held.Address} is listed twice in the resume at block {resume.Height}.");
                }
                previous = resume.Height;
            }
        }
    }

    /// <summary>
    /// The ejection cap (Globals.SlashEjectionCapHeight; slashing design, SL-CAP): one bug in shared signing code could make
    /// many honest seats sign two messages at once, and every valid offence would then burn. From the cap height, in any
    /// window of Globals.SigningRecordBlocks blocks at most <see cref="EjectionCap"/> addresses are ejected. The offence that
    /// would go past it is recorded, burns nothing and ejects nobody (the row is held), and from it burning pauses on the
    /// whole chain: every later offence that would burn is recorded and held too. Only a release resumes burning, from the
    /// block after one it pins (Globals.SlashResumes): with a correction (Globals.SlashCorrections) when the cause was a bug,
    /// or with the held offenders that burn there. Until then a held offender's bond is frozen (<see cref="HeldFreezes"/>):
    /// its stake stays locked past its exit's wait. A resume counts the window again from the block it takes effect at. The pause and the freeze
    /// are read from the evidence rows and the pinned list alone, so they are state: a rollback, a restore and a rebuild take
    /// them with the rows.
    /// </summary>
    public static partial class SlashingEvidence
    {
        /// <summary>Whether a block at <paramref name="height"/> applies the ejection cap.</summary>
        public static bool CapActive(long height) => height >= Globals.SlashEjectionCapHeight;

        /// <summary>
        /// The most ejections in any window of <see cref="WindowBlocks"/> blocks with <paramref name="seats"/> seats in force:
        /// max(2, floor(seats / 10)). 10% because the key rules assume at most 10% of the seats faulty, and ceremonies stop
        /// below 90% of the reference; at least 2 because losing 2 of 5 casters keeps a quorum of 3.
        /// </summary>
        public static int EjectionCap(int seats) => Math.Max(2, Math.Max(0, seats) / 10);

        /// <summary>The seats in force for a block at <paramref name="height"/> (ValidatorSeats.SetInForceAt: as its parent left them); 0 before the first set.</summary>
        public static int SeatsInForce(long height, LiteDatabase? db = null) => ValidatorSeats.SetInForceAt(height, db)?.Members.Count ?? 0;

        /// <summary>The block a burn of <paramref name="row"/> slashed at: the block a resume took effect at for a held offence burned by one, else the block that recorded it.</summary>
        internal static long BurnHeightOf(ValidatorEvidenceRow row) => row.HeldBurnedAtHeight ?? row.RecordedAtHeight;

        /// <summary>
        /// Whether burning is paused for a block at <paramref name="height"/>: a held row was recorded at or after the block the
        /// last resume in effect there took effect from (<see cref="SlashResumes.LastEffectiveAtOrBelow"/>: the block after the
        /// resume's own, at its start, before the block's evidence), by a block below the height (<paramref name="sameBlock"/> false: as the block's parent left the table) or at it so far (true).
        /// Reads the evidence rows and the pinned list only.
        /// </summary>
        public static bool BurnPaused(long height, LiteDatabase? db = null, bool sameBlock = false) => PausedSince(height, db, sameBlock) != null;

        /// <summary>The block of the held row that paused burning for a block at <paramref name="height"/> (<see cref="BurnPaused"/>), or null.</summary>
        internal static long? PausedSince(long height, LiteDatabase? db, bool sameBlock)
        {
            if (db == null && Db == null) return null;
            var from = SlashResumes.LastEffectiveAtOrBelow(height) ?? long.MinValue;
            return Rows(db).Find(x => x.Held == true)
                .Where(r => r.RecordedAtHeight >= from && (sameBlock ? r.RecordedAtHeight <= height : r.RecordedAtHeight < height))
                .Select(r => (long?)r.RecordedAtHeight).Min();
        }

        /// <summary>
        /// The addresses evidence ejected in the window of <see cref="WindowBlocks"/> blocks ending at <paramref name="height"/>,
        /// from the block the last resume in effect there took effect from (a resume starts the count again): rows recorded there that burned when recorded
        /// (their kind's burn height reached, not held), whose burn no correction has given back. A held offence a resume
        /// burned is a release's decision, not counted. <paramref name="sameBlock"/> as for <see cref="BurnPaused"/>.
        /// </summary>
        public static int EjectionsInWindow(long height, LiteDatabase? db = null, bool sameBlock = true)
        {
            if (db == null && Db == null) return 0;
            var from = Math.Max(height - WindowBlocks + 1, SlashResumes.LastEffectiveAtOrBelow(height) ?? long.MinValue);
            var to = sameBlock ? height : height - 1;
            return Rows(db).Find(x => x.RecordedAtHeight >= from && x.RecordedAtHeight <= to)
                .Count(r => r.Held != true && Burns(r.Kind, r.MessageHeight) && !(r.CorrectedAtHeight is long c && c <= to));
        }

        /// <summary>
        /// Why an offence that would burn in a block at <paramref name="height"/> is held instead, as the block has left the
        /// table so far, or null when it burns: burning is paused, or the window's ejections already reach the cap for the
        /// seats in force. Below the cap height nothing is held.
        /// </summary>
        internal static string? HoldReason(long height, LiteDatabase d)
        {
            if (!CapActive(height)) return null;
            if (PausedSince(height, d, sameBlock: true) is long since) return $"burning is paused since block {since}";
            var seats = SeatsInForce(height, d);
            var cap = EjectionCap(seats);
            var ejected = EjectionsInWindow(height, d, sameBlock: true);
            return ejected >= cap ? $"{ejected} ejections in the {WindowBlocks} blocks to block {height} reach the cap of {cap} for {seats} seats; burning pauses" : null;
        }

        /// <summary>
        /// Whether an offence of <paramref name="kind"/> by a message at <paramref name="messageHeight"/> may burn in a block at
        /// <paramref name="height"/>: its kind's burn height reached, and burning not paused there (<see cref="BurnPaused"/>,
        /// read as the table stands for <paramref name="sameBlock"/>). An offence held past the cap in a block not yet paused
        /// reads as one that may burn: never fewer than burn.
        /// </summary>
        internal static bool MayBurn(string kind, long messageHeight, long height, LiteDatabase? db, bool sameBlock) =>
            Burns(kind, messageHeight) && !(CapActive(height) && BurnPaused(height, db, sameBlock));

        /// <summary>
        /// Whether <paramref name="signer"/> has a held row of the pause in force for a block at <paramref name="height"/>:
        /// recorded at or after the block the last resume in effect there took effect from, by a block below it (<paramref name="sameBlock"/>
        /// false) or at it so far (true). While burning is paused a signer's first held row of the pause is always taken; the
        /// per-signer cap of rows that burn nothing (<see cref="MaxRowsPerSigner"/>) bounds it only once it has one, so rows
        /// recorded before the burn height never shield an offence from the pause's list.
        /// </summary>
        internal static bool HeldInPause(string signer, long height, LiteDatabase? db, bool sameBlock)
        {
            var from = SlashResumes.LastEffectiveAtOrBelow(height) ?? long.MinValue;
            return RowsFor(signer, db).Any(r => r.Held == true && r.RecordedAtHeight >= from && (sameBlock ? r.RecordedAtHeight <= height : r.RecordedAtHeight < height));
        }

        /// <summary>
        /// Whether a held offence freezes <paramref name="bond"/> for a block at <paramref name="height"/>: a held row of its
        /// address, recorded by a block below the height and at or after the block the last resume in effect there took
        /// effect from, not burned by a resume below the height, recorded while this bond held the stake (from its start,
        /// before its exit's wait ran out). The resume's own block changes nothing here: every held offender stays frozen
        /// through it. A resume taking effect at the height frees from that block only the offences it does not list: one it
        /// lists burns at the block's start, so its bond is read as frozen through that block too (its burn, and the block's
        /// transactions judged against the parent). Read from the evidence rows and the pinned list alone, as the pause is, so
        /// a rollback, a restore and a rebuild carry it. A frozen bond holds its stake past its exit's wait
        /// (ValidatorBond.Holds): it cannot be sent, and the resume that lists the offence burns it.
        /// </summary>
        internal static bool HeldFreezes(ValidatorBondRow bond, long height, LiteDatabase? db)
        {
            if (!CapActive(height) || (db == null && Db == null)) return false;
            var from = SlashResumes.LastEffectiveAtOrBelow(height) ?? long.MinValue;
            var listedHere = from == height ? SlashResumes.TakingEffectAt(height)!.HeldBurns : null;
            var fromBefore = listedHere != null ? SlashResumes.LastEffectiveAtOrBelow(height - 1) ?? long.MinValue : from;
            var unlock = ValidatorBond.UnlockHeight(bond, db);
            return RowsFor(bond.Address, db).Any(r => r.Held == true
                && r.RecordedAtHeight < height
                && (r.RecordedAtHeight >= from
                    || (listedHere != null && r.RecordedAtHeight >= fromBefore && listedHere.Any(h => h.OffenceKey == r.Key && h.Address == r.Address)))
                && r.RecordedAtHeight >= bond.BondedAtHeight && (bond.ExitHeight == 0 || r.RecordedAtHeight < unlock)
                && (r.HeldBurnedAtHeight == null || r.HeldBurnedAtHeight >= height));
        }

        /// <summary>
        /// The resumes (Globals.SlashResumes) at the start of a block at <paramref name="height"/>, after the corrections and
        /// before its transactions. First the resume pinned at the block below takes effect (its entry is in the digest this
        /// block's texts sign): burning is no longer paused from this block, the window's count starts again and an offender
        /// it does not list is free (read from the list, nothing written), and each held offence it lists that is still held
        /// burns, in list order: min(balance, the stake the bond holds here), nothing credited, the bond slashed for good at
        /// this block, the row marked burned here, and a digest entry of kind HeldBurn; any other is a no-op on every node,
        /// logged, writing nothing. Then a resume pinned at this block writes its own digest entry (amount 0) and nothing else.
        /// Returns how many burned. Throws on a fault of this node, which flags the block.
        /// </summary>
        public static int ApplyResumes(long height, string? stateRoot, LiteDatabase? db = null)
        {
            if (Globals.SlashResumes.Count == 0) return 0;
            var d = db ?? Db;
            var applied = 0;
            if (SlashResumes.TakingEffectAt(height) is { } resume && CapActive(resume.Height))
            {
                foreach (var held in resume.HeldBurns)
                    if (ApplyHeldBurn(held, height, stateRoot, d)) applied++;
                LogUtility.Log($"Resume of block {resume.Height} in effect at block {height}: burning resumes; {applied} of {resume.HeldBurns.Count} held offences burned.", "SlashingEvidence.ApplyResumes()");
            }
            // The resume's entry is all its own block writes, whatever it will burn: a node without the resume signs another
            // digest from the next block on and is outvoted there, before that block's transactions are judged under it.
            if (CapActive(height) && SlashResumes.At(height) is { } pinned)
            {
                var source = SlashResumes.ResumeSourceOf(height);
                if (!SlashDigest.HasEntry(d, source, height))
                    WriteTogether(d, new Action[] { () => SlashDigest.Append(d, SlashDigest.ResumeKind, SlashDigest.ResumeAddress, height, 0M, source) });
                LogUtility.Log($"Resume at block {height}: its entry is written; it takes effect at block {SlashResumes.EffectiveFrom(height)} ({pinned.HeldBurns.Count} held offences listed).", "SlashingEvidence.ApplyResumes()");
            }
            return applied;
        }

        /// <summary>Why <paramref name="held"/> burns nothing at <paramref name="height"/>, or null when it burns.</summary>
        internal static string? HeldBurnNoOp(SlashHeldBurn held, long height, LiteDatabase d) =>
            HeldBurnNoOpOf(held, height, Row(held.OffenceKey, d), ValidatorBond.Row(held.Address, d));

        /// <summary><see cref="HeldBurnNoOp"/> from the rows already read.</summary>
        private static string? HeldBurnNoOpOf(SlashHeldBurn held, long height, ValidatorEvidenceRow? row, ValidatorBondRow? bond)
        {
            if (row == null || row.RecordedAtHeight >= height) return "no such offence is recorded";
            if (!string.Equals(row.Address, held.Address, StringComparison.Ordinal)) return $"the offence is {row.Address}'s";
            if (row.Held != true) return "it was not held";
            if (row.HeldBurnedAtHeight != null) return $"it burned at block {row.HeldBurnedAtHeight}";
            if (row.PlanRefusedAtHeight is long refused && refused <= height) return PlanRefusedReason(refused);
            if (bond == null) return "the address has no bond row";
            if (ValidatorBond.SlashedAsOfThisBlock(bond, height)) return $"the address is already slashed at block {bond.SlashedAtHeight}";
            if (ValidatorBond.ForgivenByCorrection(bond, LatestMessageHeight(row), height, sameBlock: true))
                return $"the address's slash was corrected at block {bond.SlashCorrectedAtHeight}, which answered for it";
            return null;
        }

        /// <summary>
        /// The higher of the two message heights of a recorded offence, as Judge read it (Claim.LatestHeight): an election's
        /// later record, a finality offence's later target checkpoint, an attestation's one height. A correction forgives only
        /// an offence both of whose messages were signed below it. Read from the evidence the row keeps; the row's message
        /// height (the lower) when that cannot be read, which a recorded row's always can.
        /// </summary>
        internal static long LatestMessageHeight(ValidatorEvidenceRow row)
        {
            try
            {
                if (row.Kind == ElectionKind || IsFinalityKind(row.Kind))
                {
                    var data = ConsensusData.ParseObjectNoDates(row.Evidence, row.RecordedAtHeight);
                    if (row.Kind == ElectionKind)
                    {
                        if (ElectionRecord(data["A"]) is { } a && ElectionRecord(data["B"]) is { } b)
                            return Math.Max(row.MessageHeight, Math.Max(a.Record.EffectiveFromHeight, b.Record.EffectiveFromHeight));
                    }
                    else if (SignedText(data["A"]) is { } a && SignedText(data["B"]) is { } b
                             && FinalityVote.TryParse(a.Text, out var va, out _) && FinalityVote.TryParse(b.Text, out var vb, out _))
                        return Math.Max(row.MessageHeight, Math.Max(FinalityVote.HeightOf(va!.TargetEpoch), FinalityVote.HeightOf(vb!.TargetEpoch)));
                }
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or FormatException or InvalidCastException or ArgumentException)
            {
                LogUtility.Log($"The evidence of {row.Key} could not be read again for its later message height ({ex.Message}); its message height {row.MessageHeight} is used.", "SlashingEvidence.LatestMessageHeight()");
            }
            return row.MessageHeight;
        }

        /// <summary>What a held burn writes, worked out from the rows read (<see cref="PlanHeldBurn"/>).</summary>
        private sealed record HeldBurnPlan(ValidatorEvidenceRow Marked, ValidatorEvidenceRow Prior, decimal Burned, decimal NewBalance, string Source);

        /// <summary>
        /// The writes of <paramref name="held"/> at <paramref name="height"/>, one that burns (<see cref="HeldBurnNoOpOf"/> found no
        /// reason it does not), from its row, its account and the stake its bond holds here, as read: the row as marked, the amount
        /// burned, the balance after the debit and the digest source. Reads and writes nothing (PlanFaultIsNoOp). A row still owing a debit is this node's
        /// state (a write cut off), and is thrown as such.
        /// </summary>
        private static HeldBurnPlan PlanHeldBurn(SlashHeldBurn held, long height, ValidatorEvidenceRow row, AccountStateTrei? account, decimal stakeHeld)
        {
            PlanFaultForTests?.Invoke(held.OffenceKey);
            if (row.DebitPending) throw new NodeStateFaultException($"the held offence {row.Key} still owes a debit at its burn in block {height}");
            // The stake the bond holds here, a held offence's freeze included: the offenders a resume lists stay frozen through
            // its block (SlashingEvidence.HeldFreezes), and burn what the freeze kept.
            var burned = Math.Min(Math.Max(0M, account?.Balance ?? 0M), stakeHeld);
            var marked = CopyRow(row);
            marked.Burned = burned;
            marked.HeldBurnedAtHeight = height;
            marked.DebitPending = burned > 0M;
            marked.BalanceBeforeDebit = burned > 0M ? account!.Balance : 0M;
            marked.LastModifiedHeight = StateWriteContext.WriteHeight;
            var newBalance = burned > 0M ? account!.Balance - burned : 0M;
            return new HeldBurnPlan(marked, CopyRow(row), burned, newBalance, SlashResumes.HeldBurnSourceOf(row.Key));
        }

        private static bool ApplyHeldBurn(SlashHeldBurn held, long height, string? stateRoot, LiteDatabase d)
        {
            // Read: the rows the held burn names. A throw while reading is this node's own and flags the block.
            var read = Row(held.OffenceKey, d);
            var readBond = ValidatorBond.Row(held.Address, d);
            var account = StateData.GetSpecificAccountStateTrei(held.Address);
            void NoOpFrom(Exception ex)
            {
                MarkPlanRefused(read, height, d);
                LogUtility.Log($"Held burn of {held.OffenceKey} at block {height} changes nothing: its writes could not be worked out from its rows ({ex.GetType().Name}: {ex.Message}); every node reads the same.", "SlashingEvidence.ApplyResumes()");
            }
            // Plan, first whether it burns at all, then (reading the stake its bond holds here only for one that burns) its writes,
            // each from the values read alone (PlanFaultIsNoOp).
            string? why;
            try { why = HeldBurnNoOpOf(held, height, read, readBond); }
            catch (Exception ex) when (ex is not NodeStateFaultException && PlanFaultIsNoOp(height)) { NoOpFrom(ex); return false; }
            if (why != null)
            {
                LogUtility.Log($"Held burn of {held.OffenceKey} at block {height} changes nothing: {why}.", "SlashingEvidence.ApplyResumes()");
                return false;
            }
            var stakeHeld = ValidatorBond.StakeHeldAt(held.Address, height, d);
            HeldBurnPlan plan;
            try { plan = PlanHeldBurn(held, height, read!, account, stakeHeld); }
            catch (Exception ex) when (ex is not NodeStateFaultException && PlanFaultIsNoOp(height)) { NoOpFrom(ex); return false; }
            // Write: as planned. A throw from here on is this node's own and flags the block.
            var row = plan.Marked;
            var prior = plan.Prior;
            var burned = plan.Burned;
            var source = plan.Source;
            ValidatorBond.SlashMarkPrior priorBond = default;
            // One write, as an evidence's burn: the row marked burned here (owing its debit), the bond slashed at this block,
            // and the digest entry. The balance is in another database: debited after them, and a debit that fails takes them
            // off again. A node stopped in between completes the debit once from the row's two numbers (CompletePendingBurns).
            WriteTogether(d, new Action[]
            {
                () =>
                {
                    if (!Rows(d).Update(row) || Row(row.Key, d)?.HeldBurnedAtHeight != height) throw new NodeStateFaultException($"the held offence {row.Key} was not marked burned");
                },
                () => priorBond = ValidatorBond.MarkSlashed(held.Address, height, d),
                () => SlashDigest.Append(d, SlashDigest.HeldBurnKind, held.Address, height, burned, source),
            });
            if (burned > 0M)
            {
                StopAfterRowForTests?.Invoke();
                try
                {
                    account!.Balance = plan.NewBalance;
                    if (stateRoot != null) account.StateRoot = stateRoot;
                    var written = BurnDebitForTests?.Invoke(account) ?? StateData.GetAccountStateTrei().UpdateSafe(account);
                    if (!written) throw new NodeStateFaultException($"the balance of {held.Address} was not written");
                }
                catch (Exception debit)
                {
                    try
                    {
                        WriteTogether(d, new Action[]
                        {
                            () => { if (!Rows(d).Update(prior)) throw new NodeStateFaultException($"the held offence {prior.Key} was not put back"); },
                            () => ValidatorBond.UnmarkSlashed(held.Address, height, priorBond, d),
                            () => SlashDigest.Remove(d, source, height),
                        });
                    }
                    catch (Exception undo)
                    {
                        throw new NodeStateFaultException($"the held burn of {row.Key} in block {height}: its debit failed ({debit.Message}) and its writes could not be taken off ({undo.Message})", debit);
                    }
                    throw debit as NodeStateFaultException ?? new NodeStateFaultException($"the held burn of {row.Key} in block {height} burned nothing: {debit.Message}", debit);
                }
                StopAfterDebitForTests?.Invoke();
                MarkDebited(row.Key, d);
            }
            LogUtility.Log($"Resume in effect at block {height}: the held offence {row.Key} (recorded at block {row.RecordedAtHeight}) burned {burned} VFX from {held.Address} and ejected it.", "SlashingEvidence.ApplyResumes()");
            return true;
        }
    }
}
