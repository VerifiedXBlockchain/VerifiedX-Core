using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Two thirds of the electors say that the term of the committee in office ends with the block before
    /// <see cref="EndsAt"/>. It names a checkpoint every node holds, not the tip: the tip of a committee that goes on making
    /// blocks is another one by the time the signatures are together.
    /// </summary>
    public sealed class TermEndOrder
    {
        /// <summary>The height of the checkpoint it was signed at.</summary>
        public long Checkpoint { get; set; }
        /// <summary>The hash of the block there.</summary>
        public string CheckpointHash { get; set; } = "";
        /// <summary>The first block the committee no longer makes (<see cref="TermEnd.EndsAtFor"/>).</summary>
        public long EndsAt { get; set; }
        [JsonBound(ListSize.Validators)]
        public List<RecordSignature> Signatures { get; set; } = new();
    }

    /// <summary>
    /// The early end of a committee's term: the rules. A validator that holds the proof that the committee keeps finality
    /// standing still acknowledges it no more, and a committee that lost two thirds of the validators stands down; the chain stalls and
    /// the electors choose another (VreeElection). One that runs altered software goes on instead, and as its chain never
    /// stalls no election opens. Nor does one for a committee that makes each block just before an election would open: a term is counted
    /// in blocks, so it would sit for weeks. Nor for one that keeps a reserve account's CallBack() or Recover() out of blocks until the
    /// payment has settled, which is sooner than its term ends. Nor for one that dates its blocks hours back, though what waits for a time on the
    /// chain goes by those dates. So the electors end its term themselves, at a block that is still ahead: from there every
    /// node takes only a block that carries an election, the chain stands still for whoever holds the order, and the
    /// ordinary emergency election follows.
    ///
    /// <list type="bullet">
    /// <item><b>No new power.</b> The same two thirds of the same electors can replace a stalled committee today.</item>
    /// <item><b>No block means anything else.</b> The first block after the term carries an ordinary election and is valid by
    /// the rules every node has. An order decides which valid branch a node follows, as fork choice does; it is never read
    /// to judge what a block does.</item>
    /// <item><b>Sooner where the chain stalls sooner.</b> From the moment an order stands nothing the committee shows keeps the electors
    /// from replacing it (<see cref="IsReplaced"/>), so stopping short of the end puts nothing off.</item>
    /// <item><b>Never below a final block.</b> An order whose end is at or below one counts for nothing.</item>
    /// <item><b>Never for good.</b> A node that waited <see cref="WaitsSeconds"/> for the election gives the order up and follows the chain again.</item>
    /// </list>
    /// The network side is TermEndService.
    /// </summary>
    public static class TermEnd
    {
        /// <summary>How long a node waits at the end of a term for the election before it gives the order up.</summary>
        public const long WaitsSeconds = 1_800;
        /// <summary>The orders a node keeps, the newest: one it no longer needs itself is still served to a node that does.</summary>
        internal const int MostKept = 16;
        public const string Collection = "rsrv_term_end_orders";
        /// <summary>This node's own clock, in seconds: it only goes forward. Test seam.</summary>
        internal static Func<long> Seconds = () => Environment.TickCount64 / 1000;

        /// <summary>An order this node keeps.</summary>
        public sealed class KeptOrder
        {
            [LiteDB.BsonId] public string Id { get; set; } = "";
            public long Checkpoint { get; set; }
            /// <summary>This node follows the chain past the order: it waited for the election in vain, or the order came too late (<see cref="ComesTooLate"/>).</summary>
            public bool GivenUp { get; set; }
            public TermEndOrder Order { get; set; } = new();
        }

        /// <summary>Whether a term may be ended at a height (Globals.EarlyTermEndHeight).</summary>
        public static bool Active(long endsAt) => endsAt >= Globals.EarlyTermEndHeight;

        /// <summary>
        /// Where an order for a checkpoint ends the term: two checkpoints after the one it names has its votes. The signatures are
        /// asked for in the first one and a half (<see cref="SignRefusal"/>), so the order is with the nodes before the
        /// chain is there, and a node it reached later has a few blocks to take back, not a day's.
        /// </summary>
        public static long EndsAtFor(long checkpoint) => checkpoint + Globals.FinalityVoteDelayBlocks + 2 * Globals.FinalityEpochBlocks;

        /// <summary>
        /// How many blocks before the next committee takes over a term may be ended early at the latest. A node the order reached too late follows the committee until it goes over
        /// to the elected branch, and that it no longer does once the next committee began on its own. The blocks give it the time: those up to where an order is late, the
        /// stall an election opens at, two more rungs of it and one turn of asking for it.
        /// </summary>
        internal const long BlocksBeforeTheNext = 50;

        /// <summary>The last block a term may be ended before: <see cref="BlocksBeforeTheNext"/> before the committee drawn for its lapse takes over.</summary>
        private static long LatestEnd(CasterMembershipRecord term) => term.LapseHeight + VreeElection.HandoverBlocks - BlocksBeforeTheNext;

        /// <summary>The text an elector signs.</summary>
        public static string Text(long checkpoint, string checkpointHash) =>
            $"VFX_TERM_END_V1|{ConsensusMessageFormatter.ChainIdAt(checkpoint)}|{checkpoint}|{checkpointHash.ToLowerInvariant()}|{EndsAtFor(checkpoint)}";

        /// <summary>The term this chain's committee serves at a height, by the records its blocks carry; null where they do not say.</summary>
        private static CasterMembershipRecord? TermAt(long height) =>
            MembershipChain.RecordFor(height) is { } record ? VreeElection.TermOf(record, MembershipChain.BySeqAt(height)) : null;

        /// <summary>Whether the committee of the block after the tip is still in the term it was in at <paramref name="checkpoint"/>: no election, rotation or reset since.</summary>
        private static bool SameTerm(long checkpoint, long tip, out CasterMembershipRecord? term)
        {
            term = TermAt(checkpoint);
            return term != null && TermAt(tip + 1)?.RecordSeq == term.RecordSeq;
        }

        // ── The electors ────────────────────────────────────────────────────────────────────────

        /// <summary>Who signs an order for a checkpoint: the electors of an emergency election there, less those whose signature no longer counts.</summary>
        internal sealed record Electors(VreeElection.ElectionEpoch Epoch, HashSet<string> Counted);
        private sealed record KnownElectors((long Checkpoint, string Hash, long StateTakenBack) For, Electors Electors);
        private static KnownElectors[] _electors = Array.Empty<KnownElectors>();

        /// <summary>
        /// The electors at a checkpoint of this chain: the seats in force there less the committee that made it, as for an election at a
        /// stalled tip (VreeElection.EpochForStall). Null when this chain cannot say. The last few are kept, as every
        /// request and every order asks.
        /// </summary>
        internal static Electors? ElectorsAt(long checkpoint, string checkpointHash)
        {
            var key = (checkpoint, checkpointHash, StateData.TimesTakenBack);
            if (Array.Find(Volatile.Read(ref _electors), e => e.For == key) is { } known) return known.Electors;
            var committee = MembershipChain.RecordFor(checkpoint)?.Casters.Select(c => c.Address).ToHashSet(StringComparer.Ordinal);
            if (committee == null) return null;
            // Read aside: a checkpoint lies below the tip, and the registry's window would lose the tip's blocks to it.
            using var aside = Bitcoin.Services.VBTCValidatorRegistry.ReadingAside();
            var epoch = VreeElection.EpochForStall(checkpoint, checkpointHash, committee);
            if (epoch == null) return null;
            var electors = new Electors(epoch, VreeElection.SignersCounted(epoch, checkpoint + 1));
            Volatile.Write(ref _electors, _electors.Prepend(new KnownElectors(key, electors)).Take(4).ToArray());
            return electors;
        }

        // ── Signing ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A committee is slow when its last <see cref="SlowBlocks"/> blocks took this node more than <see cref="SlowSeconds"/> together, 72 seconds
        /// each where a block takes 12, with no one wait counted for more than <see cref="SlowestWaitSeconds"/>: two outages of any
        /// length among ordinary blocks stay below it, and a longer one is for an election to end, not for an order.
        /// </summary>
        internal const int SlowBlocks = 25;
        internal const long SlowSeconds = 1_800;
        internal const long SlowestWaitSeconds = VreeElection.CommitteeWordSeconds;

        /// <summary>How long the last <see cref="SlowBlocks"/> blocks took this node by its own clock, or null when it did not note when each of them came.</summary>
        internal static long? LastBlocksTook(long tip) => VreeElection.WaitedFor(tip - SlowBlocks, tip, SlowestWaitSeconds);

        /// <summary>
        /// How far back a committee may date its last <see cref="SlowBlocks"/> blocks, each of them. A block is dated no earlier than the one before it and
        /// no later than the clock, so to let a payment wait for less than its time a committee has to let the chain's dates stand for as long, block
        /// after block; one block dated right ends it. A block made ready before an outage and taken after it is dated back too, but it is one. No two blocks in
        /// a row, on any network, were dated more than two minutes before a transaction in them was sent.
        /// </summary>
        internal const long DatedBackSeconds = 3_600;

        /// <summary>
        /// A validator signs no checkpoint dated longer than this before it came (FinalityVoteService). Long enough that a committee whose checkpoints are not signed for it is
        /// always held to account: no block since the last checkpoint, at most twice <see cref="SlowBlocks"/> below, is dated later than this one, so either each was dated more than
        /// <see cref="DatedBackSeconds"/> before it came, or half of them took more than <see cref="SlowSeconds"/>.
        /// </summary>
        internal const long UnsignedSeconds = DatedBackSeconds + 2 * SlowSeconds;

        /// <summary>How far back each of the last <see cref="SlowBlocks"/> blocks was dated at the least as this node took it, or null when it did not note that of each of them.</summary>
        internal static long? LastBlocksDatedBack(long tip) => VreeElection.DatedBackBy(tip - SlowBlocks + 1, tip);

        /// <summary>
        /// Whether this node may still be taking blocks that were made while it was cut off: in the hour before the tip came it waited for one of them for twice as long
        /// as the committee's word can put an election off, or noted nothing for as long. No committee keeps the chain standing for that, except in the hour a term has for
        /// maintenance; and one that dates its blocks an hour back has made blocks for longer than that hour. The blocks of a branch this
        /// node left since count as taken.
        /// </summary>
        private static bool CatchesUp(long tip) => !VreeElection.FollowedFor(tip, DatedBackSeconds, 2 * SlowestWaitSeconds);

        /// <summary>
        /// What this node holds against the committee in office, for which its term may be ended, or null: that it keeps finality standing
        /// still (Finality.CommitteeStopsFinality), that it leaves a reserve's call out of blocks (<see cref="ReserveCallsLeftOut"/>), that it is slow, or
        /// that it dates its blocks far back. Slow is judged by when this node took the
        /// blocks, never by the times in them, which are the committee's word; dated back by the one against the other. Both only over blocks the committee
        /// made after another of its own: the wait for its first is that of the committee before and of the election. A node most of whose peers are further says
        /// nothing: one that falls behind waits longer for the blocks than the chain did, and takes them long after they were made. Of the dates neither does one
        /// that did not follow the chain through the last hour (<see cref="CatchesUp"/>), as its peers may have been cut off with it.
        /// </summary>
        /// <param name="term">The term the committee serves; read from the chain when not given.</param>
        internal static string? ProofAgainst(long tip, CasterMembershipRecord? term = null)
        {
            if (Finality.CommitteeStopsFinality(tip) is { } stops) return stops;
            if ((term ?? TermAt(tip + 1)) is not { } serving) return null;
            if (ReserveCallsLeftOut.Proof(serving.EffectiveFromHeight) is { } leavesOut) return leavesOut;
            if (tip - SlowBlocks < serving.EffectiveFromHeight) return null;
            var held = LastBlocksTook(tip) is long took && took > SlowSeconds ? $"its last {SlowBlocks} blocks took {took}s to come"
                : LastBlocksDatedBack(tip) is long back && back > DatedBackSeconds && !CatchesUp(tip) ? $"its last {SlowBlocks} blocks were each dated {back}s or more before they came" : null;
            return held == null || P2P.P2PClient.MayBeBehind(tip, SlowBlocks) ? null : held;
        }

        /// <summary>
        /// Why this validator does not sign the end of the term at <paramref name="checkpoint"/>, or null. It signs when it holds
        /// a proof against the committee in office (<see cref="ProofAgainst"/>), while the
        /// end is far enough ahead for the order to spread and far enough before the next committee takes over (<see cref="BlocksBeforeTheNext"/>). That one may be ratified
        /// by then: where the chain stops before the lapse the electors elect all the same (VreeElection.ViewAt). A signature given twice
        /// for one checkpoint is the same one, and those for two checkpoints do not contradict each other: the earlier end counts.
        /// </summary>
        internal static string? SignRefusal(long checkpoint, string self, out Electors? electors)
        {
            electors = null;
            var tip = Globals.LastBlock;
            if (tip == null || !Globals.IsChainSynced || Globals.IsResyncing || (Globals.IsBootstrapMode && ChainStands)) return "this node does not follow the chain";
            var endsAt = EndsAtFor(checkpoint);
            if (!Active(endsAt)) return "a term is not ended early at this height";
            if (checkpoint <= 0 || checkpoint % Globals.FinalityEpochBlocks != 0) return "no checkpoint";
            if (tip.Height < checkpoint + Globals.FinalityVoteDelayBlocks || tip.Height > checkpoint + Globals.FinalityVoteDelayBlocks + Globals.FinalityEpochBlocks * 3 / 2) return $"not signed at tip {tip.Height}";
            if (StateTreiStatusService.SlashDigestOutvoted() is { } outvoted) return $"this node was outvoted on the slashing digest: {outvoted}";
            if (Standing() != null) return "an order ends this term already";
            if (!SameTerm(checkpoint, tip.Height, out var term)) return "another committee is in office";
            if (endsAt > LatestEnd(term!)) return "the next committee takes over soon";
            if (ProofAgainst(tip.Height, term) == null) return "no proof against the committee";
            if (BlockchainData.GetBlockHashByHeight(checkpoint) is not { Length: > 0 } hash) return "the checkpoint is not held";
            electors = ElectorsAt(checkpoint, hash);
            if (electors == null || electors.Epoch.Dark) return "too few electors";
            return electors.Counted.Contains(self) ? null : "this validator is no elector";
        }

        /// <summary>
        /// Whether no block came for as long as a seed node takes for a chain that stopped. It reads that from the tip's date alone
        /// (Globals.IsChainStalledForBootstrap), which says so of a chain that goes on with its dates far back.
        /// </summary>
        private static bool ChainStands => VreeElection.StallSeconds() > Globals.BootstrapChainStallThresholdSeconds;

        // ── Judging ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Why an order is not one this node keeps, or null. Anyone may send one, so what costs least is looked at first: its shape
        /// and place on this chain, then whether every signer is a seat that signed it, up to the first that is not, and only
        /// then who the electors are.
        /// </summary>
        internal static string? Refusal(TermEndOrder? order)
        {
            if (order?.Signatures == null || string.IsNullOrEmpty(order.CheckpointHash)) return "no order";
            if (order.Checkpoint <= 0 || order.Checkpoint % Globals.FinalityEpochBlocks != 0 || order.EndsAt != EndsAtFor(order.Checkpoint)) return "it ends no term at a checkpoint";
            if (!Active(order.EndsAt)) return "a term is not ended early at this height";
            if (Math.Min(Globals.LastBlock?.Height ?? -1, StateData.StateAppliedThrough) < order.Checkpoint) return "its checkpoint is above this node's tip";
            if (!OnThisChain(order)) return "its checkpoint is another chain's";
            if (Finality.FinalThrough() is not long final || final >= order.EndsAt) return "a block at or above its end is final";
            if (TermAt(order.Checkpoint) is not { } term || order.EndsAt > LatestEnd(term)) return "the next committee takes over soon after its end";

            if (order.Signatures.Count < VreeElection.MinElectors) return "too few signatures";
            if (ValidatorSeats.SetInForceAt(order.Checkpoint) is not { } seats || order.Signatures.Count > seats.Members.Count) return "more signatures than seats";
            var text = Text(order.Checkpoint, order.CheckpointHash);
            var signers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in order.Signatures)
            {
                if (string.IsNullOrEmpty(s?.SignerAddress) || seats.Members.BinarySearch(s.SignerAddress, StringComparer.Ordinal) < 0 || !signers.Add(s.SignerAddress)) return "a signer is no seat, or named twice";
                if (!SignatureService.VerifySignature(s.SignerAddress, text, s.Signature ?? "")) return "a signature does not verify";
            }

            if (ElectorsAt(order.Checkpoint, order.CheckpointHash) is not { } electors || electors.Epoch.Dark) return "too few electors";
            if (signers.Count != electors.Epoch.RatifyNeeded) return $"{signers.Count} signatures, not {electors.Epoch.RatifyNeeded}";
            return signers.All(electors.Counted.Contains) ? null : "a signer is no elector";
        }

        private static bool OnThisChain(TermEndOrder order) =>
            string.Equals(BlockchainData.GetBlockHashByHeight(order.Checkpoint), order.CheckpointHash, StringComparison.OrdinalIgnoreCase);

        // ── The orders kept ─────────────────────────────────────────────────────────────────────

        private static readonly object Sync = new();
        /// <summary>The collection's rows; null until they are read.</summary>
        private static List<KeptOrder>? _kept;
        private static long _changes;
        private sealed record Found((long Height, string Hash, long Applied, long Changes) On, TermEndOrder? Order);
        private static Found? _found;

        private static LiteDB.ILiteCollection<KeptOrder>? Rows() => DbContext.DB_Config?.GetCollection<KeptOrder>(Collection);

        private static List<KeptOrder> KeptUnsafe() => _kept ??= Rows() is { } rows ? Readable(rows) : new List<KeptOrder>();

        /// <summary>
        /// The kept orders, but for one that cannot be read: it would hold up every block, as the orders are asked for at each. The peers
        /// that keep it bring it again, and it is then written in the place of this row. A store that cannot be read now is asked again.
        /// </summary>
        private static List<KeptOrder> Readable(LiteDB.ILiteCollection<KeptOrder> rows) => NodeStateFaultException.OnRead("the orders that end a committee's term", () =>
        {
            using var own = NodeStateFaultException.ReadingOwnRecord();
            var kept = new List<KeptOrder>();
            foreach (var id in DbContext.DB_Config!.GetCollection(Collection).Query().Select("$._id").ToEnumerable().Select(k => k["_id"]).ToList())
                try { if (rows.FindById(id) is { } row) kept.Add(row); }
                catch (Exception ex) when (StateData.IsRowUnreadable(ex))
                {
                    ErrorLogUtility.LogError($"The kept order {id} that ends a committee's term cannot be read and is left out: {ex.Message}", "TermEnd.Readable()");
                }
            return kept;
        });

        /// <summary>The orders this node keeps, the newest first.</summary>
        internal static List<KeptOrder> Kept()
        {
            lock (Sync) return KeptUnsafe().OrderByDescending(k => k.Checkpoint).ToList();
        }

        private static string IdOf(TermEndOrder order) => $"{order.Checkpoint}|{order.CheckpointHash.ToLowerInvariant()}";

        /// <summary>Whether an order for the same end is kept: another one says nothing new, whoever signed it.</summary>
        internal static bool Holds(TermEndOrder order)
        {
            lock (Sync) return KeptUnsafe().Any(k => k.Id == IdOf(order));
        }

        /// <summary>
        /// Whether an order comes too late for this node to go back by itself: further past the end than any reorganisation goes, on a chain where
        /// finality was not standing still at the end, or two thirds of the seats voted for a checkpoint past it. Then the electors did not have the order
        /// either. The committee can ask for the signatures itself in the moment it gives the proof, and show the order when it likes: every node would
        /// take back what was built since, and the seats, bound by votes from a checkpoint past the end, could finalize nothing on the branch elected
        /// there. The node keeps such an order as one it gave up: it follows its chain, and goes over when the electors did elect.
        /// </summary>
        private static bool ComesTooLate(TermEndOrder order)
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            return tip >= order.EndsAt + ForkChoiceUtility.MAX_REORG_DEPTH
                && ((Finality.LastFinal() is { } final && FinalityVote.EpochOf(order.EndsAt) - final.Epoch < Globals.FinalityCensorshipEpochs)
                    || (Finality.LastJustified() is { } justified && FinalityVote.HeightOf(justified.Epoch) >= order.EndsAt));
        }

        /// <summary>
        /// Judges an order and keeps it. It is on disk before it counts: a node that restarts at the end of the term must not
        /// follow the committee it no longer follows. True when it is kept and was not before.
        /// </summary>
        internal static bool Keep(TermEndOrder? order, out string refusal)
        {
            refusal = "";
            if (order != null && !string.IsNullOrEmpty(order.CheckpointHash) && Holds(order)) { refusal = "known"; return false; }
            if (Refusal(order) is { } not) { refusal = not; return false; }
            var late = ComesTooLate(order!);
            lock (Sync)
            {
                var kept = KeptUnsafe();
                if (kept.Any(k => k.Id == IdOf(order!))) { refusal = "known"; return false; }
                if (Rows() is not { } rows) { refusal = "the orders cannot be written"; return false; }
                var row = new KeptOrder { Id = IdOf(order!), Checkpoint = order!.Checkpoint, GivenUp = late, Order = order };
                rows.Upsert(row);
                kept.Add(row);
                foreach (var old in kept.OrderByDescending(k => k.Checkpoint).Skip(MostKept).ToList())
                {
                    rows.Delete(old.Id);
                    kept.Remove(old);
                }
                _changes++;
            }
            return true;
        }

        /// <summary>
        /// The order that ends the term of the committee in office on this node's chain, or null: of those that stand, the one that ends it
        /// first. One stands while its checkpoint is this chain's, nothing at or above its end is final, and the committee of the next
        /// block is the one it was signed against: a chain that carries the election has answered it. Asked for every block and
        /// probe, so the answer is kept until the tip or the orders change. Not one given while the store did not say what is final:
        /// then none stands for this caller, and the next one asks again.
        /// </summary>
        internal static TermEndOrder? Standing() => Standing(out _);

        /// <param name="known">False when this node could not read what is final, so the answer says nothing.</param>
        private static TermEndOrder? Standing(out bool known)
        {
            known = true;
            lock (Sync)
            {
                var kept = KeptUnsafe();
                if (kept.Count == 0 || Globals.LastBlock is not { } tip) return null;
                var on = (tip.Height, tip.Hash ?? "", StateData.StateAppliedThrough, _changes);
                if (_found is { } found && found.On == on) return found.Order;
                if (Finality.FinalThrough() is not long final) { known = false; return null; }
                var order = kept.Where(k => !k.GivenUp && Stands(k.Order, tip.Height, final)).OrderBy(k => k.Order.EndsAt).FirstOrDefault()?.Order;
                _found = new Found(on, order);
                return order;
            }
        }

        private static bool Stands(TermEndOrder order, long tip) => Finality.FinalThrough() is long final && Stands(order, tip, final);

        private static bool Stands(TermEndOrder order, long tip, long final) =>
            Active(order.EndsAt) && order.Checkpoint <= tip && OnThisChain(order) && final < order.EndsAt && SameTerm(order.Checkpoint, tip, out _);

        /// <summary>
        /// The kept orders against the committee this node's chain is still under, whether it follows them or gave them up: a branch
        /// that answers one with an election is the one to be on.
        /// </summary>
        internal static List<TermEndOrder> Unanswered()
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            return Kept().Select(k => k.Order).Where(o => Stands(o, tip)).ToList();
        }

        /// <summary>Since when this node waits at the end of a term; one clock over all orders, so that one after another never makes the wait longer.</summary>
        private static long? _waitingSince;

        /// <summary>
        /// Whether this node waits at the end of a term or past it. Looked at by whatever would take the next block, so that the
        /// wait ends whether or not the loops run (they stand still while a node that starts catches up): after <see cref="WaitsSeconds"/>
        /// it gives up every order that stands. All of them, as the next one would hold it a few blocks on for the same
        /// reason. The order the electors sign after that is a new one.
        /// </summary>
        /// <param name="most">How long it waits: less when it sees that no election can come (TermEndService.CannotElect).</param>
        internal static bool StillWaits(long most = WaitsSeconds)
        {
            lock (Sync)
            {
                if (!IsWaiting(out var known))
                {
                    if (known) _waitingSince = null; // or a store that is full now and then would make the wait longer
                    return false;
                }
                var now = Seconds();
                if (now - (_waitingSince ??= now) < most) return true;
                var tip = Globals.LastBlock?.Height ?? -1;
                foreach (var k in KeptUnsafe().Where(k => !k.GivenUp && Stands(k.Order, tip)))
                {
                    k.GivenUp = true;
                    Rows()?.Upsert(k);
                }
                _changes++;
                _waitingSince = null;
            }
            CasterLogUtility.Log($"TERM-END: no election came in {most}s; this node follows the chain again.", "VREE");
            return false;
        }

        // ── What an order changes ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Why this node does not take a block above its tip, or null: the term of the committee that made it ended before it, and
        /// it carries no election (or seed reset) that starts another. The block may be valid all the same: this chooses a
        /// branch, and blames nobody.
        /// </summary>
        internal static string? BlockRefusal(Block? block)
        {
            if (block == null || Standing() is not { } order || block.Height < order.EndsAt) return null;
            if (VreeElection.JudgeCarried(block) == VreeElection.CarriedVerdict.Valid) return null;
            if (Waiting && !StillWaits()) return null;
            return $"the committee's term ended before block {order.EndsAt} by order of the electors, and block {block.Height} carries no election";
        }

        /// <summary>Whether this node's tip is at the end of the term or past it: it takes no more of this committee's blocks, though its peers go on.</summary>
        internal static bool Waiting => IsWaiting(out _);

        private static bool IsWaiting(out bool known) => Standing(out known) is { } order && (Globals.LastBlock?.Height ?? -1) >= order.EndsAt - 1;

        /// <summary>
        /// Whether the committee that sits by <paramref name="record"/> makes no block at <paramref name="height"/> any more, as its term
        /// ended before. One elected (or put back by the seeds) at the end or after it does.
        /// </summary>
        internal static bool Ended(long height, CasterMembershipRecord? record) =>
            Standing() is { } order && height >= order.EndsAt && !StartsATermAfter(order, record);

        /// <summary>
        /// Whether the committee that sits by <paramref name="record"/> is the one the electors ended the term of, from the moment the
        /// order stands. It makes blocks up to the end, but no longer keeps the electors from replacing it: where the chain
        /// stalls before, they elect there. It could otherwise stop short of the end, or show the certificate of a last
        /// block it gives nobody, and no election would open.
        /// </summary>
        internal static bool IsReplaced(CasterMembershipRecord? record) => Standing() is { } order && !StartsATermAfter(order, record);

        private static bool StartsATermAfter(TermEndOrder order, CasterMembershipRecord? record) =>
            record != null && record.EffectiveFromHeight > order.Checkpoint && MembershipChain.IsCarriedType(record.ChangeType);

        /// <summary>The first block above a height that carried an election (or a seed reset) on this node's chain, or null.</summary>
        internal static long? ElectionAbove(long height) =>
            MembershipChain.ChainAt((Globals.LastBlock?.Height ?? -1) + 1)?.Find(r => r.EffectiveFromHeight > height && MembershipChain.IsCarriedType(r.ChangeType))?.EffectiveFromHeight;

        /// <summary>
        /// Whether the network may be on two branches by an order this node keeps, as nothing at or above its end is final: nodes on one
        /// are then no less honest for being behind those on the other.
        /// </summary>
        internal static bool BranchesMayDiffer
        {
            get
            {
                lock (Sync) if (KeptUnsafe().Count == 0) return false;
                return Finality.FinalThrough() is long final && Kept().Any(k => k.Order.EndsAt > final);
            }
        }

        internal static void ResetForTests()
        {
            lock (Sync) { _kept = null; _found = null; _changes = 0; _waitingSince = null; }
            Seconds = () => Environment.TickCount64 / 1000;
            _electors = Array.Empty<KnownElectors>();
        }
    }
}
