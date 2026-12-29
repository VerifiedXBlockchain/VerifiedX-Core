using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The evidence watcher (TM-S3): from <see cref="Globals.EvidenceRecordHeight"/> every node looks at the signed texts it
    /// sees (attestations kept by <see cref="ConsensusAttestationStore"/> or polled from peers by a certificate collector,
    /// the certificates of the blocks it adds, the election records it judges, from Globals.FinalityVoteHeight the finality
    /// votes it receives and those its blocks carry), keeps on disk the first texts of each signer
    /// at each height and each pair <see cref="SlashingEvidence.Check"/> would take, and sends the pair as evidence from this
    /// node's validator account, again every <see cref="ResubmitInterval"/> (plus a little), until the offence is recorded or
    /// its window has passed. Node-local and never a consensus input: what it keeps and sends is judged by every node as any
    /// evidence is. Below the evidence height it reads, keeps and sends nothing. It never keeps or sends a pair against this
    /// node's own key: each text it is shown goes first to <see cref="OwnKeyAlarm"/>, which silences the node instead.
    /// </summary>
    public static class EvidenceWatcher
    {
        /// <summary>One offence this node holds the two signed messages of, and what became of sending it.</summary>
        public sealed class WatchedPair
        {
            /// <summary>
            /// The offence (<see cref="SlashingEvidence.OffenceKey"/>), as the check keys it; an election's epoch hash in lower
            /// case (the table is read under any spelling of it).
            /// </summary>
            [BsonId] public string Key { get; set; } = "";
            public string Signer { get; set; } = "";
            public string Kind { get; set; } = "";
            /// <summary>The older message's height: the pair is dropped once it is outside the window.</summary>
            public long MessageHeight { get; set; }
            /// <summary>The newer message's height: no block below it takes the evidence, so it is not sent before.</summary>
            public long DueFromHeight { get; set; }
            /// <summary>The evidence as it is sent (Kind, Signer, A, B), written compactly.</summary>
            public string Evidence { get; set; } = "";
            public DateTime FoundUtc { get; set; }
            public DateTime? LastSubmittedUtc { get; set; }
            /// <summary>When it may be sent again: the interval and a random part of a quarter of it after the last send.</summary>
            public DateTime? NextSubmitUtc { get; set; }
            public int Submissions { get; set; }
            public string LastTransactionHash { get; set; } = "";
            public string LastRefusal { get; set; } = "";
            /// <summary>
            /// The chain holds the offence's row. The pair is kept until its window passes, unsent: a rollback that undoes the
            /// row makes it due again at once.
            /// </summary>
            public bool Recorded { get; set; }
        }

        /// <summary>One attestation text a signer signed at a height, kept so a later text there pairs with it, across restarts too.</summary>
        public sealed class WatchedText
        {
            /// <summary>The height, the signer and the text's own hash.</summary>
            [BsonId] public string Id { get; set; } = "";
            public string Signer { get; set; } = "";
            public long Height { get; set; }
            public string Text { get; set; } = "";
            public string Signature { get; set; } = "";
        }

        /// <summary>
        /// An elector's first signed election text for an epoch and rung, kept so a later record with another text pairs with
        /// it, across restarts too.
        /// </summary>
        public sealed class WatchedElection
        {
            /// <summary>The offence the pair would be (<see cref="SlashingEvidence.OffenceKey"/>): elector, epoch, rung.</summary>
            [BsonId] public string Key { get; set; } = "";
            public string Signer { get; set; } = "";
            /// <summary>The record's effective height: the text is forgotten once it is outside the window.</summary>
            public long EffectiveFromHeight { get; set; }
            /// <summary>The record's rung: at an elector's cap in an epoch, a lower rung takes the place of its highest (<see cref="MaxElectionRungsPerElector"/>).</summary>
            public int Rung { get; set; }
            /// <summary>The record ratified (two thirds of its electorate signed it), so its epoch opened whatever this node's blocks say.</summary>
            public bool Ratified { get; set; }
            /// <summary>Kept under the rule that a lone text's rung opened (none of an earlier version is): left until its window passes.</summary>
            public bool Judged { get; set; }
            /// <summary>The epoch's hash, as the key names it; empty for a text of an earlier version.</summary>
            public string Epoch { get; set; } = "";
            /// <summary>The room the store holds for the epoch: every rung it opened for every elector (<see cref="EpochRoom"/>), the most it was read as.</summary>
            public long EpochCap { get; set; }
            /// <summary>
            /// When the row was kept, as an ever-rising sequence (ticks, raised past the last one kept): in a full store the
            /// signer giving way gives up its most recently kept text first. A row kept before this field has none (the store
            /// reads a missing field as null) and counts as kept earliest.
            /// </summary>
            public long? KeptAt { get; set; }
            /// <summary>
            /// Kept on a reading this node could not decide (VreeElection.NeverOpenedRefusal's undecided: no usable arrival times
            /// of its own, and the block times read no such rung), and neither ratified nor read as opened since. Such a text is
            /// in its signer's own share of the undecided texts (<see cref="MaxUndecidedTextsPerSigner"/>), apart from the decided
            /// ones. A row kept before this field has none (the store reads a missing field as null) and is read as undecided.
            /// </summary>
            public bool? Undecided { get; set; }
            /// <summary>
            /// The record's sequence number, which with the next field tells the newer of two epochs. An undecided row kept before
            /// this field is given both from its record as the store opens (<see cref="BringToThisVersion"/>).
            /// </summary>
            public long? RecordSeq { get; set; }
            /// <summary>The record is of a rotation, not of an emergency election.</summary>
            public bool Rotation { get; set; }
            /// <summary>
            /// The block the epoch's hash is made from, of which this chain may since have another (<see cref="OfABranchLeft"/>). A row kept before
            /// this field has none: an emergency election's is the block before its effective height, a rotation's is not known.
            /// </summary>
            public long? EpochBlock { get; set; }
            /// <summary>The epoch's electors, for the room it holds once an undecided text's rung reads as opened (the most there can be in a row kept before this field).</summary>
            public int Electors { get; set; }

            // The texts come last: a row is stored in this order, and the store is counted from what is ahead of them (Tally).
            public string Signature { get; set; } = "";
            /// <summary>The text the signature was verified over.</summary>
            public string Payload { get; set; } = "";
            /// <summary>The record without signatures, as JSON, as the evidence carries it.</summary>
            public string Record { get; set; } = "";

            /// <summary>Whether the row counts as kept on an undecided reading (a row of an earlier version counts).</summary>
            [BsonIgnore] public bool IsUndecided => Undecided != false && !Ratified;
        }

        /// <summary>
        /// One finality vote this node saw (FinalityVote), kept so a later vote of the same voter that makes a double or a
        /// surround with it pairs with it, across restarts too. A vote keeps its text and signature while it is known from
        /// gossip alone or its carrying block could still be rolled back; once that block is final (Finality.IsFinal) or more
        /// than ForkChoiceUtility.MAX_REORG_DEPTH below the tip, and still carries it, it is kept as where it is (the block,
        /// the transaction, its place in the transaction's list) and its text is read back from the block.
        /// </summary>
        public sealed class WatchedFinalityVote
        {
            /// <summary>The voter, the target epoch and the text's own hash.</summary>
            [BsonId] public string Id { get; set; } = "";
            public string Voter { get; set; } = "";
            public long SourceEpoch { get; set; }
            public long TargetEpoch { get; set; }
            public string TextHash { get; set; } = "";
            /// <summary>The block that carried it, 0 while it is known from gossip alone.</summary>
            public long BlockHeight { get; set; }
            public string TransactionHash { get; set; } = "";
            /// <summary>The vote's place in its transaction's list of votes.</summary>
            public int Position { get; set; }
            /// <summary>The text and its signature; empty once its carrying block is final or deeper than a reorg reaches.</summary>
            public string Text { get; set; } = "";
            public string Signature { get; set; } = "";
            /// <summary>
            /// While a carried vote keeps its text: its carrying block's height, so the text is let go once that block is
            /// settled (indexed, so only those rows are read). 0 for a vote known from gossip alone, and once the text is let go.
            /// </summary>
            public long SettlesWithBlock { get; set; }
        }

        /// <summary>Kept in the node's config database, which no snapshot restore or rollback touches.</summary>
        public const string Collection = "evidence_watcher_pairs";
        public const string TextCollection = "evidence_watcher_texts";
        public const string ElectionCollection = "evidence_watcher_elections";
        public const string FinalityVoteCollection = "evidence_watcher_finality_votes";
        /// <summary>
        /// Pairs kept at once. A pair is two texts a bonded signer signed where it was seated, both verified, that the check
        /// would take, so only real offences fill it, at most <see cref="SlashingEvidence.MaxRowsPerSigner"/> per signer; this
        /// bounds the disk if many signers offend at once.
        /// </summary>
        public const int MaxPairs = 1_024;

        /// <summary>Test seam: a smaller <see cref="MaxPairs"/>.</summary>
        internal static int? MaxPairsForTests;
        private static int PairsCap => MaxPairsForTests ?? MaxPairs;
        /// <summary>
        /// Distinct texts kept per signer per height: <see cref="AttestationV2.MaxGaveUp"/> + 2. A given-up block's time is
        /// below the text naming it, so of two exempt texts only the later names the other, and in a set of pairwise exempt
        /// texts the latest names all the rest: an honest signer signs at most MaxGaveUp + 1 texts at a height (the guard's
        /// cap), and the disk keeps every one of them. A later text that conflicts with any of them then pairs with one kept,
        /// after a restart too. Of MaxGaveUp + 2 texts at least two are not exempt, and were compared when the later of them
        /// arrived (both kept): an offence held, or two texts for one block. Past that the signer is no honest one, and
        /// keeping more would only let it fill the disk.
        /// </summary>
        public const int MaxTextsPerSigner = AttestationV2.MaxGaveUp + 2;
        /// <summary>
        /// Texts kept per height: <see cref="MaxTextsPerSigner"/> for each caster the attestation store keeps there
        /// (<see cref="ConsensusAttestationStore.MaxPerHeight"/>). Only verified texts of bonded signers naming this chain
        /// are kept, nothing outside the window: at most 72 × the window (14,400 heights on mainnet) rows, about 5 per height
        /// in practice (one per committee member).
        /// </summary>
        public const int MaxTextsPerHeight = MaxTextsPerSigner * ConsensusAttestationStore.MaxPerHeight;
        /// <summary>
        /// First election texts kept on disk, one per elector, epoch and rung, inside the window, a lone one only for a rung
        /// that opened (<see cref="SawElectionRecord"/>): every row is a rung an elector could sign, so an elector holds at most
        /// the rungs the chain's stalls opened, and no cap of its own keeps any of them out. The store holds at least this many,
        /// and the room of every epoch it holds texts of, added up (<see cref="EpochRoom"/>: every rung the epoch opened for
        /// every elector of it, the most it was read as), so the texts of every stall in the window fit, whatever text comes
        /// next. Only when it is full does a text take another's place: another signer holding more texts than the text's
        /// signer would with it gives up one of its own (<see cref="GivingWay"/>), and otherwise the text is not kept. A signer
        /// never pushes out a text of its own, and one elector's texts never push out another's while it holds as many.
        /// This is the size for decided texts. Lone texts whose rung this node cannot tell to have opened are held apart, in
        /// shares of their own (<see cref="MaxUndecidedTextsPerSigner"/>): neither kind ever takes the place of the other.
        /// </summary>
        public const int MaxElectionTexts = 4_096;

        /// <summary>The least room the store holds for each elector of an epoch (below Globals.SeatRolesHeight every eligible validator is one).</summary>
        public const int ElectionTextsPerElector = 8;

        /// <summary>
        /// The most rungs of one epoch kept for one elector, and the most room an epoch holds for each of its electors. Past it
        /// an elector's text for that epoch is compared with the one held for its rung, so a second text whose first is held
        /// still pairs; a text for a lower rung takes the place of the elector's highest held rung there that is at least this
        /// cap and did not ratify, and otherwise is not kept, as past <see cref="MaxFinalityVotes"/>: higher rungs of one
        /// elector do not grow the store. A held text below this cap, or a ratified one, is never removed. So a pair at a rung
        /// below this cap is lost only when its first text arrives while the elector already holds this many rungs of the
        /// epoch with none at or above the cap left unratified, that is only while it holds ratified texts at or above the cap,
        /// at most one lower rung for each. This rule is the elector's own, per epoch, and never changes the row count; the store-wide rule
        /// for a full store (<see cref="GivingWay"/>) is asked only when a text would add a row. A rung opens every minute after
        /// five of stall, so this is over an hour of stall.
        /// </summary>
        public const int MaxElectionRungsPerElector = 64;

        /// <summary>
        /// Undecided texts (<see cref="WatchedElection.IsUndecided"/>) kept for one signer: every rung below
        /// <see cref="MaxElectionRungsPerElector"/> of its newest epoch. In a full share the text that gives way is of the
        /// signer's oldest epoch, its highest rung first, for one of a newer epoch; and within one epoch, as among the decided
        /// ones, only an unratified rung at the cap or above gives way, to a lower one. So whatever a signer signs for older
        /// epochs or for other rungs of the same one, before or after, its first text for a rung below the cap of the newest
        /// epoch it signed is held when its second comes. A text whose rung reads as opened by the time it would give way goes
        /// to the decided ones instead (<see cref="MoveIfOpened"/>). No signer's text takes the place of another's.
        /// </summary>
        public const int MaxUndecidedTextsPerSigner = MaxElectionRungsPerElector;

        /// <summary>
        /// Undecided texts kept in all: a full share for as many signers as an epoch can have electors (32,768). Past it, that is
        /// only once more signers than that hold some inside one window, a text that would add a row is compared but not kept.
        /// </summary>
        public const int MaxUndecidedTexts = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants * MaxUndecidedTextsPerSigner;

        /// <summary>Election texts that left the window deleted in one hold of the store's lock.</summary>
        internal const int ElectionTextsPrunedAtOnce = 500;

        /// <summary>Test seam: a smaller <see cref="MaxUndecidedTexts"/>.</summary>
        internal static int? MaxUndecidedTextsForTests;

        /// <summary>
        /// The most the store holds above its least size, whatever the epochs it holds texts of: every elector an epoch can
        /// have (FrostDkgAttestation.MaxParticipants) at <see cref="MaxElectionRungsPerElector"/> each (32,768).
        /// </summary>
        public const long MaxElectionTextsAboveFloor = (long)VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants * MaxElectionRungsPerElector;

        /// <summary>Test seams: a whole store of this size; a smaller least size than <see cref="MaxElectionTexts"/>.</summary>
        internal static int? MaxElectionTextsForTests, ElectionTextsFloorForTests;

        /// <summary>The room the store holds for an epoch with <paramref name="electors"/> electors whose rungs up to <paramref name="openRung"/> opened.</summary>
        private static long EpochRoom(int electors, int openRung) =>
            (long)electors * Math.Min(MaxElectionRungsPerElector, Math.Max(ElectionTextsPerElector, openRung + 2));

        /// <summary>
        /// The store's size: its least, or the room of the epochs it holds texts of, added up, with <paramref name="more"/> for a
        /// new one, never more than <see cref="MaxElectionTextsAboveFloor"/> above its least.
        /// </summary>
        private static long ElectionTextsCap(ElectionTally tally, long more = 0)
        {
            if (MaxElectionTextsForTests is { } whole) return whole;
            long floor = ElectionTextsFloorForTests ?? MaxElectionTexts;
            return Math.Max(floor, Math.Min(tally.Room + more, floor + MaxElectionTextsAboveFloor));
        }

        /// <summary>The most voters a finality link has: P is at most this many seats (ValidatorSeats.MaxSeats as released).</summary>
        public const int MaxFinalityVoters = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants;
        /// <summary>
        /// Distinct finality vote texts kept per voter per target epoch: the first two, carried or seen in gossip. Two are a
        /// double vote already; a third adds no offence the two do not.
        /// </summary>
        public const int MaxFinalityTextsPerVoterEpoch = 2;
        /// <summary>The target epochs whose checkpoints lie inside the window: Globals.SigningRecordBlocks / E, and one for the edge (289 on mainnet).</summary>
        public static long FinalityWindowEpochs => Globals.FinalityEpochBlocks > 0 ? SlashingEvidence.WindowBlocks / Globals.FinalityEpochBlocks + 1 : 0;
        /// <summary>
        /// Finality votes kept on disk at once: <see cref="MaxFinalityVoters"/> voters, <see cref="MaxFinalityTextsPerVoterEpoch"/>
        /// texts each, for every target epoch in the window (295,936 rows on mainnet; an honest network keeps one carried vote
        /// per voter per epoch, half of it). The overflow rule: past it a vote is still compared with those kept, so it can
        /// complete a pair, but it is not kept itself until the window has passed older votes (<see cref="Prune"/>); only
        /// votes a block carried or a voter of the link signed (FinalityVotePool.Receive) are kept, so only voters fill it.
        /// </summary>
        public static long MaxFinalityVotes => MaxFinalityVotesForTests ?? MaxFinalityVoters * MaxFinalityTextsPerVoterEpoch * FinalityWindowEpochs;

        /// <summary>Test seam: a smaller <see cref="MaxFinalityVotes"/>.</summary>
        internal static long? MaxFinalityVotesForTests;
        /// <summary>Same-block alarms remembered (so each is counted once) inside the window; past it, a new one is not raised.</summary>
        public const int MaxAlarms = 4_096;
        public static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);
        /// <summary>
        /// Due pairs a tick tries before it gives up until the next: a pair the check refuses for now waits its interval
        /// again, and the tick tries the next, until one is sent or the mempool refuses one.
        /// </summary>
        public const int MaxTriedPerTick = 8;
        /// <summary>
        /// Certificate entries verified for one block (<see cref="SawBlock"/>): the entries a staged certificate keeps
        /// (BlockStaging.MaxCertificateEntries).
        /// </summary>
        public const int MaxCertificateVerifies = BlockStaging.MaxCertificateEntries;

        private static readonly object PairLock = new();
        private static readonly object TextLock = new();
        private static readonly object ElectionLock = new();
        private static readonly object FinalityLock = new();
        private static long _finalityVotesNotKept;
        /// <summary>The rows of the finality store, counted once when it is opened and kept with every insert and delete.</summary>
        private static long _finalityVotesHeld;
        private static long _sameHashAlarms, _pairsFound, _submissions;
        /// <summary>The pairs held of signers slashed as of the next block, as last counted, and the tip it was counted at (-1: not yet).</summary>
        private static long _pairsOfSlashed, _pairsOfSlashedCountedAt = -1;
        private static readonly HashSet<string> AlarmsRaised = new(StringComparer.Ordinal);

        private static ILiteCollection<WatchedPair>? Pairs() => DbContext.DB_Config?.GetCollection<WatchedPair>(Collection);

        private static LiteDatabase? _electionsIndexedIn;
        private static LiteDatabase? _electionsReconciledIn;

        /// <summary>
        /// Where a decided row stands in the order a signer gives way in (<see cref="GivingWay"/>): texts that did not ratify
        /// first, then ratified ones; within each, the most recently kept first (a row kept before
        /// <see cref="WatchedElection.KeptAt"/> counts as kept earliest), then the oldest epoch, then the highest rung.
        /// </summary>
        internal readonly record struct GiveWayPlace(bool Ratified, long KeptAt, long Height, int Rung, string Key)
        {
            public static GiveWayPlace Of(WatchedElection r) => new(r.Ratified, r.KeptAt ?? long.MinValue, r.EffectiveFromHeight, r.Rung, r.Key);
        }

        /// <summary>
        /// How new an epoch is: by the sequence number of the record it would add to the chain's, then a rotation before an
        /// emergency election (where the chain takes a rotation's text at all, the rotation is the election honest electors
        /// sign, and it stays that until one is in force, at whatever height), then by the effective height.
        /// </summary>
        internal readonly record struct EpochAge(long RecordSeq, bool Rotation, long Height) : IComparable<EpochAge>
        {
            public static EpochAge Of(WatchedElection r) => new(r.RecordSeq ?? long.MinValue, r.Rotation, r.EffectiveFromHeight);
            public int CompareTo(EpochAge o)
            {
                var c = RecordSeq.CompareTo(o.RecordSeq);
                if (c == 0) c = Rotation.CompareTo(o.Rotation);
                return c != 0 ? c : Height.CompareTo(o.Height);
            }
        }

        /// <summary>One of a signer's undecided rows, as its share is judged by (<see cref="ElectionTally.UndecidedInOrder"/>).</summary>
        internal readonly record struct UndecidedPlace(string Key, string Epoch, EpochAge Age, int Rung, long? EpochBlock = null)
        {
            public static UndecidedPlace Of(WatchedElection r) => new(r.Key, r.Epoch ?? "", EpochAge.Of(r), r.Rung, r.EpochBlock ?? (r.Rotation ? null : r.EffectiveFromHeight - 1));
        }

        private sealed class GiveWayOrder : IComparer<GiveWayPlace>
        {
            public static readonly GiveWayOrder Instance = new();
            public int Compare(GiveWayPlace a, GiveWayPlace b)
            {
                var c = a.Ratified.CompareTo(b.Ratified);
                if (c == 0) c = b.KeptAt.CompareTo(a.KeptAt);
                if (c == 0) c = a.Height.CompareTo(b.Height);
                if (c == 0) c = b.Rung.CompareTo(a.Rung);
                return c != 0 ? c : string.CompareOrdinal(a.Key, b.Key);
            }
        }

        /// <summary>
        /// What the election store holds, counted once as it opens and kept with every insert, delete and change of a row's
        /// standing (under <see cref="ElectionLock"/>): of the decided rows, those of each signer, and of each epoch with the room
        /// it holds for that epoch; and, so that no text reads a signer's rows whole, each signer's rows in the order it gives
        /// way in and each signer's rungs in each epoch. The undecided rows are counted apart, each signer's share. Null until counted.
        /// </summary>
        private sealed class ElectionTally
        {
            public readonly Dictionary<string, int> Signers = new(StringComparer.Ordinal);
            public readonly Dictionary<string, (long Cap, int Rows)> Epochs = new(StringComparer.Ordinal);
            /// <summary>The rows of each signer in each epoch (<see cref="RowsOf"/>).</summary>
            private readonly Dictionary<(string Signer, string Epoch), int> _signerEpochs = new();
            public int Rows;
            public long Room;
            /// <summary>The highest <see cref="WatchedElection.KeptAt"/> held or given out.</summary>
            public long LastKeptAt;

            /// <summary>The next <see cref="WatchedElection.KeptAt"/>: the clock's ticks, or one past the last, whichever is later.</summary>
            public long NextKeptAt() => LastKeptAt = Math.Max(DateTime.UtcNow.Ticks, LastKeptAt + 1);

            public int RowsOf(string signer, string epoch) => _signerEpochs.TryGetValue((signer, epoch), out var n) ? n : 0;

            private readonly Dictionary<string, SortedSet<GiveWayPlace>> _places = new(StringComparer.Ordinal);
            private readonly Dictionary<string, GiveWayPlace> _placeOf = new(StringComparer.Ordinal);
            private readonly Dictionary<(string Signer, string Epoch), Dictionary<string, (int Rung, bool Ratified)>> _rungs = new();

            /// <summary>Each signer's undecided rows, at most <see cref="MaxUndecidedTextsPerSigner"/> of them, and all of them counted.</summary>
            private readonly Dictionary<string, Dictionary<string, UndecidedPlace>> _undecided = new(StringComparer.Ordinal);
            public int UndecidedRows;

            /// <summary>A row was kept.</summary>
            public void Add(WatchedElection row, long cap)
            {
                if (row.IsUndecided)
                {
                    if (!_undecided.TryGetValue(row.Signer ?? "", out var share)) _undecided[row.Signer ?? ""] = share = new Dictionary<string, UndecidedPlace>(StringComparer.Ordinal);
                    share[row.Key] = UndecidedPlace.Of(row);
                    UndecidedRows++;
                    return;
                }
                Add(row.Signer ?? "", row.Epoch ?? "", cap);
                Place(row);
            }

            /// <summary>A row was deleted.</summary>
            public void Remove(WatchedElection row)
            {
                if (RemoveUndecided(row.Signer ?? "", row.Key)) return;
                Remove(row.Signer ?? "", row.Epoch ?? "");
                Unplace(row.Key, row.Signer ?? "", row.Epoch ?? "");
            }

            /// <summary>An undecided row was deleted, or is a decided one from now on; false when none is held under that key.</summary>
            public bool RemoveUndecided(string signer, string key)
            {
                if (!_undecided.TryGetValue(signer, out var share) || !share.Remove(key)) return false;
                if (share.Count == 0) _undecided.Remove(signer);
                UndecidedRows--;
                return true;
            }

            public int UndecidedOf(string signer) => _undecided.TryGetValue(signer, out var share) ? share.Count : 0;

            /// <summary>The signers holding more undecided rows than a share (an earlier version kept them without one).</summary>
            public List<string> OverTheirShare() => _undecided.Where(s => s.Value.Count > MaxUndecidedTextsPerSigner).Select(s => s.Key).ToList();

            /// <summary>
            /// <paramref name="signer"/>'s undecided rows, the first to give way first: the oldest epoch's, its highest rung first.
            /// An epoch is as new as the newest text of it held, with the one of <paramref name="coming"/>, the text a place is
            /// asked for; of two epochs as new, the other one than the coming text's is the older (a block of another branch).
            /// </summary>
            public List<UndecidedPlace> UndecidedInOrder(string signer, UndecidedPlace? coming, out Dictionary<string, EpochAge> ages)
            {
                ages = new Dictionary<string, EpochAge>(StringComparer.Ordinal);
                if (coming is { } c) ages[c.Epoch] = c.Age;
                if (!_undecided.TryGetValue(signer, out var share)) return new List<UndecidedPlace>();
                foreach (var row in share.Values)
                    if (!ages.TryGetValue(row.Epoch, out var age) || row.Age.CompareTo(age) > 0) ages[row.Epoch] = row.Age;
                var of = ages;
                return share.Values.OrderBy(r => of[r.Epoch]).ThenBy(r => r.Epoch == coming?.Epoch).ThenBy(r => r.Epoch, StringComparer.Ordinal)
                    .ThenByDescending(r => r.Rung).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
            }

            /// <summary>
            /// Which of <paramref name="signer"/>'s undecided rows gives way to its text <paramref name="coming"/> in a full share
            /// (<see cref="MaxUndecidedTextsPerSigner"/>), or null when the text is not kept.
            /// </summary>
            public UndecidedPlace? GivesWayTo(string signer, UndecidedPlace coming)
            {
                var rows = UndecidedInOrder(signer, coming, out var ages);
                if (rows.Count == 0) return null;
                var first = rows[0];
                if (first.Epoch != coming.Epoch) return ages[first.Epoch].CompareTo(ages[coming.Epoch]) <= 0 ? first : null;
                return first.Rung >= MaxElectionRungsPerElector && first.Rung > coming.Rung ? first : null;
            }

            /// <summary>A decided row's standing changed (it ratified).</summary>
            public void Restand(WatchedElection row)
            {
                Unplace(row.Key, row.Signer ?? "", row.Epoch ?? "");
                Place(row);
            }

            private void Place(WatchedElection row)
            {
                var (signer, epoch) = (row.Signer ?? "", row.Epoch ?? "");
                var place = GiveWayPlace.Of(row);
                _placeOf[row.Key] = place;
                if (!_places.TryGetValue(signer, out var set)) _places[signer] = set = new SortedSet<GiveWayPlace>(GiveWayOrder.Instance);
                set.Add(place);
                if (!_rungs.TryGetValue((signer, epoch), out var rungs)) _rungs[(signer, epoch)] = rungs = new Dictionary<string, (int, bool)>(StringComparer.Ordinal);
                rungs[row.Key] = (row.Rung, row.Ratified);
            }

            private void Unplace(string key, string signer, string epoch)
            {
                if (_placeOf.Remove(key, out var place) && _places.TryGetValue(signer, out var set) && set.Remove(place) && set.Count == 0) _places.Remove(signer);
                if (_rungs.TryGetValue((signer, epoch), out var rungs) && rungs.Remove(key) && rungs.Count == 0) _rungs.Remove((signer, epoch));
            }

            /// <summary>The key of <paramref name="signer"/>'s decided row that gives way first, or null.</summary>
            public string? FirstToGiveWay(string signer) => _places.TryGetValue(signer, out var set) && set.Count > 0 ? set.Min.Key : null;

            /// <summary>The key of <paramref name="signer"/>'s highest decided but unratified rung in <paramref name="epoch"/> at or above <paramref name="atLeast"/>, or null.</summary>
            public string? HighestUnratifiedRung(string signer, string epoch, int atLeast)
            {
                if (!_rungs.TryGetValue((signer, epoch), out var rungs)) return null;
                string? key = null;
                var best = int.MinValue;
                foreach (var (k, (rung, ratified)) in rungs)
                    if (!ratified && rung >= atLeast && (rung > best || (rung == best && string.CompareOrdinal(k, key) < 0))) (key, best) = (k, rung);
                return key;
            }

            private void Add(string signer, string epoch, long cap)
            {
                Signers[signer] = Signers.TryGetValue(signer, out var n) ? n + 1 : 1;
                _signerEpochs[(signer, epoch)] = RowsOf(signer, epoch) + 1;
                var e = Epochs.TryGetValue(epoch, out var held) ? held : (Cap: 0L, Rows: 0);
                if (cap > e.Cap) Room += cap - e.Cap;
                Epochs[epoch] = (Math.Max(e.Cap, cap), e.Rows + 1);
                Rows++;
            }

            private void Remove(string signer, string epoch)
            {
                if (Signers.TryGetValue(signer, out var n)) { if (n <= 1) Signers.Remove(signer); else Signers[signer] = n - 1; }
                var inEpoch = RowsOf(signer, epoch);
                if (inEpoch <= 1) _signerEpochs.Remove((signer, epoch)); else _signerEpochs[(signer, epoch)] = inEpoch - 1;
                if (Epochs.TryGetValue(epoch, out var e))
                {
                    if (e.Rows <= 1) { Epochs.Remove(epoch); Room -= e.Cap; }
                    else Epochs[epoch] = (e.Cap, e.Rows - 1);
                }
                Rows--;
            }

            /// <summary>The keys of every decided row of <paramref name="epoch"/>.</summary>
            public List<string> KeysOf(string epoch) => _rungs.Where(r => r.Key.Epoch == epoch).SelectMany(r => r.Value.Keys).ToList();

            /// <summary>Whether <paramref name="cap"/> is more room than an epoch held here holds.</summary>
            public bool Raises(string epoch, long cap) => Epochs.TryGetValue(epoch, out var e) && cap > e.Cap;

            /// <summary>An epoch read as having opened more rungs than before holds more room from now on.</summary>
            public void Raise(string epoch, long cap)
            {
                if (!Raises(epoch, cap)) return;
                var e = Epochs[epoch];
                Room += cap - e.Cap;
                Epochs[epoch] = (cap, e.Rows);
            }
        }

        private static ElectionTally? _tally;

        /// <summary>All of a row but its texts, which are nearly all of its size: what the store is counted, opened and pruned by. A field an earlier version did not write reads as null.</summary>
        private static readonly BsonExpression CountedFields = BsonExpression.Create("{" + string.Join(", ", new[]
        {
            nameof(WatchedElection.Signer), nameof(WatchedElection.EffectiveFromHeight), nameof(WatchedElection.Rung), nameof(WatchedElection.Ratified), nameof(WatchedElection.Epoch),
            nameof(WatchedElection.EpochCap), nameof(WatchedElection.KeptAt), nameof(WatchedElection.Undecided), nameof(WatchedElection.RecordSeq), nameof(WatchedElection.Rotation), nameof(WatchedElection.Judged), nameof(WatchedElection.EpochBlock),
        }.Select(f => $"{f}: $.{f}").Prepend("_id: $._id")) + "}");

        private static WatchedElection CountedRow(BsonDocument d)
        {
            static long? Number(BsonValue v) => v.IsNumber ? v.AsInt64 : null;
            static bool? Flag(BsonValue v) => v.IsBoolean ? v.AsBoolean : null;
            static string Name(BsonValue v) => v.IsString ? v.AsString : "";
            return new WatchedElection
            {
                Key = Name(d["_id"]), Signer = Name(d[nameof(WatchedElection.Signer)]), EffectiveFromHeight = Number(d[nameof(WatchedElection.EffectiveFromHeight)]) ?? 0,
                Rung = (int)(Number(d[nameof(WatchedElection.Rung)]) ?? 0), Ratified = Flag(d[nameof(WatchedElection.Ratified)]) == true, Epoch = Name(d[nameof(WatchedElection.Epoch)]),
                EpochCap = Number(d[nameof(WatchedElection.EpochCap)]) ?? 0, KeptAt = Number(d[nameof(WatchedElection.KeptAt)]), Undecided = Flag(d[nameof(WatchedElection.Undecided)]),
                RecordSeq = Number(d[nameof(WatchedElection.RecordSeq)]), Rotation = Flag(d[nameof(WatchedElection.Rotation)]) == true, Judged = Flag(d[nameof(WatchedElection.Judged)]) == true,
                EpochBlock = Number(d[nameof(WatchedElection.EpochBlock)]),
            };
        }

        private static ElectionTally Tally(ILiteCollection<WatchedElection> elections)
        {
            if (_tally != null) return _tally;
            var tally = new ElectionTally();
            // A text of an earlier version names no epoch (and the store reads an empty one back as none): its own group, no room.
            // The rows are read up to the texts themselves, which are nearly all of their size and come last.
            var counted = 0;
            foreach (var row in elections.Query().Select(CountedFields).ToEnumerable().Select(CountedRow))
            {
                counted++;
                tally.Add(row, row.EpochCap);
                if (row.KeptAt is { } kept && kept > tally.LastKeptAt) tally.LastKeptAt = kept;
            }
            Interlocked.Add(ref _electionRowsRead, counted);
            // An earlier version held no signer to a share: what is over one goes now, once, so every share is one from here on. A
            // text whose rung reads as opened by now goes to the decided ones, as when it gives way to a new text.
            foreach (var signer in tally.OverTheirShare())
                foreach (var row in tally.UndecidedInOrder(signer, null, out _).Take(tally.UndecidedOf(signer) - MaxUndecidedTextsPerSigner))
                    LetGo(elections, tally, signer, row.Key);
            return _tally = tally;
        }

        /// <summary>
        /// Once a process, as the store opens: what an earlier version left is brought to this one's rules. A text it kept (none was
        /// judged by the rule that a lone text's rung opened) for a block this chain has since moved through without a stall, or for
        /// a rung that block's stall never opened (VreeElection.NeverOpenedRefusal), is dropped, as it is not kept now. Texts kept
        /// under that rule are left until their window passes: their second text may still come, whatever the blocks read now. So
        /// are texts of a record that ratified, and texts for the tip's block or later (after a restart nothing says when the tip
        /// arrived). An undecided text without the fields its signer's share is ordered by is given them from its record.
        /// Only those rows are read whole, one at a time: the store can hold more than a node has memory for.
        /// </summary>
        private static void BringToThisVersion(ILiteCollection<WatchedElection> elections)
        {
            try
            {
                var tip = Globals.LastBlock.Height;
                var dropped = 0;
                lock (ElectionLock)
                {
                    // Judged is read here, not in the query: a row an earlier version kept has no such field, which a query reads as
                    // null and never as false.
                    static bool Unjudged(WatchedElection x, long tip) => !x.Judged && x.EffectiveFromHeight < tip;
                    var left = elections.Query().Select(CountedFields).ToEnumerable().Select(CountedRow)
                        .Where(x => !x.Ratified && (Unjudged(x, tip) || (x.IsUndecided && x.RecordSeq == null))).Select(x => x.Key).ToList();
                    foreach (var key in left)
                    {
                        if (elections.FindById(key) is not { } row) continue;
                        CasterMembershipRecord? record;
                        try { record = BoundedJson.Parse(row.Record, BoundedJson.ValidatorApi, typeof(SlashingEvidence.EvidenceRecordShape)).ToObject<CasterMembershipRecord>(); }
                        catch (Exception) { record = null; }   // a row that does not read back makes no pair either
                        if (Unjudged(row, tip) && (record == null || VreeElection.NeverOpenedRefusal(record) != null))
                        {
                            elections.Delete(key);
                            dropped++;
                        }
                        else if (record != null && row.IsUndecided && row.RecordSeq == null)
                        {
                            (row.RecordSeq, row.Rotation) = (record.RecordSeq, record.ChangeType == VreeElection.ScheduledRotationChangeType);
                            if (string.IsNullOrEmpty(row.Epoch)) row.Epoch = ConsensusMessageFormatter.NormalizeHash(record.EpochHash);
                            // Nor does it say how many electors the epoch has: the most there can be, so that the text has room among
                            // the decided ones once its rung reads as opened.
                            row.Electors = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants;
                            elections.Update(row);
                        }
                    }
                    if (left.Count > 0) _tally = null;   // counted from the rows as they are now
                }
                if (dropped > 0) LogUtility.Log($"Election texts for rungs that never opened dropped: {dropped}.", "EvidenceWatcher.BringToThisVersion()");
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading the election texts kept: {ex.Message}", "EvidenceWatcher.BringToThisVersion()"); }
        }

        private static ILiteCollection<WatchedElection>? Elections()
        {
            var db = DbContext.DB_Config;
            if (db == null) return null;
            var elections = db.GetCollection<WatchedElection>(ElectionCollection);
            if (!ReferenceEquals(_electionsIndexedIn, db))
            {
                elections.EnsureIndex(x => x.EffectiveFromHeight);
                elections.EnsureIndex(x => x.Signer);
                elections.EnsureIndex(x => x.Epoch);
                _electionsIndexedIn = db;
                _tally = null;
            }
            if (!ReferenceEquals(_electionsReconciledIn, db) && Globals.LastBlock is { Height: >= 0 })
                lock (ElectionLock) // whoever finds it done counts the rows only after it
                    if (!ReferenceEquals(_electionsReconciledIn, db))
                    {
                        _electionsReconciledIn = db;
                        BringToThisVersion(elections);
                    }
            return elections;
        }

        /// <summary>Whether the store holds <paramref name="signer"/>'s first text for the epoch and rung (VreeElection.IncomingRefusal lets its second one through).</summary>
        internal static bool HoldsElectionText(string? signer, string? epochHash, int rung)
        {
            if (string.IsNullOrEmpty(signer) || string.IsNullOrWhiteSpace(epochHash)) return false;
            try
            {
                var elections = Elections();
                if (elections == null) return false;
                var key = SlashingEvidence.OffenceKey(signer, SlashingEvidence.ElectionKind, ConsensusMessageFormatter.NormalizeHash(epochHash), rung);
                lock (ElectionLock) return elections.FindById(key) != null;
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading an election text kept: {ex.Message}", "EvidenceWatcher.HoldsElectionText()"); return false; }
        }

        private static LiteDatabase? _finalityIndexedIn;

        private static ILiteCollection<WatchedFinalityVote>? FinalityVotes()
        {
            var db = DbContext.DB_Config;
            if (db == null) return null;
            var votes = db.GetCollection<WatchedFinalityVote>(FinalityVoteCollection);
            if (!ReferenceEquals(_finalityIndexedIn, db))
                lock (FinalityLock)
                    if (!ReferenceEquals(_finalityIndexedIn, db))
                    {
                        votes.EnsureIndex(x => x.Voter);
                        votes.EnsureIndex(x => x.TargetEpoch);
                        votes.EnsureIndex(x => x.SettlesWithBlock);
                        // Counted once here (a start, or another database); every sighting then reads the count kept in memory.
                        Interlocked.Exchange(ref _finalityVotesHeld, votes.Count());
                        _finalityIndexedIn = db;
                    }
            return votes;
        }

        private static LiteDatabase? _textsIndexedIn;

        private static ILiteCollection<WatchedText>? Texts()
        {
            var db = DbContext.DB_Config;
            if (db == null) return null;
            var texts = db.GetCollection<WatchedText>(TextCollection);
            if (!ReferenceEquals(_textsIndexedIn, db))
            {
                texts.EnsureIndex(x => x.Height);
                _textsIndexedIn = db;
            }
            return texts;
        }

        private static long Tip => Globals.LastBlock?.Height ?? 0;

        /// <summary>Whether the watcher works: from the evidence height, judged at the next block.</summary>
        public static bool Watching => SlashingEvidence.Active(Tip + 1);

        /// <summary>
        /// How long a pair waits before it is sent again: an hour, or a quarter of the window in block time where that is
        /// shorter (devnet's 600 blocks are two hours, so an hour would give two tries). Each send adds a random part of a
        /// quarter of it, so the watchers holding one pair do not all send it at once.
        /// </summary>
        public static TimeSpan ResubmitInterval =>
            TimeSpan.FromSeconds(Math.Min(3_600d, SlashingEvidence.WindowBlocks / 4d * Globals.BlockTime / 1_000d));

        /// <summary>Two different texts by one signer for one block seen since start: not an offence (rule D spec 4.2), counted as an alarm.</summary>
        public static long SameHashAlarms => Interlocked.Read(ref _sameHashAlarms);

        private static bool InWindow(long messageHeight) => messageHeight <= Tip + 1 && messageHeight >= Tip + 1 - SlashingEvidence.WindowBlocks;

        /// <summary>
        /// An election record's effective height the watcher reads: inside the window, or up to
        /// <see cref="VreeElection.HandoverBlocks"/> above the next block, where rung 0 of a rotation takes effect at the
        /// lapse plus the handover and is announced from the lapse.
        /// </summary>
        private static bool InElectionWindow(long effective) =>
            effective <= Tip + 1 + VreeElection.HandoverBlocks && effective >= Tip + 1 - SlashingEvidence.WindowBlocks;

        // ── What the node sees ──────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The attestation store kept <paramref name="arrived"/>, by <paramref name="signer"/> at <paramref name="height"/>;
        /// <paramref name="kept"/> are its other blocks there. The store keeps only texts whose signature it verified.
        /// </summary>
        public static void SawAttestation(long height, string signer, CasterAttestation arrived, IReadOnlyList<CasterAttestation> kept)
        {
            OwnKeyAlarm.SawAttestation(height, signer, arrived, verified: true);
            SawText(height, signer, arrived, kept, verified: true, "EvidenceWatcher.SawAttestation()");
        }

        /// <summary>The attestation store already held <paramref name="kept"/> for the block <paramref name="arrived"/> names.</summary>
        public static void SawSameBlock(long height, string signer, CasterAttestation kept, CasterAttestation arrived)
        {
            OwnKeyAlarm.SawAttestation(height, signer, arrived, verified: true);
            if (!Watching) return;
            try { Compare(height, signer, arrived, kept); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Comparing {signer}'s attestations at {height}: {ex.Message}", "EvidenceWatcher.SawSameBlock()"); }
        }

        /// <summary>
        /// A certificate collector counted <paramref name="polled"/>, an attestation a peer served for a block at
        /// <paramref name="height"/> (its signature verified by the count): against what this node holds from that caster there.
        /// </summary>
        public static void SawPolled(long height, CasterAttestation polled)
        {
            if (polled == null) return;
            OwnKeyAlarm.SawAttestation(height, polled.CasterAddress, polled, verified: true);
            if (!Watching) return;
            SawText(height, polled.CasterAddress, polled, ConsensusAttestationStore.GetForCaster(height, polled.CasterAddress), verified: true, "EvidenceWatcher.SawPolled()");
        }

        /// <summary>A block was added: each text in its certificate against what this node holds from that signer there, and kept.</summary>
        public static void SawBlock(Block? block) => SawBlock(block, block?.ConsensusCertificate?.Attestations);

        internal static void SawBlock(Block? block, List<CasterAttestation>? entries)
        {
            SawCarriedFinalityVotes(block);
            if (block == null || entries is not { Count: > 0 }) return;
            // This node's own key's texts first, from the V2 height (each verified before it alarms), whether or not the watcher works.
            foreach (var own in entries.Where(e => e?.Text != null && OwnKeyAlarm.IsOwn(e.CasterAddress)).Take(ConsensusAttestationStore.MaxPerHeight))
                OwnKeyAlarm.SawAttestation(block.Height, own.CasterAddress, own, verified: false);
            if (!Watching) return;
            // A certificate's entries are outside the block's hash: anyone who passes the block on can add some, so each is
            // verified before it is read (CertificateEntriesToRead): the block's attestors first, then the rest, each caster's
            // first entry that verifies. Entries of other addresses, or forged ones under a member's, placed ahead of a
            // member's own cannot take its place.
            foreach (var entry in CertificateEntriesToRead(block, entries))
                SawText(block.Height, entry.CasterAddress, entry, ConsensusAttestationStore.GetForCaster(block.Height, entry.CasterAddress), verified: true, "EvidenceWatcher.SawBlock()");
        }

        /// <summary>
        /// The certificate entries <see cref="SawBlock"/> reads, each one whose signature verified: of the block's attestors
        /// (ConsensusCertificateVerifier.AttestorSetFor) first, then of anyone else, one per caster (its first that verifies),
        /// at most <see cref="ConsensusAttestationStore.MaxPerHeight"/>. The verifications are bounded, not the slots: at most
        /// <see cref="ConsensusAttestationStore.MaxPerHeight"/> entries are verified for any one caster, and at most
        /// <see cref="MaxCertificateVerifies"/> for a certificate, so forged entries under one member's address cost as many
        /// as hid it before, and entries of others hide none.
        /// </summary>
        private static List<CasterAttestation> CertificateEntriesToRead(Block block, List<CasterAttestation> entries)
        {
            HashSet<string> attestors;
            try { attestors = ConsensusCertificateVerifier.AttestorSetFor(block); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Reading the attestors of block {block.Height}: {ex.Message}", "EvidenceWatcher.CertificateEntriesToRead()");
                attestors = new HashSet<string>(StringComparer.Ordinal);
            }
            var read = new List<CasterAttestation>();
            var casters = new HashSet<string>(StringComparer.Ordinal);
            var tried = new Dictionary<string, int>(StringComparer.Ordinal);
            var verifies = 0;
            foreach (var attestorsPass in new[] { true, false })
                foreach (var entry in entries)
                {
                    if (read.Count >= ConsensusAttestationStore.MaxPerHeight || verifies >= MaxCertificateVerifies) return read;
                    if (entry?.Text == null || entry.Text.Length > AttestationV2.MaxTextBytes || string.IsNullOrEmpty(entry.CasterAddress)
                        || string.IsNullOrEmpty(entry.Signature) || attestors.Contains(entry.CasterAddress) != attestorsPass
                        || casters.Contains(entry.CasterAddress))
                        continue;
                    var triedHere = tried.GetValueOrDefault(entry.CasterAddress);
                    if (triedHere >= ConsensusAttestationStore.MaxPerHeight) continue;
                    tried[entry.CasterAddress] = triedHere + 1;
                    verifies++;
                    if (!Signed(entry.CasterAddress, entry)) continue;
                    casters.Add(entry.CasterAddress);
                    read.Add(entry);
                }
            return read;
        }

        /// <summary>
        /// One text by <paramref name="signer"/> at <paramref name="height"/>: against the texts <paramref name="known"/> in
        /// memory and those kept on disk, then kept on disk itself (<see cref="Remember"/>).
        /// </summary>
        private static void SawText(long height, string signer, CasterAttestation arrived, IEnumerable<CasterAttestation> known, bool verified, string location)
        {
            if (!Watching) return;
            try
            {
                if (string.IsNullOrEmpty(signer) || arrived?.Text == null || !AttestationV2.TryParse(arrived.Text, out var fields)
                    || fields!.Height != height || !InWindow(height))
                    return;
                var others = known.Concat(KeptTexts(height, signer))
                    .Where(o => o?.Text != null && !string.Equals(o.Text, arrived.Text, StringComparison.Ordinal))
                    .GroupBy(o => o.Text, StringComparer.Ordinal).Select(g => g.First()).ToList();
                foreach (var other in others)
                    if (Compare(height, signer, arrived, other)) break;
                Remember(height, signer, arrived, fields, verified);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading {signer}'s attestation at {height}: {ex.Message}", location); }
        }

        /// <summary>
        /// Two attestation texts by <paramref name="signer"/> at <paramref name="height"/>: a pair the check would take is
        /// kept, and two texts for one block raise the same-hash alarm. In order of cost: the texts' structure, whether the
        /// offence is held already, room for the pair, the signer's bond and its seat on a committee either text names, and
        /// only then both signatures. True once the offence is kept or recorded, so the caller looks no further.
        /// </summary>
        internal static bool Compare(long height, string signer, CasterAttestation x, CasterAttestation y)
        {
            if (string.IsNullOrEmpty(signer) || x?.Text == null || y?.Text == null || string.Equals(x.Text, y.Text, StringComparison.Ordinal)) return false;
            // Never evidence against this node's own key: it would burn its own operator. The own-key alarm silences it instead.
            if (OwnKeyAlarm.IsOwn(signer)) return false;
            if (!AttestationV2.TryParse(x.Text, out var fx) || !AttestationV2.TryParse(y.Text, out var fy)) return false;
            if (fx!.Height != height || fy!.Height != height || !InWindow(height)) return false;
            if (fx.Block == fy.Block)
            {
                // The same block signed again under another chain epoch (after a release raised it) is an honest re-sign.
                if (fx.Chain == fy.Chain && Signed(signer, x) && Signed(signer, y)) SameHashAlarm(height, signer, fx.Block);
                return false;
            }
            var (a, b, fa, fb) = string.CompareOrdinal(fx.Block, fy.Block) < 0 ? (x, y, fx, fy) : (y, x, fy, fx);
            var chain = ConsensusMessageFormatter.ChainIdAt(height);
            if (!ConsensusMessageFormatter.NamesTheChainAt(height) || fa.Chain != chain || fb.Chain != chain) return false;
            if (SlashingEvidence.Exempt(fa, fb)) return false;
            var key = SlashingEvidence.OffenceKey(signer, SlashingEvidence.AttestationKind, height);
            if (Held(key)) return true;
            if (!Room(signer) || ValidatorBond.Row(signer) == null || CannotCount(signer, SlashingEvidence.AttestationKind, height, Tip + 1)) return false;
            if (SlashingEvidence.CommitteeRefusal(signer, height, Tip + 1, fa.Committee, fb.Committee) != null) return false;
            if (!Signed(signer, a) || !Signed(signer, b)) return false;
            var evidence = new JObject
            {
                ["Kind"] = SlashingEvidence.AttestationKind, ["Signer"] = signer,
                ["A"] = new JObject { ["Text"] = a.Text, ["Signature"] = a.Signature },
                ["B"] = new JObject { ["Text"] = b.Text, ["Signature"] = b.Signature },
            };
            return Keep(key, signer, SlashingEvidence.AttestationKind, height, height, evidence);
        }

        private static bool Signed(string signer, CasterAttestation att) =>
            !string.IsNullOrEmpty(att.Signature) && SignatureService.VerifySignature(signer, att.Text!, att.Signature);

        private static void SameHashAlarm(long height, string signer, string block)
        {
            lock (AlarmsRaised)
                if (AlarmsRaised.Count >= MaxAlarms || !AlarmsRaised.Add($"{height}|{signer}|{block}")) return;
            Interlocked.Increment(ref _sameHashAlarms);
            ErrorLogUtility.LogError($"ALARM: {signer} signed two different texts for block {block} at height {height}. Not an offence (one block), but an honest signer keeps one text per block.",
                "EvidenceWatcher.SameHashAlarm()");
        }

        /// <summary>
        /// An election record this node judged up to its signatures (<see cref="VreeElection.ContentRefusal"/>), with
        /// <paramref name="verified"/>, the signatures that judgement verified over <paramref name="payload"/>, each an
        /// elector's of <paramref name="epoch"/>, at most its ratifying count. Each is kept on disk as that elector's first text
        /// for the epoch and rung (see <see cref="MaxElectionTexts"/>, until its window passes), so a later record with another
        /// text for one of them makes a pair, after a restart too. A text of a record that does not ratify is kept only for a
        /// rung that opened on this chain (VreeElection.NeverOpenedRefusal): one elector's lone texts for blocks the chain moved
        /// through take no room. On a reading this node cannot decide (it has no arrival times of its own for the stall) a lone
        /// text is kept apart from the decided ones, in its elector's share (<see cref="MaxUndecidedTextsPerSigner"/>), and goes
        /// to them once its record ratifies or its rung reads as opened; and an elector keeps at most
        /// <see cref="MaxElectionRungsPerElector"/> rungs of an epoch, its later ones compared but not kept. The routes that take records from peers refuse a record with fewer signatures than any
        /// election ratifies with before verifying any (VreeElection.IncomingRefusal); a record a relayed block carries is
        /// judged by the block's own check, and reaches here as it did. Nothing is verified here:
        /// a record whose content is not the rung, or whose signatures do not verify, leaves nothing, and costs nothing more.
        /// Only records of the V2 election text, inside the window or announced ahead of it, are read.
        /// </summary>
        internal static void SawElectionRecord(VreeElection.ElectionEpoch? epoch, CasterMembershipRecord? record, string payload, IReadOnlyList<RecordSignature> verified)
        {
            OwnKeyAlarm.SawElectionRecord(epoch, record, verified);
            if (!Watching || epoch == null || record == null || verified.Count == 0) return;
            var elections = Elections();
            if (elections == null) return;
            try
            {
                if (!ElectionTextV2.AppliesTo(record) || string.IsNullOrWhiteSpace(record.EpochHash) || !InElectionWindow(record.EffectiveFromHeight)
                    || record.Casters is not { Count: > 0 } casters || casters.Count > SlashingEvidence.MaxRecordCasters)
                    return;
                var epochHash = ConsensusMessageFormatter.NormalizeHash(record.EpochHash);
                var bare = WithoutSignatures(record);
                // Two thirds of the electorate each checked the stall before they signed: a record that ratifies opened.
                var ratified = verified.Count >= epoch.RatifyNeeded;
                // The rungs its stall opened size the store for a ratified record too. A lone text kept on an undecided reading
                // (no arrival times of this node's own, and the block times read no such rung) holds no room: it is kept in
                // its elector's share of the undecided texts.
                var opened = VreeElection.NeverOpenedRefusal(record, out var openRung, out var undecided) == null || ratified;
                undecided &= !ratified;
                // A record that ratifies opened its own rung, whatever this node reads: its room covers that rung too.
                var roomFor = undecided ? 0 : EpochRoom(epoch.Electors.Count, ratified ? Math.Max(openRung, record.Rung) : openRung);
                // The first count brings every signer over its share down to it: the texts these may pair with are read before it.
                var beforeTheCount = new Dictionary<string, WatchedElection>(StringComparer.Ordinal);
                lock (ElectionLock)
                    if (_tally == null)
                        foreach (var sig in verified.Take(epoch.RatifyNeeded).Where(s => !string.IsNullOrEmpty(s?.SignerAddress)))
                            if (elections.FindById(SlashingEvidence.OffenceKey(sig.SignerAddress, SlashingEvidence.ElectionKind, epochHash, record.Rung)) is { } row) beforeTheCount[row.Key] = row;
                foreach (var sig in verified.Take(epoch.RatifyNeeded))
                {
                    if (string.IsNullOrEmpty(sig?.SignerAddress) || string.IsNullOrEmpty(sig.Signature) || !epoch.Electors.ContainsKey(sig.SignerAddress)) continue;
                    if (OwnKeyAlarm.IsOwn(sig.SignerAddress)) continue;   // never evidence against this node's own key: the own-key alarm instead
                    var key = SlashingEvidence.OffenceKey(sig.SignerAddress, SlashingEvidence.ElectionKind, epochHash, record.Rung);
                    WatchedElection? first;
                    lock (ElectionLock)
                    {
                        // Counted before the row is looked up: after a restart the count brings a signer over its share down to it, and
                        // the row held may be one that goes. And before a row is written, or it would already count the row as it became.
                        var tally = Tally(elections);
                        first = elections.FindById(key) ?? (beforeTheCount.TryGetValue(key, out var gone) && !string.Equals(gone.Payload, payload, StringComparison.Ordinal) ? gone : null);
                        if (first != null && ((ratified && !first.Ratified) || (opened && !undecided && first.IsUndecided)) && string.Equals(first.Payload, payload, StringComparison.Ordinal))
                        {
                            // The text kept alone is the one this record ratified with, or its rung reads as opened now: it is a
                            // decided text from now on, and its epoch holds the room of the rungs it opened.
                            Decide(elections, tally, first, roomFor, ratified);
                        }
                        if (first == null)
                        {
                            if (!opened) continue;
                            var kept = new WatchedElection
                            {
                                Key = key, Signer = sig.SignerAddress, EffectiveFromHeight = record.EffectiveFromHeight,
                                Signature = sig.Signature, Payload = payload, Rung = record.Rung, Ratified = ratified,
                                Judged = true, Epoch = epochHash, Undecided = undecided, RecordSeq = record.RecordSeq,
                                Rotation = record.ChangeType == VreeElection.ScheduledRotationChangeType, EpochBlock = epoch.BondHeight, Electors = epoch.Electors.Count,
                            };
                            if (!(undecided ? PlaceAmongUndecided(elections, tally, kept) : PlaceAmongDecided(elections, tally, sig.SignerAddress, epochHash, record.Rung, roomFor))) continue;
                            kept.Record = JsonConvert.SerializeObject(bare);
                            kept.EpochCap = undecided ? 0 : Math.Max(roomFor, tally.Epochs.TryGetValue(epochHash, out var held) ? held.Cap : 0);
                            kept.KeptAt = tally.NextKeptAt();
                            elections.Insert(kept);
                            tally.Add(kept, kept.EpochCap);
                            continue;
                        }
                    }
                    if (string.Equals(first.Payload, payload, StringComparison.Ordinal) || Held(key)) continue;
                    if (!Room(sig.SignerAddress) || ValidatorBond.Row(sig.SignerAddress) == null) continue;
                    // The text is this node's copy of a peer's record, read back as any peer's text is: bounded.
                    var firstRecord = BoundedJson.Parse(first.Record, BoundedJson.ValidatorApi, typeof(SlashingEvidence.EvidenceRecordShape)).ToObject<CasterMembershipRecord>();
                    if (firstRecord == null) continue;
                    var evidence = new JObject
                    {
                        ["Kind"] = SlashingEvidence.ElectionKind, ["Signer"] = sig.SignerAddress,
                        ["A"] = new JObject { ["Record"] = JObject.FromObject(firstRecord), ["Signature"] = first.Signature },
                        ["B"] = new JObject { ["Record"] = JObject.FromObject(bare), ["Signature"] = sig.Signature },
                    };
                    Keep(key, sig.SignerAddress, SlashingEvidence.ElectionKind,
                        Math.Min(first.EffectiveFromHeight, record.EffectiveFromHeight), Math.Max(first.EffectiveFromHeight, record.EffectiveFromHeight), evidence);
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading election record {record.RecordHash}: {ex.Message}", "EvidenceWatcher.SawElectionRecord()"); }
        }

        /// <summary>
        /// Makes a place among the decided texts for one more of <paramref name="signer"/>, for <paramref name="rung"/> of
        /// <paramref name="epochHash"/>, whose epoch holds <paramref name="room"/>; false when it is not kept.
        /// </summary>
        private static bool PlaceAmongDecided(ILiteCollection<WatchedElection> elections, ElectionTally tally, string signer, string epochHash, int rung, long room)
        {
            WatchedElection? giving;
            if (tally.RowsOf(signer, epochHash) >= MaxElectionRungsPerElector)
            {
                // At its cap in the epoch (nothing is held for this rung, so there was nothing to compare with): a lower rung takes
                // the place of the elector's highest held rung there that is at least the cap and did not ratify. A held text
                // below the cap, and a ratified one, never gives way; with none to give, the text is not kept. The row count is
                // unchanged, so the store-wide rule below is not asked.
                giving = CapSwap(elections, tally, signer, epochHash);
                if (giving == null || giving.Rung <= rung) return false;
                elections.Delete(giving.Key);
                tally.Remove(giving);
                RaiseRoom(elections, tally, epochHash, room);
                return true;
            }
            RaiseRoom(elections, tally, epochHash, room);
            if (tally.Rows < ElectionTextsCap(tally, tally.Epochs.ContainsKey(epochHash) ? 0 : room)) return true;
            giving = GivingWay(elections, tally, signer);
            if (giving == null) return false;
            elections.Delete(giving.Key);
            tally.Remove(giving);
            return true;
        }

        /// <summary>
        /// Makes a place for <paramref name="coming"/> in its signer's share of the undecided texts
        /// (<see cref="MaxUndecidedTextsPerSigner"/>); false when it is not kept. In a full share one of the signer's own gives
        /// way (<see cref="ElectionTally.GivesWayTo"/>), and goes to the decided texts if its rung reads as opened by now. With none of
        /// an older epoch, one of a branch this node left gives way (<see cref="OfABranchLeft"/>): its epoch may count as newer than
        /// any this chain has, and would keep the signer's texts here out until the window passed it.
        /// </summary>
        private static bool PlaceAmongUndecided(ILiteCollection<WatchedElection> elections, ElectionTally tally, WatchedElection coming)
        {
            if (tally.UndecidedOf(coming.Signer) >= MaxUndecidedTextsPerSigner)
            {
                var place = UndecidedPlace.Of(coming);
                var giving = tally.GivesWayTo(coming.Signer, place);
                if (giving is null || giving.Value.Epoch == place.Epoch) giving = OfABranchLeft(tally, coming.Signer, place) ?? giving;
                if (giving is not { } gone) return false;
                LetGo(elections, tally, coming.Signer, gone.Key);
            }
            return tally.UndecidedRows < (MaxUndecidedTextsForTests ?? MaxUndecidedTexts);
        }

        /// <summary>
        /// The first of <paramref name="signer"/>'s undecided rows, in the order they give way to <paramref name="coming"/>, of an
        /// election for a block that is not on this chain, or null. Such a row is left until its place is asked for:
        /// after a rollback the same blocks may come again. An epoch of which no row says its block (<see cref="WatchedElection.EpochBlock"/>) is not judged,
        /// and one whose block cannot be read gives way (<see cref="MoveIfOpened"/>).
        /// </summary>
        private static UndecidedPlace? OfABranchLeft(ElectionTally tally, string signer, UndecidedPlace coming)
        {
            foreach (var epoch in tally.UndecidedInOrder(signer, coming, out _).GroupBy(r => r.Epoch))
                if (epoch.Key != coming.Epoch && epoch.Select(r => r.EpochBlock).FirstOrDefault(b => b != null) is { } block
                    && !OnThisChain(epoch.Key, block)) return epoch.First();
            return null;

            static bool OnThisChain(string epochHash, long block)
            {
                try { return VreeElection.IsForThisChainsBlock(epochHash, block); }
                catch (Exception ex) when (!StateData.IsStoreFull(ex))
                {
                    ErrorLogUtility.LogError($"Block {block} cannot be read, so the texts for its election give way: {ex.Message}", "EvidenceWatcher.OfABranchLeft()");
                    return false;
                }
            }
        }

        /// <summary>An undecided text of <paramref name="signer"/> leaves its share: to the decided ones (<see cref="MoveIfOpened"/>), or it is deleted.</summary>
        private static void LetGo(ILiteCollection<WatchedElection> elections, ElectionTally tally, string signer, string key)
        {
            if (MoveIfOpened(elections, tally, key)) return;
            elections.Delete(key);
            tally.RemoveUndecided(signer, key);
        }

        /// <summary>
        /// An undecided text about to give way, read once more: the blocks that came since may show the stall that opened its
        /// rung (a node that restarted during it reads none until the block after the next is there). It is then a decided
        /// text. False when it still is not, when a block it names cannot be read, or when the decided ones have no place for it.
        /// </summary>
        private static bool MoveIfOpened(ILiteCollection<WatchedElection> elections, ElectionTally tally, string key)
        {
            if (elections.FindById(key) is not { } row) return false;
            // The reading takes the record's kind, effective height and rung alone, and naming no sequence number it asks the
            // membership store, which judges records under a lock of its own, for nothing while this store's is held.
            var read = new CasterMembershipRecord
            {
                ChangeType = row.Rotation ? VreeElection.ScheduledRotationChangeType : VreeElection.EmergencyElectionChangeType,
                EffectiveFromHeight = row.EffectiveFromHeight, Rung = row.Rung, RecordSeq = -1,
            };
            int openRung;
            try { if (VreeElection.NeverOpenedRefusal(read, out openRung, out var undecided) != null || undecided) return false; }
            catch (Exception ex) when (!StateData.IsStoreFull(ex)) // (there is room again in a moment)
            {
                // Left to go on, a damaged block would keep this signer's texts out for as long as it is in the window, and everybody's when it is met at the first count.
                ErrorLogUtility.LogError($"The stall at block {row.EffectiveFromHeight - 1} cannot be read, so {row.Signer}'s text for rung {row.Rung} there gives way: {ex.Message}", "EvidenceWatcher.MoveIfOpened()");
                return false;
            }
            return Decide(elections, tally, row, EpochRoom(row.Electors, openRung), ratified: false);
        }

        /// <summary>
        /// A held text whose record ratified, or whose rung reads as opened, is a decided one from now on, and its epoch holds
        /// <paramref name="room"/>. An undecided text takes a place among the decided ones as a new one would; with none for it, it
        /// stays where it is, and false.
        /// </summary>
        private static bool Decide(ILiteCollection<WatchedElection> elections, ElectionTally tally, WatchedElection row, long room, bool ratified)
        {
            var (signer, epoch, moves) = (row.Signer ?? "", row.Epoch ?? "", row.IsUndecided);
            if (moves && !PlaceAmongDecided(elections, tally, signer, epoch, row.Rung, room)) return false;
            row.Ratified |= ratified;
            row.Undecided = false;
            row.EpochCap = Math.Max(Math.Max(row.EpochCap, room), tally.Epochs.TryGetValue(epoch, out var held) ? held.Cap : 0);
            elections.Update(row);
            if (moves)
            {
                tally.RemoveUndecided(signer, row.Key);
                tally.Add(row, row.EpochCap);
            }
            else tally.Restand(row);
            RaiseRoom(elections, tally, epoch, row.EpochCap);
            return true;
        }

        /// <summary>
        /// In a full store, the decided text that gives way to one of <paramref name="signer"/>: of another signer holding more
        /// of them than <paramref name="signer"/> would with the new one, its most recently kept one that did not ratify; and only
        /// with none, its most recently kept ratified one (rows kept before <see cref="WatchedElection.KeptAt"/> count as kept
        /// earliest; among them, the oldest epoch's highest rung). None when no other signer holds more: the new text is then
        /// not kept, so a signer never pushes out a text of its own. Staleness is left to the window's prune.
        /// </summary>
        private static WatchedElection? GivingWay(ILiteCollection<WatchedElection> elections, ElectionTally tally, string signer)
        {
            var own = tally.Signers.TryGetValue(signer, out var n) ? n + 1 : 1;
            var most = tally.Signers.Where(h => h.Key != signer).OrderByDescending(h => h.Value).ThenBy(h => h.Key, StringComparer.Ordinal).FirstOrDefault();
            if (most.Key == null || most.Value <= own) return null;
            return tally.FirstToGiveWay(most.Key) is { } key ? elections.FindById(key) : null;
        }

        /// <summary>
        /// At <paramref name="signer"/>'s cap in <paramref name="epochHash"/>: its highest held rung there at or above the cap
        /// that did not ratify, or none (the rung a lower one takes the place of).
        /// </summary>
        private static WatchedElection? CapSwap(ILiteCollection<WatchedElection> elections, ElectionTally tally, string signer, string epochHash) =>
            tally.HighestUnratifiedRung(signer, epochHash, MaxElectionRungsPerElector) is { } key ? elections.FindById(key) : null;

        // ── The same choices made by reading the signer's rows whole, for tests to compare with the tally's ──────────────────

        internal static string? GivingWayByReadingForTests(string signer)
        {
            lock (ElectionLock)
            {
                var elections = Elections()!;
                var tally = Tally(elections);
                var own = tally.Signers.TryGetValue(signer, out var n) ? n + 1 : 1;
                var most = tally.Signers.Where(h => h.Key != signer).OrderByDescending(h => h.Value).ThenBy(h => h.Key, StringComparer.Ordinal).FirstOrDefault();
                if (most.Key == null || most.Value <= own) return null;
                return SignersRows(elections, most.Key).Where(x => !x.IsUndecided)
                    .OrderBy(x => x.Ratified)
                    .ThenByDescending(x => x.KeptAt ?? long.MinValue).ThenBy(x => x.EffectiveFromHeight).ThenByDescending(x => x.Rung).ThenBy(x => x.Key, StringComparer.Ordinal).FirstOrDefault()?.Key;
            }
        }

        /// <summary>The undecided text of <paramref name="signer"/> that gives way to one for the epoch, age and rung, in a full share.</summary>
        internal static string? GivesWayToByReadingForTests(string signer, string epochHash, long recordSeq, bool rotation, long height, int rung)
        {
            lock (ElectionLock)
            {
                var age = new EpochAge(recordSeq, rotation, height);
                var epochs = SignersRows(Elections()!, signer).Where(x => x.IsUndecided).GroupBy(x => x.Epoch ?? "")
                    .Select(g => (Epoch: g.Key, Age: g.Max(EpochAge.Of), Highest: g.OrderByDescending(x => x.Rung).ThenBy(x => x.Key, StringComparer.Ordinal).First())).ToList();
                var same = epochs.FirstOrDefault(e => e.Epoch == epochHash);
                if (same.Highest != null && same.Age.CompareTo(age) > 0) age = same.Age;
                var older = epochs.Where(e => e.Epoch != epochHash && e.Age.CompareTo(age) <= 0).OrderBy(e => e.Age).ThenBy(e => e.Epoch, StringComparer.Ordinal).FirstOrDefault();
                if (older.Highest != null) return older.Highest.Key;
                return same.Highest is { } own && own.Rung >= MaxElectionRungsPerElector && own.Rung > rung ? own.Key : null;
            }
        }

        internal static string? CapSwapByReadingForTests(string signer, string epochHash)
        {
            lock (ElectionLock)
                return SignersRows(Elections()!, signer).Where(x => x.Epoch == epochHash && !x.IsUndecided && !x.Ratified && x.Rung >= MaxElectionRungsPerElector)
                    .OrderByDescending(x => x.Rung).ThenBy(x => x.Key, StringComparer.Ordinal).FirstOrDefault()?.Key;
        }

        /// <summary>Test seams: a row kept, a signer's first decided row to give way deleted, a signer's row ratified, each as the watcher does it.</summary>
        internal static void KeepForTests(WatchedElection row)
        {
            lock (ElectionLock) { var elections = Elections()!; var tally = Tally(elections); elections.Insert(row); tally.Add(row, row.EpochCap); }
        }

        internal static void GiveWayForTests(string signer)
        {
            lock (ElectionLock)
            {
                var elections = Elections()!;
                var tally = Tally(elections);
                if (tally.FirstToGiveWay(signer) is not { } key || elections.FindById(key) is not { } row) return;
                elections.Delete(row.Key);
                tally.Remove(row);
            }
        }

        internal static void RatifyOneForTests(string signer)
        {
            lock (ElectionLock)
            {
                var elections = Elections()!;
                var tally = Tally(elections);
                if (elections.Find(x => x.Signer == signer).FirstOrDefault(x => !x.Ratified) is not { } row) return;
                Decide(elections, tally, row, row.EpochCap, ratified: true);
            }
        }

        /// <summary>Test seam: the rows counted as decided and as undecided.</summary>
        internal static (int Decided, int Undecided) ElectionTextsCountedForTests()
        {
            lock (ElectionLock) { var tally = Tally(Elections()!); return (tally.Rows, tally.UndecidedRows); }
        }

        internal static string? GivesWayToByTallyForTests(string signer, string epochHash, long recordSeq, bool rotation, long height, int rung)
        {
            lock (ElectionLock) return Tally(Elections()!).GivesWayTo(signer, new UndecidedPlace("", epochHash, new EpochAge(recordSeq, rotation, height), rung))?.Key;
        }

        internal static (string? GivingWay, string? CapSwap) PicksByTallyForTests(string signer, string epochHash)
        {
            lock (ElectionLock)
            {
                var elections = Elections()!;
                var tally = Tally(elections);
                return (GivingWay(elections, tally, signer)?.Key, CapSwap(elections, tally, signer, epochHash)?.Key);
            }
        }

        /// <summary>
        /// An epoch read as having opened more rungs holds more room from now on: on every decided row of the epoch on disk, so the
        /// room counted again after a restart is the room held now, whichever of the epoch's rows remain, and then in the
        /// tally, so that a write that fails leaves the rise to be made again.
        /// </summary>
        private static void RaiseRoom(ILiteCollection<WatchedElection> elections, ElectionTally tally, string epochHash, long cap)
        {
            // Only when the room rose: the epoch's decided rows are read once for each rise, never once for each text, and its
            // undecided ones, which hold no room, not at all. Every caller reads the tally before it writes a row of its own, so
            // a rise is always seen here.
            if (!tally.Raises(epochHash, cap)) return;
            foreach (var key in tally.KeysOf(epochHash))
            {
                if (elections.FindById(key) is not { } row) continue;
                Interlocked.Increment(ref _electionRowsRead);
                if (row.EpochCap >= cap) continue;
                row.EpochCap = cap;
                elections.Update(row);
            }
            tally.Raise(epochHash, cap);
        }

        /// <summary>Test seam: the room the store holds for an epoch, as counted now (-1 when it holds no decided text of it).</summary>
        internal static long ElectionEpochRoomForTests(string epochHash)
        {
            lock (ElectionLock)
            {
                var elections = Elections();
                if (elections == null) return -1;
                return Tally(elections).Epochs.TryGetValue(ConsensusMessageFormatter.NormalizeHash(epochHash), out var e) ? e.Cap : -1;
            }
        }

        /// <summary>
        /// Every text the store holds of <paramref name="signer"/>, read through the signer index: the epoch, rung and the rest
        /// are filtered after the rows are read, so this reads all of the signer's rows (counted for tests).
        /// </summary>
        private static List<WatchedElection> SignersRows(ILiteCollection<WatchedElection> elections, string signer)
        {
            var rows = elections.Find(x => x.Signer == signer).ToList();
            Interlocked.Add(ref _electionRowsRead, rows.Count);
            return rows;
        }

        private static long _electionRowsRead;

        /// <summary>
        /// Test seam: the election rows read since the process started: to count the store, up to their texts (once a process, or
        /// after a restart in tests), and whole to raise an epoch's room (once for each rise), and by the tests' own whole-row reads.
        /// </summary>
        internal static long ElectionRowsReadForTests => Interlocked.Read(ref _electionRowsRead);

        /// <summary>The record field for field, with no signatures (evidence carries the one it names beside it). Copied, never reparsed.</summary>
        private static CasterMembershipRecord WithoutSignatures(CasterMembershipRecord r) => new()
        {
            RecordSeq = r.RecordSeq, EffectiveFromHeight = r.EffectiveFromHeight, PrevRecordHash = r.PrevRecordHash, RecordHash = r.RecordHash,
            ChangeType = r.ChangeType, ChangedAddress = r.ChangedAddress, EpochHash = r.EpochHash, Rung = r.Rung, SchemeVersion = r.SchemeVersion,
            LapseHeight = r.LapseHeight, HoldSeconds = r.HoldSeconds, Replaced = r.Replaced?.ToList() ?? new List<string>(),
            Casters = r.Casters.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.PeerIP, PublicKey = c.PublicKey }).ToList(),
            Signatures = new List<RecordSignature>(),
        };

        // ── Finality votes ──────────────────────────────────────────────────────────────────────────

        /// <summary>Whether finality votes are watched: from the finality vote height, judged at the next block.</summary>
        public static bool WatchingFinality => SlashingEvidence.FinalityActive(Tip + 1);

        /// <summary>
        /// A block was added: each vote its FINALITY_VOTES transactions carry is kept as where it is (the block, the transaction,
        /// its place), and compared with the votes of its voter this node holds.
        /// </summary>
        private static void SawCarriedFinalityVotes(Block? block)
        {
            if (block?.Transactions == null || !WatchingFinality) return;
            try
            {
                foreach (var tx in block.Transactions.Where(t => t?.TransactionType == TransactionType.FINALITY_VOTES))
                {
                    var votes = Finality.Parse(tx.Data, block.Height);
                    if (votes == null) continue;
                    for (var i = 0; i < votes.Count; i++)
                        SawFinalityVote(votes[i].Vote, votes[i].Signature, block.Height, tx.Hash ?? "", i);
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading the finality votes of block {block.Height}: {ex.Message}", "EvidenceWatcher.SawCarriedFinalityVotes()"); }
        }

        /// <summary>
        /// One finality vote: carried by the block at <paramref name="blockHeight"/> (its transaction and place given), or,
        /// with <paramref name="blockHeight"/> 0, received in gossip and taken by FinalityVotePool.Receive (a voter of its link,
        /// its signature verified). It is compared with the votes of its voter kept here, and every double or surround is kept
        /// as a pair to send unless the check refuses it for good; then it is kept itself, with its text
        /// (<see cref="MaxFinalityTextsPerVoterEpoch"/> per voter and target epoch, <see cref="MaxFinalityVotes"/> in all). A
        /// kept vote a block carries again (a reorg) is kept as where it is now carried, its text taken back if it was let go.
        /// Targets inside the window are read, and up to the epoch after the tip's, as the pool takes them.
        /// </summary>
        public static void SawFinalityVote(FinalityVote? vote, string? signature, long blockHeight = 0, string transactionHash = "", int position = 0)
        {
            if (vote == null || string.IsNullOrEmpty(signature) || !WatchingFinality) return;
            // A vote naming another epoch of this chain than its target's (made before a release raised it) is never evidence on
            // this release: neither kept nor compared, so it takes no place a vote of the raised epoch needs.
            if (!NamesItsTargetsChain(vote)) return;
            var votes = FinalityVotes();
            if (votes == null) return;
            try
            {
                // By epoch first so no epoch overflows a height: what the pool takes ahead (FinalityVotePool.Receive), then the window.
                if (vote.TargetEpoch > FinalityVote.EpochOf(Tip) + 1 || FinalityVote.HeightOf(vote.TargetEpoch) < Tip + 1 - SlashingEvidence.WindowBlocks) return;
                var textHash = HashOf(vote.Text);
                var id = $"{vote.Voter}|{vote.TargetEpoch}|{textHash}";
                List<WatchedFinalityVote> conflicting;
                lock (FinalityLock)
                {
                    var mine = votes.Find(x => x.Voter == vote.Voter).Where(r => r.Voter == vote.Voter).ToList();
                    if (mine.FirstOrDefault(r => r.Id == id) is { } known)
                    {
                        // Seen before: compared then. Carried somewhere else now (first carried, or again after a reorg): kept
                        // as where it is now, with its text until that block can no longer be rolled back.
                        var moved = blockHeight > 0 && (known.BlockHeight != blockHeight || known.TransactionHash != transactionHash || known.Position != position);
                        var textBack = string.IsNullOrEmpty(known.Text) && (moved || blockHeight == 0);
                        if (moved) (known.BlockHeight, known.TransactionHash, known.Position) = (blockHeight, transactionHash, position);
                        if (textBack) (known.Text, known.Signature) = (vote.Text, signature!);
                        known.SettlesWithBlock = string.IsNullOrEmpty(known.Text) ? 0 : known.BlockHeight;
                        if (moved || textBack) votes.Update(known);
                        return;
                    }
                    // Votes kept before a release raised the chain's epoch, for a target the raise covers, are never evidence now:
                    // they give up their places (two per voter and target) and pair with nothing.
                    foreach (var stale in mine.Where(r => r.TargetEpoch == vote.TargetEpoch && NamesAnotherEpoch(r)).ToList())
                    {
                        votes.Delete(stale.Id);
                        Interlocked.Decrement(ref _finalityVotesHeld);
                        mine.Remove(stale);
                    }
                    conflicting = mine.Where(r => ConflictsWith(vote, textHash, r)).OrderBy(r => r.TargetEpoch).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
                    if (mine.Count(r => r.TargetEpoch == vote.TargetEpoch) < MaxFinalityTextsPerVoterEpoch)
                    {
                        if (Interlocked.Read(ref _finalityVotesHeld) < MaxFinalityVotes)
                        {
                            votes.Insert(new WatchedFinalityVote
                            {
                                Id = id, Voter = vote.Voter, SourceEpoch = vote.SourceEpoch, TargetEpoch = vote.TargetEpoch, TextHash = textHash,
                                BlockHeight = blockHeight, TransactionHash = blockHeight > 0 ? transactionHash : "", Position = blockHeight > 0 ? position : 0,
                                Text = vote.Text, Signature = signature!, SettlesWithBlock = blockHeight,
                            });
                            Interlocked.Increment(ref _finalityVotesHeld);
                        }
                        else if (Interlocked.Increment(ref _finalityVotesNotKept) == 1)
                            ErrorLogUtility.LogError($"The watcher holds {MaxFinalityVotes} finality votes: new ones are compared, not kept, until the window passes older ones.", "EvidenceWatcher.SawFinalityVote()");
                    }
                }
                foreach (var other in conflicting)
                    PairFinalityVotes(vote, signature!, other);
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading {vote.Voter}'s finality vote for epoch {vote.TargetEpoch}: {ex.Message}", "EvidenceWatcher.SawFinalityVote()"); }
        }

        /// <summary>Whether a kept vote and <paramref name="vote"/> are a double or a surround, from their epochs and text hashes alone.</summary>
        private static bool ConflictsWith(FinalityVote vote, string textHash, WatchedFinalityVote kept) =>
            kept.Voter == vote.Voter && kept.TextHash != textHash
            && (kept.TargetEpoch == vote.TargetEpoch
                || (kept.SourceEpoch < vote.SourceEpoch && vote.TargetEpoch < kept.TargetEpoch)
                || (vote.SourceEpoch < kept.SourceEpoch && kept.TargetEpoch < vote.TargetEpoch));

        /// <summary>
        /// A kept vote's text and signature: its own while it keeps them, otherwise read back from its block. Null when it
        /// kept no text and the block at its height no longer carries it there: the row goes.
        /// </summary>
        private static (string Text, string Signature)? TextOf(WatchedFinalityVote kept)
        {
            if (!string.IsNullOrEmpty(kept.Text)) return (kept.Text, kept.Signature);
            if (CarriedAsKept(kept) is { } carried) return carried;
            lock (FinalityLock)
                if (FinalityVotes()?.Delete(kept.Id) == true) Interlocked.Decrement(ref _finalityVotesHeld);
            return null;
        }

        /// <summary>The text and signature the block a kept vote names carries at its place, when that is the kept vote; null otherwise.</summary>
        private static (string Text, string Signature)? CarriedAsKept(WatchedFinalityVote kept)
        {
            if (kept.BlockHeight <= 0) return null;
            var block = BlockchainData.GetBlockByHeight(kept.BlockHeight);
            var tx = block?.Transactions?.FirstOrDefault(t => t?.TransactionType == TransactionType.FINALITY_VOTES && t.Hash == kept.TransactionHash);
            var carried = tx == null ? null : Finality.Parse(tx.Data, kept.BlockHeight);
            return carried != null && kept.Position >= 0 && kept.Position < carried.Count
                && carried[kept.Position].Vote.Voter == kept.Voter && HashOf(carried[kept.Position].Vote.Text) == kept.TextHash
                ? (carried[kept.Position].Vote.Text, carried[kept.Position].Signature) : null;
        }

        /// <summary>
        /// Lets go of the text of each kept vote whose carrying block is final (Finality.IsFinal) or more than
        /// ForkChoiceUtility.MAX_REORG_DEPTH below the tip, once that block is read back and still carries it: from then on it
        /// is read from the block. One that block no longer carries (a reorg replaced it) keeps its text, known from gossip
        /// alone again, so it can still pair.
        /// </summary>
        private static void LetGoOfSettledTexts(ILiteCollection<WatchedFinalityVote> votes)
        {
            var settledBelow = Math.Max(Tip - ForkChoiceUtility.MAX_REORG_DEPTH, Finality.LastFinal() is { } final ? FinalityVote.HeightOf(final.Epoch) + 1 : 0);
            if (settledBelow <= 0) return;
            lock (FinalityLock)
                foreach (var kept in votes.Find(x => x.SettlesWithBlock > 0 && x.SettlesWithBlock < settledBelow).ToList())
                {
                    if (CarriedAsKept(kept) != null) (kept.Text, kept.Signature) = ("", "");
                    else (kept.BlockHeight, kept.TransactionHash, kept.Position) = (0, "", 0);
                    kept.SettlesWithBlock = 0;
                    votes.Update(kept);
                }
        }

        /// <summary>
        /// A double or a surround of <paramref name="vote"/> with a kept vote: kept as a pair to send unless the check, at the
        /// next block, refuses it for good (a signature, the form). A refusal that may pass later (the bond or the voters as
        /// the chain reads them now, a target above the next block, a pin) keeps the pair with that refusal: it is sent when
        /// its higher target is reached and again on the resubmit timer, judged anew each time, until it is recorded, refused
        /// for good or out of the window. In order of cost: the offence held already, room for the pair, the text read back,
        /// and only then the check (both signatures, the link's voters, the bond).
        /// </summary>
        private static void PairFinalityVotes(FinalityVote vote, string signature, WatchedFinalityVote kept)
        {
            var kind = kept.TargetEpoch == vote.TargetEpoch ? SlashingEvidence.FinalityDoubleKind : SlashingEvidence.FinalitySurroundKind;
            // The offence from the epochs alone, before the text is read back: a held one costs no block read.
            var key = kind == SlashingEvidence.FinalityDoubleKind
                ? SlashingEvidence.OffenceKey(vote.Voter, kind, vote.TargetEpoch)
                : SlashingEvidence.OffenceKey(vote.Voter, kind, Math.Max(kept.TargetEpoch, vote.TargetEpoch), Math.Min(kept.TargetEpoch, vote.TargetEpoch));
            DropIfStale(key);
            if (Held(key) || !Room(vote.Voter)) return;
            if (TextOf(kept) is not { } other || !FinalityVote.TryParse(other.Text, out var otherVote, out _)) return;
            if (SlashingEvidence.FinalityOffenceKey(vote.Voter, kind, otherVote!, vote) != key) return;
            // A vote naming another epoch of this chain than its target's (one made before a release raised the chain's epoch)
            // is never evidence with any vote on this release. Kept as a pair, it held the offence's place: a seat's vote and its
            // re-vote after the raise were kept, and a real double vote of the re-traversed epoch was passed over as held.
            if (!NamesItsTargetsChain(otherVote) || !NamesItsTargetsChain(vote)) return;
            var evidence = new JObject
            {
                ["Kind"] = kind, ["Signer"] = vote.Voter,
                ["A"] = new JObject { ["Text"] = other.Text, ["Signature"] = other.Signature },
                ["B"] = new JObject { ["Text"] = vote.Text, ["Signature"] = signature },
            };
            var (refusal, finding, forGood) = SlashingEvidence.JudgeEvidence(evidence, Tip + 1);
            if (finding == null && forGood)
            {
                LogUtility.Log($"The finality votes of {vote.Voter} ({key}) are not kept as evidence: {refusal}", "EvidenceWatcher.PairFinalityVotes()");
                return;
            }
            var (lower, higher) = (Math.Min(otherVote!.TargetEpoch, vote.TargetEpoch), Math.Max(otherVote.TargetEpoch, vote.TargetEpoch));
            Keep(key, vote.Voter, kind, FinalityVote.HeightOf(lower), FinalityVote.HeightOf(higher), evidence, finding == null ? refusal : null);
        }

        /// <summary>
        /// Drops the finality pair kept under <paramref name="key"/> when one of its votes no longer names its target's chain epoch
        /// (a release raised the epoch after the pair was kept): it is never evidence on this release, and kept, it held the
        /// offence's place against a real double vote of the re-traversed epoch.
        /// </summary>
        private static void DropIfStale(string key)
        {
            var pairs = Pairs();
            if (pairs == null) return;
            lock (PairLock)
            {
                var held = pairs.FindById(key);
                if (held == null || string.IsNullOrEmpty(held.Evidence)) return;
                try
                {
                    var evidence = BoundedJson.Parse(held.Evidence, BoundedJson.ValidatorApi);
                    foreach (var side in new[] { "A", "B" })
                        if (FinalityVote.TryParse(evidence[side]?["Text"]?.Value<string>(), out var v, out _) && !NamesItsTargetsChain(v!))
                        {
                            pairs.Delete(key);
                            LogUtility.Log($"The finality pair {key} names another epoch of this chain than its target's: dropped.", "EvidenceWatcher.DropIfStale()");
                            return;
                        }
                }
                catch { /* kept as it is: read again next time */ }
            }
        }

        /// <summary>Whether a kept vote's text names another epoch of this chain than its target's (false when its text is let go).</summary>
        private static bool NamesAnotherEpoch(WatchedFinalityVote kept) =>
            !string.IsNullOrEmpty(kept.Text) && FinalityVote.TryParse(kept.Text, out var v, out _) && !NamesItsTargetsChain(v!);

        /// <summary>Whether a finality vote names the chain (and its epoch) of its target's checkpoint height, as evidence requires.</summary>
        private static bool NamesItsTargetsChain(FinalityVote v) =>
            v.ChainId == ConsensusMessageFormatter.ChainIdAt(FinalityVote.HeightOf(v.TargetEpoch));

        /// <summary>Test seam: how many finality votes are kept on disk, and how many of them keep their text.</summary>
        internal static (int Kept, int WithText) FinalityVotesHeldForTests()
        {
            lock (FinalityLock)
            {
                var all = FinalityVotes()?.FindAll().ToList();
                return all == null ? (0, 0) : (all.Count, all.Count(x => !string.IsNullOrEmpty(x.Text)));
            }
        }

        // ── The disk store ──────────────────────────────────────────────────────────────────────────

        /// <summary>Whether the offence is kept here already, or recorded on chain under any spelling of its key.</summary>
        private static bool Held(string key) => Pairs()?.FindById(key) != null || SlashingEvidence.RecordedUnderAnySpelling(key);

        /// <summary>
        /// Whether a pair against <paramref name="signer"/> could be kept: checked before any signature is. Never against a
        /// signer slashed as of the next block, whose evidence the check refuses. Pairs held of slashed signers take no room:
        /// a new pair takes the place of one (<see cref="Keep"/>).
        /// </summary>
        private static bool Room(string signer)
        {
            var pairs = Pairs();
            if (pairs == null || ValidatorBond.SlashedBefore(signer, Tip + 1)) return false;
            lock (PairLock)
            {
                var held = pairs.Count();
                // Full as last counted: counted again, at most once a block (after a start nothing is counted yet).
                if (held - Interlocked.Read(ref _pairsOfSlashed) >= PairsCap && Interlocked.Read(ref _pairsOfSlashedCountedAt) != Tip)
                    CountPairsOfSlashed(pairs.FindAll());
                return held - Interlocked.Read(ref _pairsOfSlashed) < PairsCap && pairs.Count(p => p.Signer == signer) < SlashingEvidence.MaxRowsPerSigner;
            }
        }

        /// <summary>Counts the pairs of <paramref name="held"/> whose signer is slashed as of the next block, at this tip.</summary>
        private static void CountPairsOfSlashed(IEnumerable<WatchedPair> held)
        {
            Interlocked.Exchange(ref _pairsOfSlashed, held.LongCount(p => ValidatorBond.SlashedBefore(p.Signer, Tip + 1)));
            Interlocked.Exchange(ref _pairsOfSlashedCountedAt, Tip);
        }

        /// <summary>
        /// Whether the check at <paramref name="next"/> refuses any pair against <paramref name="signer"/> of
        /// <paramref name="kind"/> at <paramref name="messageHeight"/>, from its bond row alone: the signer is slashed as of that
        /// block, or (an attestation, from the burn height) its exit was recorded below the message's height, so nothing it
        /// signed there counts. Only a rollback undoes either, so such a pair is not kept and not sent.
        /// </summary>
        private static bool CannotCount(string signer, string kind, long messageHeight, long next)
        {
            var bond = ValidatorBond.Row(signer);
            return (ValidatorBond.BurnActive(next) && ValidatorBond.SlashedBefore(bond, next))
                || (kind == SlashingEvidence.AttestationKind && ValidatorBond.BurnActive(messageHeight) && ValidatorBond.ExitAsOf(bond, messageHeight) != null);
        }

        /// <summary>
        /// Keeps a pair: one per offence (the first found; later texts for it are ignored), at most
        /// <see cref="SlashingEvidence.MaxRowsPerSigner"/> per signer and <see cref="MaxPairs"/> in all. In a full store it takes
        /// the place of a pair of a signer slashed as of the next block (oldest message first); those are otherwise kept until
        /// their window passes, so a recovery that undoes the slash still finds them. <paramref name="refusedFor"/>: the check
        /// refused it for now, not for good (the sends judge it again).
        /// </summary>
        private static bool Keep(string key, string signer, string kind, long messageHeight, long dueFromHeight, JObject evidence, string? refusedFor = null)
        {
            var pairs = Pairs();
            if (pairs == null || OwnKeyAlarm.IsOwn(signer)) return false;
            lock (PairLock)
            {
                if (pairs.FindById(key) != null) return true;
                if (pairs.Count(p => p.Signer == signer) >= SlashingEvidence.MaxRowsPerSigner) return false;
                if (pairs.Count() >= PairsCap)
                {
                    var spent = pairs.FindAll().OrderBy(p => p.MessageHeight).ThenBy(p => p.Key, StringComparer.Ordinal)
                        .FirstOrDefault(p => ValidatorBond.SlashedBefore(p.Signer, Tip + 1));
                    if (spent == null)
                    {
                        ErrorLogUtility.LogError($"The watcher holds {PairsCap} pairs: {key} is not kept.", "EvidenceWatcher.Keep()");
                        return false;
                    }
                    pairs.Delete(spent.Key);
                    if (Interlocked.Read(ref _pairsOfSlashed) > 0) Interlocked.Decrement(ref _pairsOfSlashed);
                    LogUtility.Log($"Evidence {spent.Key} gives way to {key}: {spent.Signer} is slashed.", "EvidenceWatcher.Keep()");
                }
                pairs.Insert(new WatchedPair
                {
                    Key = key, Signer = signer, Kind = kind, MessageHeight = messageHeight, DueFromHeight = dueFromHeight,
                    Evidence = evidence.ToString(Formatting.None), FoundUtc = DateTime.UtcNow, LastRefusal = refusedFor ?? "",
                });
            }
            Interlocked.Increment(ref _pairsFound);
            ErrorLogUtility.LogError($"EVIDENCE: {signer} signed two conflicting {kind} texts ({key}); kept to send as evidence.", "EvidenceWatcher.Keep()");
            return true;
        }

        /// <summary>The texts kept on disk from <paramref name="signer"/> at <paramref name="height"/>.</summary>
        private static IEnumerable<CasterAttestation> KeptTexts(long height, string signer) =>
            Texts()?.Find(x => x.Height == height).Where(t => t.Signer == signer)
                .Select(t => new CasterAttestation { CasterAddress = t.Signer, Text = t.Text, Signature = t.Signature }).ToList()
            ?? new List<CasterAttestation>();

        /// <summary>
        /// Keeps a text on disk: the first <see cref="MaxTextsPerSigner"/> distinct texts per signer per height and
        /// <see cref="MaxTextsPerHeight"/> per height, only a text naming this chain at the height, by a bonded signer, whose
        /// signature verifies (checked here unless the caller verified it), so a later text there pairs with it, after a
        /// restart too. Nothing outside the window (<see cref="Prune"/>).
        /// </summary>
        private static void Remember(long height, string signer, CasterAttestation att, AttestationV2Fields fields, bool verified)
        {
            var texts = Texts();
            if (texts == null || fields.Chain != ConsensusMessageFormatter.ChainIdAt(height)) return;
            bool Full(List<WatchedText> here) => here.Any(t => t.Signer == signer && t.Text == att.Text)
                || here.Count(t => t.Signer == signer) >= MaxTextsPerSigner || here.Count >= MaxTextsPerHeight;
            lock (TextLock)
                if (Full(texts.Find(x => x.Height == height).ToList())) return;
            if (ValidatorBond.Row(signer) == null || (!verified && !Signed(signer, att))) return;
            lock (TextLock)
            {
                if (Full(texts.Find(x => x.Height == height).ToList())) return;
                texts.Insert(new WatchedText { Id = $"{height}|{signer}|{HashOf(att.Text!)}", Signer = signer, Height = height, Text = att.Text!, Signature = att.Signature });
            }
        }

        private static string HashOf(string text)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        /// <summary>The pairs held, oldest message first.</summary>
        public static List<WatchedPair> HeldPairs() =>
            Pairs()?.FindAll().OrderBy(p => p.MessageHeight).ThenBy(p => p.Key, StringComparer.Ordinal).ToList() ?? new List<WatchedPair>();

        /// <summary>
        /// Drops what the window has passed; counts the pairs of signers slashed as of the next block (<see cref="Room"/> does
        /// not count them as taking room, and counts them itself when the store looks full and they were not counted at this
        /// tip, as after a start); marks what the chain has recorded (and takes this node's own evidence of it out
        /// of the pool: it is not mined now), and makes due again at once what it no longer records (a rollback undid it);
        /// forgets texts, election texts and alarms outside the window.
        /// </summary>
        private static void Prune()
        {
            var floor = Tip + 1 - SlashingEvidence.WindowBlocks;
            var pairs = Pairs();
            if (pairs != null)
                lock (PairLock)
                    foreach (var pair in pairs.FindAll().ToList())
                    {
                        if (pair.MessageHeight < floor)
                        {
                            pairs.Delete(pair.Key);
                            LogUtility.Log($"Evidence {pair.Key} is outside the window: no longer sent.", "EvidenceWatcher.Prune()");
                            continue;
                        }
                        var recorded = SlashingEvidence.RecordedUnderAnySpelling(pair.Key);
                        if (recorded == pair.Recorded) continue;
                        pair.Recorded = recorded;
                        if (recorded)
                        {
                            if (!string.IsNullOrEmpty(pair.LastTransactionHash))
                                TransactionData.GetPool()?.DeleteManySafe(x => x.Hash == pair.LastTransactionHash);
                            LogUtility.Log($"Evidence {pair.Key} is recorded: kept unsent until its window passes.", "EvidenceWatcher.Prune()");
                        }
                        else
                        {
                            pair.NextSubmitUtc = null;
                            LogUtility.Log($"Evidence {pair.Key} is no longer recorded (a rollback): sent again.", "EvidenceWatcher.Prune()");
                        }
                        pairs.Update(pair);
                    }
            if (pairs != null)
                lock (PairLock)
                    CountPairsOfSlashed(pairs.FindAll().ToList());
            var texts = Texts();
            if (texts != null)
                lock (TextLock)
                    texts.DeleteMany(x => x.Height < floor);
            var elections = Elections();
            // Some at a time, the lock given up in between: a text of a block waits for a few hundred rows at most, not for all that
            // leave the window, and none is read whole. Each row that goes leaves the store's count too, so the next text, perhaps on
            // the block path, counts no row again.
            for (var more = elections != null; more;)
                lock (ElectionLock)
                {
                    var gone = 0;
                    foreach (var row in elections!.Query().Where(x => x.EffectiveFromHeight < floor).Select(CountedFields).Limit(ElectionTextsPrunedAtOnce).ToList().Select(CountedRow))
                    {
                        if (!elections.Delete(row.Key)) continue;
                        _tally?.Remove(row);
                        gone++;
                    }
                    more = gone == ElectionTextsPrunedAtOnce;
                }
            // A finality vote goes once its target's checkpoint is below the window; one whose carrying block is settled lets go of its text.
            var finality = FinalityVotes();
            if (finality != null && Globals.FinalityEpochBlocks > 0)
            {
                var firstEpoch = floor <= 0 ? 0 : (floor + Globals.FinalityEpochBlocks - 1) / Globals.FinalityEpochBlocks;
                lock (FinalityLock)
                    if (finality.DeleteMany(x => x.TargetEpoch < firstEpoch) is var gone and > 0)
                    {
                        Interlocked.Add(ref _finalityVotesHeld, -gone);
                        Interlocked.Exchange(ref _finalityVotesNotKept, 0);
                    }
                LetGoOfSettledTexts(finality);
            }
            lock (AlarmsRaised)
                AlarmsRaised.RemoveWhere(a => long.TryParse(a.Split('|')[0], out var h) && h < floor);
        }

        // ── Sending ─────────────────────────────────────────────────────────────────────────────────

        /// <summary>The watcher's loop, started with the node.</summary>
        public static async Task RunAsync()
        {
            while (true)
            {
                try { await TickAsync(DateTime.UtcNow); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Watcher tick failed: {ex.Message}", "EvidenceWatcher.RunAsync()"); }
                await Task.Delay(TickInterval);
            }
        }

        /// <summary>
        /// One tick: prunes, then sends the oldest pair that is due (not recorded, its newer message at or below the next
        /// block, its time come, its signer neither slashed nor exited before it signed), from this node's validator account;
        /// pairs not yet tried and refused go first. A pair the check refuses for now waits its interval and the next
        /// is tried, at most <see cref="MaxTriedPerTick"/> a tick. One sent at a time: peers take only a sender's next nonce,
        /// so a second evidence waits until the first is mined or dropped; this node's own stale evidence
        /// (<see cref="MempoolEvictionUtility.DropStaleEvidence"/>) holds nothing back. Returns the transaction sent, or null.
        /// </summary>
        public static async Task<string?> TickAsync(DateTime nowUtc)
        {
            if (!Watching) return null;
            Prune();
            var account = Globals.ValidatorAddress;
            var pairs = Pairs();
            if (string.IsNullOrEmpty(account) || pairs == null) return null;
            if (TransactionData.GetPool() is { } pool && MempoolEvictionUtility.DropStaleEvidence(pool, pool.Find(x => x.FromAddress == account).ToList()).Count > 0)
                return null;
            // The store gives a time back in local time: compared in UTC.
            var next = Tip + 1;
            // A pair against this node's own key (kept before its key was this one) is never sent.
            var due = HeldPairs()
                .Where(p => !p.Recorded && !OwnKeyAlarm.IsOwn(p.Signer) && p.DueFromHeight <= next && (p.NextSubmitUtc is not { } at || nowUtc >= at.ToUniversalTime())
                    && !CannotCount(p.Signer, p.Kind, p.MessageHeight, next))
                .OrderBy(p => p.LastSubmittedUtc != null && !string.IsNullOrEmpty(p.LastRefusal))
                .Take(MaxTriedPerTick).ToList();
            foreach (var pair in due)
            {
                // A finality pair kept before a release raised the chain's epoch is never sent: dropped here, its key is free.
                DropIfStale(pair.Key);
                if (pairs.FindById(pair.Key)?.Evidence != pair.Evidence) continue;
                var (sent, tryAnother) = await SubmitAsync(pairs, pair, account, nowUtc);
                if (sent != null || !tryAnother) return sent;
            }
            return null;
        }

        /// <summary>Sends one pair: the transaction, or null with whether another pair may be tried this tick (the check refused this one).</summary>
        private static async Task<(string? Sent, bool TryAnother)> SubmitAsync(ILiteCollection<WatchedPair> pairs, WatchedPair pair, string account, DateTime nowUtc)
        {
            pair.LastSubmittedUtc = nowUtc;
            pair.NextSubmitUtc = nowUtc + ResubmitInterval + TimeSpan.FromSeconds(Random.Shared.NextDouble() * ResubmitInterval.TotalSeconds / 4);
            var wallet = AccountData.GetSingleAccount(account);
            var key = wallet?.GetPrivKey;
            if (wallet == null || key == null)
            {
                pair.LastRefusal = $"No key for {account} in this node's wallet.";
                UpdateIfSame(pairs, pair);
                return (null, false);
            }
            var evidence = ConsensusData.ParseObjectNoDates(pair.Evidence, Tip + 1);
            var tx = SlashingEvidence.BuildTransaction(account, SlashingEvidence.InCanonicalOrder(evidence));
            tx.Signature = SignatureService.CreateSignature(tx.Hash, key, wallet.PublicKey);
            using var verdict = EvidenceAdmission.Watch();
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            if (!ok)
            {
                if (verdict.RefusedForGood)
                {
                    DeleteIfSame(pairs, pair);
                    ErrorLogUtility.LogError($"Evidence {pair.Key} is refused for good and dropped: {why}", "EvidenceWatcher.SubmitAsync()");
                    return (null, true);
                }
                pair.LastRefusal = why;
                UpdateIfSame(pairs, pair);
                return (null, true);
            }
            if (await TransactionData.SubmitOwnTransaction(tx, account, tx.Fee + tx.Amount) is { } notSent)
            {
                pair.LastRefusal = notSent;
                UpdateIfSame(pairs, pair);
                return (null, false);
            }
            pair.Submissions++;
            pair.LastTransactionHash = tx.Hash;
            pair.LastRefusal = "";
            UpdateIfSame(pairs, pair);
            Interlocked.Increment(ref _submissions);
            LogUtility.Log($"Evidence {pair.Key} sent as {tx.Hash} (send {pair.Submissions}).", "EvidenceWatcher.SubmitAsync()");
            return (tx.Hash, false);
        }

        /// <summary>
        /// Writes back a pair a send read, only when the pair kept under its key is still that one (the same evidence): another
        /// flow may have replaced it meanwhile (a stale pair dropped for a new one of the raised epoch), and the old copy written
        /// back would overwrite the new evidence. Checked and written under the lock replacements take.
        /// </summary>
        private static void UpdateIfSame(ILiteCollection<WatchedPair> pairs, WatchedPair pair)
        {
            lock (PairLock)
                if (pairs.FindById(pair.Key) is { } kept && kept.Evidence == pair.Evidence) pairs.Update(pair);
        }

        /// <summary>As <see cref="UpdateIfSame"/>, for a pair refused for good: deleted only when it is still the one kept.</summary>
        private static void DeleteIfSame(ILiteCollection<WatchedPair> pairs, WatchedPair pair)
        {
            lock (PairLock)
                if (pairs.FindById(pair.Key) is { } kept && kept.Evidence == pair.Evidence) pairs.Delete(pair.Key);
        }

        /// <summary>The watcher's counters, for the consensus state route.</summary>
        public static object Snapshot() => new
        {
            Watching,
            PairsHeld = Pairs()?.Count() ?? 0,
            PairsRecorded = Pairs()?.Count(p => p.Recorded) ?? 0,
            TextsHeld = Texts()?.Count() ?? 0,
            FinalityVotesHeld = FinalityVotes()?.Count() ?? 0,
            PairsFound = Interlocked.Read(ref _pairsFound),
            Submissions = Interlocked.Read(ref _submissions),
            SameHashAlarms,
            ResubmitSeconds = (long)ResubmitInterval.TotalSeconds,
        };

        /// <summary>Test seam: forgets what the watcher holds in memory (the disk store goes with its database).</summary>
        internal static void ForgetForTests()
        {
            lock (AlarmsRaised) AlarmsRaised.Clear();
            Interlocked.Exchange(ref _sameHashAlarms, 0);
            Interlocked.Exchange(ref _pairsFound, 0);
            Interlocked.Exchange(ref _submissions, 0);
            Interlocked.Exchange(ref _pairsOfSlashed, 0);
            Interlocked.Exchange(ref _pairsOfSlashedCountedAt, -1);
            Interlocked.Exchange(ref _finalityVotesNotKept, 0);
            // As a restart: the finality store's row count is read from disk again when it is next opened, and the election
            // store is reconciled again.
            _finalityIndexedIn = null;
            _electionsReconciledIn = null;
            _tally = null;
            Interlocked.Exchange(ref _finalityVotesHeld, 0);
        }

        /// <summary>Test seam: how many first election texts are kept on disk.</summary>
        internal static int ElectionTextsHeldForTests() { lock (ElectionLock) return Elections()?.Count() ?? 0; }
    }
}
