using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// A seat's finality vote (Globals.FinalityVoteHeight): the link from the newest checkpoint it holds justified (the
    /// source) to a checkpoint (the target), with the target's state commitment (CheckpointCommitment). One text, one
    /// grammar, signed with the validator's key:
    /// <c>VFX_FINALITY_V1|chain id|source epoch|source hash|target epoch|target hash|target commitment|voter</c>.
    /// A checkpoint's epoch is its height over Globals.FinalityEpochBlocks. Two of one voter's votes are slashable when they
    /// have the same target epoch and differ (a double vote), or one's link lies strictly inside the other's (a surround).
    /// </summary>
    public sealed class FinalityVote
    {
        public const string Prefix = "VFX_FINALITY_V1";
        private const int MaxTextChars = 512;
        private static readonly Regex Hash64 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
        private static readonly Regex Token = new("^[A-Za-z0-9:_\\-]{1,160}$", RegexOptions.CultureInvariant);

        public string ChainId { get; init; } = "";
        public long SourceEpoch { get; init; }
        public string SourceHash { get; init; } = "";
        public long TargetEpoch { get; init; }
        public string TargetHash { get; init; } = "";
        public string TargetCommitment { get; init; } = "";
        public string Voter { get; init; } = "";

        /// <summary>The signed text, in the one spelling <see cref="TryParse"/> takes back.</summary>
        public string Text => Build(ChainId, SourceEpoch, SourceHash, TargetEpoch, TargetHash, TargetCommitment, Voter);

        public static long EpochOf(long height) => Globals.FinalityEpochBlocks > 0 ? height / Globals.FinalityEpochBlocks : 0;
        public static long HeightOf(long epoch) => epoch * Globals.FinalityEpochBlocks;

        public static string Build(string chainId, long sourceEpoch, string sourceHash, long targetEpoch, string targetHash, string commitment, string voter) =>
            string.Join("|", Prefix, chainId, sourceEpoch.ToString(CultureInfo.InvariantCulture), sourceHash,
                targetEpoch.ToString(CultureInfo.InvariantCulture), targetHash, commitment, voter);

        /// <summary>
        /// Reads a vote's text back, or says why it is not one. Every field has a closed grammar, the epochs are decimal
        /// without sign or leading zero, the source is below the target, and the text must be exactly the one
        /// <see cref="Build"/> makes of what was read, so no two texts read as one vote.
        /// </summary>
        public static bool TryParse(string? text, out FinalityVote? vote, out string error)
        {
            vote = null;
            error = "";
            if (string.IsNullOrEmpty(text) || text.Length > MaxTextChars) { error = "no vote text, or one too long"; return false; }
            var f = text.Split('|');
            if (f.Length != 8 || f[0] != Prefix) { error = "not a finality vote text"; return false; }
            if (!Token.IsMatch(f[1])) { error = "the chain id is not in the vote grammar"; return false; }
            if (!Epoch(f[2], out var source) || !Epoch(f[4], out var target)) { error = "an epoch is not a decimal number"; return false; }
            if (source >= target) { error = "the source is not below the target"; return false; }
            if (!Hash64.IsMatch(f[3]) || !Hash64.IsMatch(f[5]) || !Hash64.IsMatch(f[6])) { error = "a hash or the commitment is not 64 lowercase hex"; return false; }
            if (!Token.IsMatch(f[7])) { error = "the voter is not an address"; return false; }
            var read = new FinalityVote { ChainId = f[1], SourceEpoch = source, SourceHash = f[3], TargetEpoch = target, TargetHash = f[5], TargetCommitment = f[6], Voter = f[7] };
            if (!string.Equals(read.Text, text, StringComparison.Ordinal)) { error = "the text is not in its one spelling"; return false; }
            vote = read;
            return true;
        }

        private static bool Epoch(string s, out long value)
        {
            value = 0;
            if (s.Length == 0 || s.Length > 18 || (s.Length > 1 && s[0] == '0') || !s.All(c => c >= '0' && c <= '9')) return false;
            return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>Pure: one voter's two different votes for one target epoch.</summary>
        public static bool IsDouble(FinalityVote a, FinalityVote b) =>
            a.Voter == b.Voter && a.TargetEpoch == b.TargetEpoch && !string.Equals(a.Text, b.Text, StringComparison.Ordinal);

        /// <summary>Pure: <paramref name="outer"/>'s link strictly surrounds <paramref name="inner"/>'s, one voter.</summary>
        public static bool Surrounds(FinalityVote outer, FinalityVote inner) =>
            outer.Voter == inner.Voter && outer.SourceEpoch < inner.SourceEpoch && inner.TargetEpoch < outer.TargetEpoch;

        /// <summary>Pure: whether two votes are a finality offence (either kind, either order).</summary>
        public static bool Conflict(FinalityVote a, FinalityVote b) => IsDouble(a, b) || Surrounds(a, b) || Surrounds(b, a);
    }

    /// <summary>A vote as it is posted between nodes (ValidatorController.FinalityVote).</summary>
    public sealed class FinalityVoteMessage
    {
        public string Text { get; set; } = "";
        public string Signature { get; set; } = "";
    }

    /// <summary>
    /// What this node has voted, kept in its config database beside the signing record: a vote is signed only when it is
    /// neither a double nor a surround of one this node signed, the record lets it sign at the target's height (another
    /// writer, a silence, the restart floor), and the vote is on disk before the signature exists.
    /// </summary>
    public static class FinalityVoteRecord
    {
        internal const string COLLECTION_NAME = "rsrv_finality_signed";
        private static readonly object Mut = new();
        private static readonly List<SignedVote> Memory = new();
        private static bool _memory;

        public sealed class SignedVote
        {
            /// <summary>The target epoch.</summary>
            [BsonId(false)] public long Id { get; set; }
            public long SourceEpoch { get; set; }
            public string Text { get; set; } = "";
        }

        private static ILiteCollection<SignedVote>? Col() => DbContext.DB_Config?.GetCollection<SignedVote>(COLLECTION_NAME);

        /// <summary>Epochs kept: the evidence window, so nothing this node signed that evidence could name is forgotten.</summary>
        internal static long RetainEpochs => Globals.FinalityEpochBlocks > 0 ? Globals.SigningRecordBlocks / Globals.FinalityEpochBlocks + 2 : 0;

        /// <summary>
        /// Signs <paramref name="vote"/>, or says why not. Signing the same text again is allowed (it is the same vote).
        /// </summary>
        public static (string? Signature, string? Refusal) TrySign(FinalityVote vote, PrivateKey key, string publicKey)
        {
            lock (Mut)
            {
                if (SigningRecord.Refusal(FinalityVote.HeightOf(vote.TargetEpoch)) is { } held) return (null, held);
                var signed = Load();
                if (signed == null) return (null, "the finality vote record cannot be read");
                foreach (var s in signed)
                {
                    if (!FinalityVote.TryParse(s.Text, out var mine, out _)) continue;
                    // The same vote again: its row may be on disk only in the log if the flush after it failed, so flush first.
                    if (string.Equals(mine!.Text, vote.Text, StringComparison.Ordinal))
                        return !_memory && !SigningRecord.Durable() ? (null, "the finality vote record could not be flushed to disk") : (Sign(vote, key, publicKey), null);
                    // A vote signed under a chain epoch its target no longer has is not evidence (evidence names the chain at
                    // each vote's target), so it holds nothing back: kept, a rollback release left seats unable to vote.
                    if (!StillBinding(mine)) continue;
                    if (FinalityVote.Conflict(mine, vote))
                        return (null, $"it would conflict with this node's vote {mine.SourceEpoch}->{mine.TargetEpoch}");
                }
                if (!Save(new SignedVote { Id = vote.TargetEpoch, SourceEpoch = vote.SourceEpoch, Text = vote.Text }))
                    return (null, "the finality vote could not be written to the record");
                if (!_memory && !SigningRecord.Durable()) return (null, "the finality vote record could not be flushed to disk");
                Prune(vote.TargetEpoch);
                return (Sign(vote, key, publicKey), null);
            }
        }

        /// <summary>
        /// Whether a vote this node signed can still be named in evidence: it names the chain at its target's height, as
        /// SlashingEvidence requires of each vote. One that does not is no longer binding.
        /// </summary>
        public static bool StillBinding(FinalityVote vote) =>
            string.Equals(vote.ChainId, ConsensusMessageFormatter.ChainIdAt(FinalityVote.HeightOf(vote.TargetEpoch)), StringComparison.Ordinal);

        /// <summary>The vote this node signed for <paramref name="targetEpoch"/> that is still binding (to send again), or null.</summary>
        public static SignedVote? BindingSignedFor(long targetEpoch) =>
            Signed().FirstOrDefault(s => s.Id == targetEpoch && FinalityVote.TryParse(s.Text, out var v, out _) && StillBinding(v!));

        private static string? Sign(FinalityVote vote, PrivateKey key, string publicKey)
        {
            var signature = SignatureService.CreateSignature(vote.Text, key, publicKey);
            return signature == "ERROR" ? null : signature;
        }

        private static List<SignedVote>? Load()
        {
            if (_memory) return Memory.ToList();
            try { return Col()?.FindAll().ToList(); } catch { return null; }
        }

        private static bool Save(SignedVote row)
        {
            if (_memory) { Memory.RemoveAll(r => r.Id == row.Id); Memory.Add(row); return true; }
            // An upsert: a row at the same target is replaced only when it is no longer binding (a binding one there is the same
            // vote or a double, both answered before this).
            try { var col = Col(); if (col == null) return false; col.Upsert(row); return true; }
            catch { return false; }
        }

        private static void Prune(long newestTarget)
        {
            var below = newestTarget - RetainEpochs;
            if (below <= 0) return;
            if (_memory) { Memory.RemoveAll(r => r.Id < below); return; }
            try { Col()?.DeleteMany(r => r.Id < below); } catch { }
        }

        /// <summary>The votes this node signed (tests, diagnostics).</summary>
        public static List<SignedVote> Signed() => Load() ?? new List<SignedVote>();

        internal static void UseMemoryForTests(bool memory) { lock (Mut) { _memory = memory; Memory.Clear(); } }
    }

    /// <summary>
    /// The finality votes this node has received, for the votes transaction that carries them into a block and for the
    /// proof a censoring committee is replaced on. Bounded: only seats' validly signed votes for this chain, target epochs
    /// from <see cref="Globals.FinalityVoteKeepEpochs"/> back to one ahead, and at most two different texts per voter
    /// and target epoch (two are all evidence needs).
    /// </summary>
    public static class FinalityVotePool
    {
        public sealed record Received(FinalityVote Vote, string Signature);

        private static readonly ConcurrentDictionary<(string Voter, long Target), List<Received>> Votes = new();

        /// <summary>Whether <paramref name="voter"/> is a voter of the link from the source epoch to the target epoch given, as counting reads it. Test seam.</summary>
        internal static Func<string, long, long, bool> IsVoter = (voter, sourceEpoch, targetEpoch) => Finality.IsVoterOf(voter, sourceEpoch, targetEpoch);

        /// <summary>Takes a received vote, or says why not. "known" when it is already held.</summary>
        public static string? Receive(string? text, string? signature)
        {
            if (!FinalityVote.TryParse(text, out var vote, out var error)) return error;
            var tip = Globals.LastBlock?.Height ?? 0;
            if (tip < Globals.FinalityVoteHeight) return "finality votes are not taken at this height";
            var current = FinalityVote.EpochOf(tip);
            if (vote!.TargetEpoch < current - Globals.FinalityVoteKeepEpochs || vote.TargetEpoch > current + 1) return "the target epoch is outside the votes kept";
            var targetHeight = FinalityVote.HeightOf(vote.TargetEpoch);
            if (!string.Equals(vote.ChainId, ConsensusMessageFormatter.ChainIdAt(targetHeight), StringComparison.Ordinal)) return "the vote names another chain";
            Prune(current);
            var key = (vote.Voter, vote.TargetEpoch);
            if (Votes.TryGetValue(key, out var known))
                lock (known)
                {
                    if (known.Any(r => r.Vote.Text == vote.Text)) return "known";
                    if (known.Count >= 2) return "two votes of this voter for this target are held already";
                }
            // Before anything is read or decoded for it: the time and memory a signature takes grow with its length.
            if (string.IsNullOrEmpty(signature) || signature.Length > BlockStaging.MaxAttestationSignatureChars) return "the signature is not the voter's";
            // After the look above: seats pass on votes the others hold already (SeatRollCallService.RelayOnceAsync), and this
            // reads the database.
            if (!IsVoter(vote.Voter, vote.SourceEpoch, vote.TargetEpoch)) return "the voter is not one of its link's voters";
            // Verified before anything is kept: a refused vote leaves no entry behind.
            if (!SignatureService.VerifySignature(vote.Voter, vote.Text, signature)) return "the signature is not the voter's";
            var held = Votes.GetOrAdd(key, _ => new List<Received>());
            bool second;
            lock (held)
            {
                if (held.Any(r => r.Vote.Text == vote.Text)) return "known";
                if (held.Count >= 2) return "two votes of this voter for this target are held already";
                held.Add(new Received(vote, signature));
                second = held.Count > 1;
            }
            SeatRollCallService.NoteVote(vote);
            if (second) SeatRollCallService.NoteTakenBack();                                      // neither of them adds to a proof any more
            // Node-local: the evidence watcher keeps it beyond the epochs kept here, for a double or surround within the window.
            EvidenceWatcher.SawFinalityVote(vote, signature);
            return null;
        }

        /// <summary>The votes held for a target epoch, each voter's first.</summary>
        public static List<Received> ForTarget(long targetEpoch) => HeldFor(targetEpoch).Select(held => held[0]).ToList();

        /// <summary>Every vote held for a target epoch, voter by voter, each voter's in the order they came.</summary>
        internal static List<List<Received>> HeldFor(long targetEpoch) =>
            Votes.Where(kv => kv.Key.Target == targetEpoch).OrderBy(kv => kv.Key.Voter, StringComparer.Ordinal)
                .Select(kv => Copy(kv.Value)).Where(held => held.Count > 0).ToList();

        /// <summary>Every vote held for a voter and target (up to two: a second is evidence).</summary>
        public static List<Received> Held(string voter, long targetEpoch) =>
            Votes.TryGetValue((voter, targetEpoch), out var l) ? Copy(l) : new List<Received>();

        private static List<Received> Copy(List<Received> held) { lock (held) return held.ToList(); }

        private static long _prunedAtEpoch = -1;

        /// <summary>Drops the votes older than the epochs kept: once an epoch, not on every vote received.</summary>
        private static void Prune(long currentEpoch)
        {
            if (Interlocked.Exchange(ref _prunedAtEpoch, currentEpoch) == currentEpoch) return;
            foreach (var key in Votes.Keys.Where(k => k.Target < currentEpoch - Globals.FinalityVoteKeepEpochs).ToList())
                Votes.TryRemove(key, out _);
        }

        internal static void ResetForTests() { Votes.Clear(); Interlocked.Exchange(ref _prunedAtEpoch, -1); }
        internal static int KeysForTests => Votes.Count;
    }
}
