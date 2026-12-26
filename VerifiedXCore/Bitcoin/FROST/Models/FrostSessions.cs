using System.Collections.Concurrent;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST.Models
{
    /// <summary>
    /// In-memory storage for DKG ceremony sessions
    /// </summary>
    public class DKGSession
    {
        public string SessionId { get; set; }
        public string SmartContractUID { get; set; }
        public string LeaderAddress { get; set; }
        public List<string> ParticipantAddresses { get; set; }
        public int RequiredThreshold { get; set; }
        public long StartTimestamp { get; set; }
        /// <summary>
        /// The network the start came from (a leader's node): its /24 or /64, <see cref="VerifiedXCore.Utilities.RemoteIp.Group"/>.
        /// Counted, so one host cannot take every place by using more of its addresses.
        /// </summary>
        public string? SourceIp { get; set; }
        /// <summary>A re-key's ceremony: the vault the new key is for (signed into this validator's attestation).</summary>
        public string? RekeyOf { get; set; }
        /// <summary>A public vault's re-key whose leader held the vault's turn at its start: the block that turn began in (BtcVaultKeyService.TurnHeldSince).</summary>
        internal long? TurnSince;
        /// <summary>The share of the validators that such a re-key needed then, by which it is known how many it may have to get past (<see cref="FrostDkgAttestation.RekeyParticipation"/>).</summary>
        internal double RekeyFloor = FrostDkgAttestation.RekeyParticipationShare;
        /// <summary>The leader signed the start in full (<see cref="FrostDkgLeaderAuth"/>): its Round 2 set and share batch must be signed too.</summary>
        public bool LeaderSigned { get; set; }
        /// <summary>The address the start, Round 2 set and share batches are signed by: the coordinator a web wallet's owner named, else the leader.</summary>
        public string? ContentSigner { get; set; }
        /// <summary>
        /// The exact address the start came from (FrostSigningAuthorization.NormalizeRemoteIp). A session its leader did not
        /// sign in full (a web wallet's creation) takes its Round 2 set and share batches from that endpoint only.
        /// </summary>
        public string? StartRemoteIp { get; set; }
        /// <summary>The hash of the start this session was opened by: the same start sent again is answered, not refused.</summary>
        public string? StartBodyHash { get; set; }
        /// <summary>The time that start names (<see cref="FrostDKGStartRequest.Timestamp"/>), by its sender's clock: how old it, and any copy of it, is.</summary>
        internal long StartNamesTime;
        /// <summary>When its leader signed it: the time that start names, or, of one that a coordinator signed for its owner, <see cref="FrostDKGStartRequest.OwnerTimestamp"/>.</summary>
        internal long LeaderSignedTime;
        
        // FROST native library state for this validator's participation
        public ushort MyParticipantIndex { get; set; }         // This validator's 1-based index
        public string? Round1SecretPackage { get; set; }       // Secret from DKGRound1Generate (kept private)
        public string? Round2Secret { get; set; }              // Secret from DKGRound2GenerateShares (kept private)
        public string? GeneratedSharesJson { get; set; }       // Shares this validator created for others
        /// <summary>
        /// This validator reported a dealer's share in this session (signed). It then never finishes the session and never
        /// attests its key: a dealer reveals a share's sealing key against that report, so a key whose holders' reports
        /// were revealed must be one that can never be used (consensus needs every participant's attestation). Without
        /// this a leader could draw reports from participants after the ceremony had finished, have every dealer reveal,
        /// and interpolate the key of a vault (fourth review, round 10).
        /// </summary>
        public bool Reported { get; set; }

        /// <summary>
        /// Taken around taking a share batch (and finishing) and around giving an attestation: two batches at once could
        /// otherwise leave one session both reporting and attesting (fourth review, round 11).
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        public SemaphoreSlim Gate { get; } = new(1, 1);
        /// <summary>Held while the ceremony's step is moved on, and while it is judged and given up for a newcomer (FrostSessionStorage.EvictDkg).</summary>
        internal readonly object StageGate = new();
        /// <summary>While its start is settled (FrostSessionStorage.SettleKept): the ceremonies, and kept places, whose place it takes. They end with the others it replaces, once it is kept. Null at any other time.</summary>
        internal List<DKGSession>? InPlaceOf;

        /// <summary>How many requests for this session's result are being answered at once, by the network they come from.</summary>
        [Newtonsoft.Json.JsonIgnore]
        private readonly ConcurrentDictionary<string, int> _resultAsks = new(StringComparer.Ordinal);

        /// <summary>
        /// How many requests for a session's result one network may have in flight: a coordinator asks once and waits for
        /// the answer. Each request takes the session's <see cref="Gate"/> in turn, so more of them only stand in the way
        /// of the share batch that takes it too.
        /// </summary>
        public const int MAX_RESULT_ASKS_PER_SOURCE = 2;

        /// <summary>Takes a place among the result requests in flight from <paramref name="source"/>. False when it has none left.</summary>
        public bool EnterResultAsk(string? source)
        {
            var taken = _resultAsks.AddOrUpdate(source ?? "", 1, (_, n) => n + 1);
            if (taken <= MAX_RESULT_ASKS_PER_SOURCE) return true;
            LeaveResultAsk(source);
            return false;
        }

        /// <summary>How many result requests from <paramref name="source"/> hold a place now.</summary>
        internal int ResultAsksInFlight(string? source) => _resultAsks.TryGetValue(source ?? "", out var n) ? n : 0;

        /// <summary>Gives back the place <see cref="EnterResultAsk"/> took.</summary>
        public void LeaveResultAsk(string? source)
        {
            var key = source ?? "";
            if (_resultAsks.AddOrUpdate(key, 0, (_, n) => n - 1) <= 0)
                _resultAsks.TryRemove(new KeyValuePair<string, int>(key, 0));
        }

        /// <summary>
        /// The answer this validator gave for the finished session's result, and whether it names the key package's hash.
        /// A finished session's result does not change, and making it signs twice with this validator's keys, so it is
        /// made once and given again. Memory only.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        internal (bool WithKeyPackageHash, string Answer)? ResultAnswer { get; set; }

        /// <summary>The one-time key each of this validator's shares was sealed with, by recipient identifier (revealed only to settle that recipient's signed report).</summary>
        [Newtonsoft.Json.JsonIgnore]
        public ConcurrentDictionary<string, string> SealEphemerals { get; set; } = new();
        
        /// <summary>
        /// Each participant's verified key as this validator's registry gave it at the start: shares are sealed to these.
        /// Read live at Round 2, a participant that left the registry in between (an exit, a lapsed heartbeat) failed every
        /// honest dealer's Round 2 (fifth review, round 14).
        /// </summary>
        public ConcurrentDictionary<string, string> ParticipantKeys { get; set; } = new();

        // Round 1: Commitments (from all validators)
        public ConcurrentDictionary<string, string> Round1Commitments { get; set; } = new();
        
        /// <summary>Once finished: the hashes the participants' commitments are named by in a report (<see cref="FrostSessionStorage.KeepOnlyTheResult"/>).</summary>
        [Newtonsoft.Json.JsonIgnore]
        public ConcurrentDictionary<string, string> CommitmentHashes { get; } = new(StringComparer.Ordinal);

        // Round 2: Received shares from other validators (keyed by sender address)
        public ConcurrentDictionary<string, string> ReceivedSharesJson { get; set; } = new();
        
        // Legacy share storage (kept for compatibility)
        public ConcurrentDictionary<string, List<FrostDKGShareMessage>> ReceivedShares { get; set; } = new();
        
        // Round 3: Verifications
        public ConcurrentDictionary<string, bool> Round3Verifications { get; set; } = new();
        
        // Final result from FROST native library
        public string? GroupPublicKey { get; set; }
        public string? TaprootAddress { get; set; }
        public string? DKGProof { get; set; }
        public string? FinalKeyPackage { get; set; }           // This validator's key package (for signing)
        public string? FinalPubkeyPackage { get; set; }        // Group pubkey package (for signature aggregation)
        public bool IsCompleted { get; set; }

        /// <summary>How far the ceremony has gone here: 0 started, then <see cref="FrostSessionStorage.DkgStage"/>. Each step is taken once.</summary>
        public int Stage { get; set; }

        /// <summary>When the ceremony last went a step further here (its start, until then).</summary>
        public long LastProgressTimestamp { get; set; }

        /// <summary>Its coordinator gave it up (<c>POST /frost/dkg/abort/{sessionId}</c>): it holds no place and its secrets are gone.</summary>
        public bool IsAborted { get; set; }

        /// <summary>Its key could not be made or kept here once every share was in (a key of another ceremony is held for its contract, say): it is not finishing.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public bool CouldNotFinish { get; set; }

        /// <summary>It has finished here, or reported a share and will not: it takes no body more (<see cref="FrostCeremonyPostAuth.TakeReading"/>).</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal bool IsSettled => IsCompleted || Reported;

        /// <summary>Steps holding a place while they keep state. For re-keys this also includes a body being read or answered.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal volatile int RoomsTaken;

        /// <summary>
        /// What the participant list and the participants' keys were last counted for (<see cref="FrostSessionStorage.DkgHeldBytes"/>),
        /// with the list and table counted: they are set at the start and do not change, and every request that takes
        /// room counts every session.
        /// </summary>
        internal (object? List, int Count, object? Keys, int KeyCount, long Bytes) ParticipantBytes;

        /// <summary>Ended once the ceremony is given up or no longer kept here (<see cref="EndRequests"/>).</summary>
        private readonly System.Threading.CancellationTokenSource _ended = new();

        /// <summary>
        /// Runs <paramref name="end"/> once the ceremony is given up or no longer kept here, at once if it already is, unless the
        /// registration is disposed first. A request reading or answering for the ceremony ends with it: what it holds is
        /// counted in the ceremony's memory, and is not counted once the ceremony is gone.
        /// </summary>
        internal System.Threading.CancellationTokenRegistration OnEnd(Action end) => _ended.Token.Register(() => { try { end(); } catch { } });

        /// <summary>Ends every request registered with <see cref="OnEnd"/>: the ceremony is given up or no longer kept here.</summary>
        internal void EndRequests()
        {
            try { _ended.Cancel(); } catch { }
        }

        public DKGSession()
        {
            ParticipantAddresses = new List<string>();
            Round1Commitments = new ConcurrentDictionary<string, string>();
            ReceivedSharesJson = new ConcurrentDictionary<string, string>();
            ReceivedShares = new ConcurrentDictionary<string, List<FrostDKGShareMessage>>();
            Round3Verifications = new ConcurrentDictionary<string, bool>();
        }
    }

    /// <summary>
    /// In-memory storage for signing ceremony sessions
    /// </summary>
    public class SigningSession
    {
        /// <summary>The address this node holds the key's share under, fixed when the session started (FrostHolderIdentity).</summary>
        public string? HolderAddress { get; set; }
        public string SessionId { get; set; }
        public string MessageHash { get; set; }
        public string SmartContractUID { get; set; }
        public string LeaderAddress { get; set; }
        /// <summary>Led by an address that holds no share of the vault's key and is no caster (a withdrawal's requester): its place is one of its vault's.</summary>
        public bool LedByRequester { get; set; }
        /// <summary>The vault this session signs for (a session names the key it signs with, and a vault can have had more than one): a requester-led session's place is counted against it.</summary>
        public string? VaultUID { get; set; }
        /// <summary>
        /// FIND-028: VFX withdrawal request TX hash for dedup tracking. Null for non-withdrawal signings.
        /// </summary>
        public string? WithdrawalRequestHash { get; set; }
        public List<string> SignerAddresses { get; set; }
        public int RequiredThreshold { get; set; }
        public long StartTimestamp { get; set; }

        /// <summary>Timestamp from the leader's start message (the value the leader signed over).</summary>
        public long LeaderStartTimestamp { get; set; }
        /// <summary>
        /// The leader's signature over the whole start, when the session is a watched vault's (round 17). Such a session's
        /// rounds and abort are proven by the leader's own signatures, not by the address that opened it: a signer that
        /// sent the leader's exact start first held the session there, and the leader's rounds were refused (round 18).
        /// </summary>
        public string? StartContentSignature { get; set; }
        /// <summary>The start's signed message (<see cref="FrostDkgLeaderAuth.SigningStartMessage"/>), for a watched vault's session.</summary>
        public string? StartMessage { get; set; }
        /// <summary>Leader's start signature — round messages must replay it to prove leadership.</summary>
        public string? LeaderStartSignature { get; set; }
        /// <summary>
        /// Remote endpoint the start request came from. Round-2 / share / abort calls must come from
        /// the same endpoint: the start signature is visible to every signer, so a peer could
        /// otherwise replay it to consume our single-shot nonce over a bogus commitment set, or abort
        /// the session outright.
        /// </summary>
        public string LeaderRemoteIp { get; set; } = "";

        /// <summary>Which transaction input this session signs (multi-input withdrawals; 0 = legacy).</summary>
        public int InputIndex { get; set; }
        /// <summary>"txid:vout" of every input of the transaction being signed (for the contract-level conflict pin).</summary>
        public List<string>? TxInputOutpoints { get; set; }
        /// <summary>Txid of the (unsigned == final, Taproot) transaction being signed.</summary>
        public string? BtcTxId { get; set; }
        
        // FROST native library state for this validator's participation
        public string? MyKeyPackage { get; set; }              // This validator's key package (loaded from persistent store)
        public byte[]? NonceSecret { get; set; }               // Secret nonce from SignRound1Nonces (kept private): bytes, so it can be zeroed

        private readonly object _nonceGate = new();

        /// <summary>True once the secret nonce has been handed to the signer. A FROST nonce is single-use.</summary>
        public bool NonceConsumed { get; private set; }

        /// <summary>
        /// Hands out the secret nonce EXACTLY ONCE and wipes it. Signing twice with the same nonce
        /// against different commitment sets leaks this validator's long-term key share, so any
        /// second request (replayed leader headers, coordinator retry, malicious peer) must fail.
        /// The session keeps no reference: the bytes handed out are the only copy, zeroed by the signing call.
        /// </summary>
        public bool TryConsumeNonceSecret(out byte[]? nonceSecret)
        {
            lock (_nonceGate)
            {
                if (NonceConsumed || NonceSecret == null || NonceSecret.Length == 0)
                {
                    nonceSecret = null;
                    return false;
                }
                nonceSecret = NonceSecret;
                NonceSecret = null;
                NonceConsumed = true;
                return true;
            }
        }

        /// <summary>
        /// Zeroes a nonce this session still holds, for a session given up before its Round 2: the nonce was never
        /// signed with and no share can be given from this session afterwards.
        /// </summary>
        public void WipeNonceSecret()
        {
            lock (_nonceGate)
            {
                if (NonceSecret != null)
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(NonceSecret);
                NonceSecret = null;
            }
        }

        /// <summary>
        /// The leader's posted nonce set must carry THIS validator's own round-1 commitment unchanged.
        /// A leader that substitutes or drops our commitment is trying to make us sign over a
        /// commitment set we never produced.
        /// </summary>
        public bool OwnCommitmentMatches(string myAddress, IDictionary<string, string>? postedNonces)
        {
            if (string.IsNullOrEmpty(myAddress) || postedNonces == null) return false;
            if (!Round1Nonces.TryGetValue(myAddress, out var mine) || string.IsNullOrEmpty(mine)) return false;
            if (!postedNonces.TryGetValue(myAddress, out var posted) || string.IsNullOrEmpty(posted)) return false;
            if (string.Equals(posted, mine, StringComparison.Ordinal)) return true;
            try
            {
                return Newtonsoft.Json.Linq.JToken.DeepEquals(
                    VerifiedXCore.Utilities.BoundedJson.Parse(posted, FrostRequestBodyLimits.PackageShape),
                    Newtonsoft.Json.Linq.JToken.Parse(mine));
            }
            catch { return false; }
        }

        /// <summary>The longest one holder's Round 1 commitment may be in a posted set (a real one is about 230 characters).</summary>
        public const int MaxCommitmentChars = 1024;

        /// <summary>
        /// The addresses a Round 2 entry may name: the list Round 2 numbers FROST identifiers from (the key ceremony's
        /// participant order, or the signer list when this validator's share has none). An entry outside it has no
        /// identifier, and a share made without it is over a set the leader did not send.
        /// </summary>
        private HashSet<string> KnownSigners() =>
            new HashSet<string>(StoredParticipantOrder ?? SignerAddresses ?? new List<string>(), StringComparer.Ordinal);

        /// <summary>How many signers this validator's key needs (the key package's min_signers); 0 when the package does not say.</summary>
        public int KeyMinSigners()
        {
            try
            {
                var minSigners = Newtonsoft.Json.Linq.JObject.Parse(MyKeyPackage ?? "")["min_signers"];
                return minSigners?.Type == Newtonsoft.Json.Linq.JTokenType.Integer ? (int)minSigners : 0;
            }
            catch { return 0; }
        }

        /// <summary>The longest a Round 2 body of this session can honestly be: one bounded entry per signer.</summary>
        public long MaxRound2BodyChars => (long)Math.Max(1, KnownSigners().Count) * (MaxCommitmentChars + 128) + 1024;

        /// <summary>
        /// Why a posted Round 2 nonce set is refused before any of its entries is parsed: more entries than the session
        /// has signers, an entry for an address that is not one, or an entry longer than a commitment. Null when it has
        /// the shape a leader can honestly send (its content is checked after).
        /// </summary>
        public string? PostedNoncesShapeRefusal(IDictionary<string, string>? postedNonces)
        {
            if (postedNonces == null) return null;
            var known = KnownSigners();
            if (postedNonces.Count > known.Count) return $"Posted nonce set has {postedNonces.Count} entries for {known.Count} signers";
            foreach (var entry in postedNonces)
            {
                if (!known.Contains(entry.Key)) return "Posted nonce set names an address that is not a signer of this session";
                if (entry.Value != null && entry.Value.Length > MaxCommitmentChars) return $"Posted nonce set has an entry longer than {MaxCommitmentChars} characters";
            }
            // RFC 9591 section 5.2: a signer aborts when a commitment of the set does not deserialize. This one skipped
            // such an entry and signed over the rest: its share then fitted no set the leader aggregates, and the ceremony
            // failed with nobody named. The whole set is refused, before the nonce is used.
            foreach (var entry in postedNonces)
                if (!VerifiedXCore.Bitcoin.Services.FrostMPCService.IsSigningCommitment(entry.Value))
                    return $"Posted nonce set has an entry for {entry.Key} that is not a commitment";
            return null;
        }

        /// <summary>
        /// Stored participant order from DKG key store. If populated, this is used instead of
        /// recomputing from SignerAddresses, ensuring signing uses the exact same identifier
        /// mapping that was used during DKG.
        /// </summary>
        public List<string>? StoredParticipantOrder { get; set; }
        
        // Round 1: Nonce commitments (from all validators)
        public ConcurrentDictionary<string, string> Round1Nonces { get; set; } = new();
        
        // Round 2: Signature shares (from all validators)
        public ConcurrentDictionary<string, string> Round2Shares { get; set; } = new();
        
        // Final result
        public bool IsCompleted { get; set; }
        
        public SigningSession()
        {
            SignerAddresses = new List<string>();
            Round1Nonces = new ConcurrentDictionary<string, string>();
            Round2Shares = new ConcurrentDictionary<string, string>();
        }
    }

    /// <summary>
    /// A creation's place here that a start took while its leader's fees counted for it (<see cref="FrostSessionStorage.LeaderTicketNow"/>):
    /// that leader's for its next start too, whether or not they still count then. The fee is paid once for a creation and counts for
    /// fifty blocks, and a validator that fails slowly costs the creation an attempt of several minutes, so a few of them outlasted it, and
    /// the full validators asked for it again. While no ceremony of its leader is under way in it, it counts among the places taken, which
    /// is why it is a session, one that holds nothing. It makes no fee count longer: a leader whose fees count now takes it as it takes
    /// any other (<see cref="FrostSessionStorage.DkgPlaceToTake"/>). Once the creation has its key it is free
    /// (<see cref="FrostSessionStorage.GiveBackDkgPlace"/>).
    /// <para>
    /// So is the place of a public vault's re-key (<see cref="DKGSession.RekeyOf"/> set) that a start took while its leader held the vault's
    /// turn, for as long as a re-key may take (<see cref="FrostSessionStorage.RekeyPlaceKeptSeconds"/>). The turn passes on every six minutes,
    /// and each validator that fails slowly costs a re-key about as much, so with many of them its place went to the next leaders long
    /// before it had its key, and theirs to the ones after them. One a leader.
    /// </para>
    /// </summary>
    internal sealed class KeptDkgPlace : DKGSession
    {
        /// <summary>In a validator's answers to a start, a refusal too: it keeps places so (one of an older version does not).</summary>
        internal const string Header = "X-Frost-Keeps-Places";
        /// <summary>In its answers to the leader that says no start follows (<see cref="FrostSessionStorage.GiveBackDkgPlace"/>): "1" where a place was kept and is free now, else "0" (one of an older version says neither).</summary>
        internal const string FreedHeader = "X-Frost-Freed-Place";

        /// <summary>The leader it is kept for. Not <see cref="DKGSession.LeaderAddress"/>: it counts toward no leader's cap.</summary>
        internal string KeptFor = "";
        /// <summary>The session id of the start that took it last.</summary>
        internal string TakenBy = "";
        /// <summary>When that start took it.</summary>
        internal long TakenAt;
        /// <summary>How many starts have had it in turn, from the last one its leader's fees counted for, or, for a re-key, that its leader held the turn at.</summary>
        internal int Starts;
        /// <summary>When that last one took it.</summary>
        internal long PaidAt;
    }

    /// <summary>
    /// Global session storage accessible from FrostStartup
    /// </summary>
    public static class FrostSessionStorage
    {
        /// <summary>
        /// Key ceremonies for vault creations that may be under way on this validator at once. Anyone may lead one (the
        /// leader holds no key material), so the places are guarded by what follows rather than by who asks: a start
        /// must be recent and not seen before, a ceremony holds its place only while it goes a step further every two
        /// minutes (its few steps are each taken once), and one leader and one network (a /24 or /64) each hold only a
        /// few. 50 places with none of that were filled, for fifteen minutes at a time, by thirteen made-up leader keys
        /// from one machine (third pass, 14 October 2026). Re-keys do not use these places (<see cref="MAX_REKEY_DKG_SESSIONS"/>).
        /// There are fewer where the ceremonies of all the validators there are would not fit their memory (<see cref="DkgPlaces"/>).
        /// When they are all taken, a start whose leader paid the priority fee for each place it would hold takes the place of
        /// one that paid less (<see cref="DkgPlaceToTake"/>).
        /// </summary>
        public const int MAX_DKG_SESSIONS = 200;

        /// <summary>The refusal of a start whose session id was used by an earlier one.</summary>
        public const string DkgStartUsedReason = "This ceremony start was used before. Start again under a new session id.";

        /// <summary>The refusal when every creation's place is taken and the start's leader holds no more than the leader it would displace.</summary>
        public const string DkgRoomFullReason = "Maximum concurrent DKG sessions reached. Try again later.";

        /// <summary>A ceremony that has gone no step further here for this long no longer holds a place (it goes on if its leader comes back).</summary>
        public const int DKG_UNPROGRESSED_SECONDS = 120;

        /// <summary>Ceremonies under way that one network (a /24 or /64) may have started here.</summary>
        public const int MAX_DKG_SESSIONS_PER_SOURCE = 8;

        /// <summary>
        /// How the refusal of a start begins whose network has as many ceremonies under way here as it may. Its coordinator waits for one of
        /// them to end (<see cref="ItsNetworkHasAsManyAsItMay"/>). Validators of earlier versions say the same.
        /// </summary>
        public const string NetworkHasAsManyAsItMay = "Too many key ceremonies under way from this network";
        /// <summary>The same, of a start that lost the last place to another as it was opened: the leader's, or the network's.</summary>
        public const string LeaderOrNetworkHasAsManyAsItMay = "Too many open DKG sessions for this leader or its network";

        /// <summary>
        /// Whether a validator's refusal of a start says that its network has as many ceremonies under way there as it may. A place comes free
        /// as one of them ends, and no fee wins one. Not so for the other refusals with the same code: a full room, a leader with as many of
        /// its own as it may have or that holds too little, a start out of date or used before.
        /// </summary>
        public static bool ItsNetworkHasAsManyAsItMay(string refusal) =>
            refusal.Contains(NetworkHasAsManyAsItMay, StringComparison.Ordinal) || refusal.Contains(LeaderOrNetworkHasAsManyAsItMay, StringComparison.Ordinal);

        /// <summary>
        /// Places kept for re-keys (plan 8.8), apart from creations': a vault whose key is losing its holders must get a
        /// new one whoever is filling the creations' places. A re-key's ceremony is joined only for a vault the chain
        /// says is due, led by a validator that may hold a key share (active, its stake bonded for two days), at most
        /// <see cref="MAX_REKEY_DKG_SESSIONS_PER_LEADER"/> a leader. There is no limit per vault: a limit of two let one
        /// validator restarting its own two starts keep every other leader off a vault (fourth review). There are fewer
        /// places where the ceremonies would not fit their memory (<see cref="DkgPlaces"/>). When they are all taken, the leader
        /// whose turn it is for a due vault's key takes the place of a ceremony whose leader's turn it is not
        /// (<see cref="RekeyPlaceToTake"/>): validators renewing starts out of turn kept every re-key out, for every vault.
        /// </summary>
        public const int MAX_REKEY_DKG_SESSIONS = 100;

        /// <summary>
        /// The most re-keys that may be under way here, their memory allowing (<see cref="DkgPlaces"/>): <see cref="MAX_REKEY_DKG_SESSIONS"/>,
        /// or two places for every key due for replacement when more are due. A re-key starts only for a due key, and the turn
        /// holder of a due key takes the place of a ceremony led out of turn (<see cref="RekeyPlaceToTake"/>). Where there is a
        /// place for each due key's turn holder and its retry, seats holding the turns of some due keys do not keep the others
        /// out; where the memory gives fewer, the turn holders share them, and one waits while each holds one.
        /// </summary>
        public static int RekeyRoomSize() => Math.Max(MAX_REKEY_DKG_SESSIONS, MAX_REKEY_DKG_SESSIONS_PER_LEADER * DueKeysNow());

        /// <summary>Tests only: how many keys are due, in place of the store and of the count kept for the block.</summary>
        internal static Func<int>? DueKeysForTests;
        /// <summary>Tests only: a read of the store that fails.</summary>
        internal static Func<int>? DueKeysReadForTests;
        private static readonly object DueKeysGate = new();
        private static ((long, string?, long) At, int Count)? _dueKeys;

        /// <summary>
        /// The state a count kept for the block was read from: the tip, by its hash too (a branch can have another block at the same height),
        /// and the block the state is applied through. A block becomes the tip before it is applied, and a count read in between is the
        /// state's before it.
        /// </summary>
        private static (long Tip, string? Hash, long AppliedThrough) StateNow()
        {
            var last = Globals.LastBlock;
            return (last?.Height ?? 0, last?.Hash, VerifiedXCore.Data.StateData.StateAppliedThrough);
        }

        /// <summary>How many vault keys are due for replacement, read once for each state of the chain (<see cref="StateNow"/>).</summary>
        private static int DueKeysNow()
        {
            if (DueKeysForTests != null) return DueKeysForTests();
            var at = StateNow();
            lock (DueKeysGate)
            {
                if (_dueKeys is { } known && known.At == at) return known.Count;
                try
                {
                    // A store not open is a read that failed, not a count of none.
                    var count = DueKeysReadForTests?.Invoke()
                        ?? (VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db ?? throw new InvalidOperationException("the attestation store is not open"))
                            .GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts)
                            .Count(x => x.RetiredAtVfxHeight == 0 && x.RekeyDueSinceVfxHeight > 0);
                    _dueKeys = (at, count);
                    return count;
                }
                catch (Exception ex)
                {
                    // Not kept: the next start reads again, and meanwhile the last count read (or none) holds.
                    VerifiedXCore.Utilities.ErrorLogUtility.LogError($"The due keys could not be counted: {ex.Message}", "FrostSessionStorage.DueKeysNow");
                    return _dueKeys?.Count ?? 0;
                }
            }
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetDueKeys() { lock (DueKeysGate) _dueKeys = null; }

        /// <summary>The refusal when every re-key's place is taken and the start's leader does not hold its vault's turn.</summary>
        public const string RekeyRoomFullReason = "Maximum concurrent re-key ceremonies reached. Try again later.";

        /// <summary>Re-key ceremonies under way that one leader may have started here (an attempt and its retry).</summary>
        public const int MAX_REKEY_DKG_SESSIONS_PER_LEADER = 2;

        /// <summary>The steps a ceremony takes here, each once: its Round 2 shares made, every share for this validator received, its key made.</summary>
        public static class DkgStage
        {
            public const int Round2 = 1;
            public const int SharesIn = 2;
            public const int Done = 3;
        }

        /// <summary>Records that a ceremony went a step further here. A step already taken changes nothing, so no message keeps a place by being sent again.</summary>
        public static void MarkDkgStage(DKGSession s, int stage, long? nowSeconds = null)
        {
            lock (s.StageGate)
            {
                if (stage <= s.Stage) return;
                s.Stage = stage;
                s.LastProgressTimestamp = nowSeconds ?? TimeUtil.GetTime();
            }
        }

        /// <summary>
        /// Gives up a creation for a newcomer's start, unless it has received its shares here: marked so
        /// (<see cref="DkgStage.SharesIn"/>), or holding a share from every other participant though not yet marked. Judged
        /// and given up under the ceremony's own step lock, the lock every share is taken under (<see cref="TakeDkgShare"/>),
        /// so a share that completes it meanwhile is never thrown away.
        /// </summary>
        public static bool EvictDkg(DKGSession s)
        {
            lock (s.StageGate) return !HoldsItsShares(s) && AbortDkg(s);
        }

        /// <summary>
        /// Whether a creation has received its shares here: marked so, or holding a share from every other participant (the
        /// share handlers' own test) though not yet marked. Such a ceremony is never given up for a newcomer, nor chosen to be:
        /// it finishes at once. One that will not finish, because it could not or because it reported a share, is given up
        /// like any other: a report may come with every share taken.
        /// </summary>
        public static bool HoldsItsShares(DKGSession s)
        {
            if (s.CouldNotFinish || s.Reported) return false;
            if (s.Stage >= DkgStage.SharesIn) return true;
            var others = (s.ParticipantAddresses?.Count ?? 0) - 1;
            return others > 0 && s.ReceivedSharesJson.Count >= others; // a session with no other participant holds nothing
        }

        /// <summary>
        /// Takes a dealer's share for this validator into a ceremony, under the ceremony's step lock: a ceremony already given
        /// up takes none (what it held was cleared, and it will not finish), and an eviction judging it waits for the share.
        /// </summary>
        public static bool TakeDkgShare(DKGSession s, string dealer, string share)
        {
            lock (s.StageGate) return !s.IsAborted && s.ReceivedSharesJson.TryAdd(dealer, share);
        }

        /// <summary>
        /// How far a ceremony start's timestamp may be from this validator's clock, in seconds (a web wallet signs its
        /// start, then asks for the ceremony a while later). A start carries its leader's signature over the session
        /// id and this timestamp and nothing else, so an old one could be sent again by anybody who had seen it (every
        /// participant has): it opened a session under that leader, and since a leader's new start for a vault
        /// replaces its earlier ones, it removed the ceremony that leader was running.
        /// </summary>
        public const int DKG_START_MAX_AGE_SECONDS = 1800;

        /// <summary>
        /// How old the owner's signature on a web wallet's delegated start may be, in seconds (its
        /// <see cref="FrostDKGStartRequest.OwnerTimestamp"/>; the attempt's own time is aged at <see cref="DKG_START_MAX_AGE_SECONDS"/>).
        /// The owner signs every attempt of a creation at once, so the last one runs after the others: this covers the hour
        /// the coordinating node waits for those signatures and a slow creation among as many validators as a ceremony takes:
        /// up to ten minutes for each validator its floor can spare (51 of 512) and for the last attempt, and half a minute for
        /// each of the others, if these end at their start as nearly all that lose nobody do. It does not cover every attempt
        /// ending late: a creation whose owner's signatures are out of date before that is prepared and signed anew. Without this
        /// limit, the starts a coordinating node kept from one creation could be sent at any later time.
        /// </summary>
        public const int DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS = 12 * 3600;

        /// <summary>
        /// Why a delegated start's owner time is refused: older than <see cref="DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS"/>,
        /// or ahead of this validator's clock by more than a start may be. Null when it is in date. The limits are taken from
        /// the clock alone and the owner's time is compared with them, so every value is judged.
        /// </summary>
        public static string? DelegatedOwnerTimeRefusal(long ownerTimestamp, long nowSeconds) =>
            ownerTimestamp < nowSeconds - DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS || ownerTimestamp > nowSeconds + DKG_START_MAX_AGE_SECONDS
                ? "The owner's signature on this delegated start is out of date"
                : null;

        /// <summary>
        /// Session ids of the starts this validator has accepted, with when and under which leader, kept twice as long as a
        /// start stays fresh. An aborted or replaced ceremony keeps its entry: its start is still in date, and sent again it
        /// would open the ceremony anew. A start refused for want of the priority fee is kept apart from these
        /// (<see cref="NoteDkgStartAskedForFee"/>). A start that names a time ahead of this validator's clock is kept as from that time.
        /// Each is written down too (<see cref="UsedDkgStartStore"/>, its row): a restart does not make a used start new (<see cref="RestoreDkgStarts"/>).
        /// </summary>
        private static readonly Dictionary<string, (long At, long NamesTime, string Leader, int Row)> SeenDkgStarts = new(StringComparer.Ordinal);
        /// <summary>The same starts, oldest first: the ones past their time are dropped from the oldest end, never by reading them all.</summary>
        private static readonly SortedSet<(long At, string SessionId)> SeenDkgStartsInOrder = new(Comparer<(long At, string SessionId)>.Create(
            (a, b) => a.At != b.At ? a.At.CompareTo(b.At) : string.CompareOrdinal(a.SessionId, b.SessionId)));
        /// <summary>How many of the kept starts each leader made.</summary>
        private static readonly Dictionary<string, int> SeenDkgStartsByLeader = new(StringComparer.Ordinal);
        /// <summary>
        /// The latest time that a start forgotten before its time names, of the leaders that share an entry (<see cref="ForgottenEntryOf"/>): of those leaders, a
        /// start that names no later one is refused, as it may be the one forgotten. Made when the first is forgotten (2 MB), and written down for a restart
        /// (<see cref="UsedDkgStartStore.SaveForgotten"/>).
        /// </summary>
        private static long[]? _forgottenUpTo;
        /// <summary>By a hash with a key that this node alone has, so nobody can choose an account that shares another's entry, and the entries written down are the same leaders' after a restart.</summary>
        private static int ForgottenEntryOf(string leader) => (int)(BitConverter.ToUInt32(System.Security.Cryptography.HMACSHA256.HashData(_forgottenKey ??= UsedDkgStartStore.ForgottenKey(), System.Text.Encoding.UTF8.GetBytes(leader))) % FORGOTTEN_ENTRIES);
        private static byte[]? _forgottenKey;
        private const int FORGOTTEN_ENTRIES = 1 << 18;
        private static readonly object SeenDkgStartsGate = new();

        /// <summary>
        /// Most kept starts of one leader (those of the last two start ages). Their ids cannot be dropped while in date, so
        /// past this the leader's new start is refused until its oldest are past their time; no other leader's is. Nearly every
        /// ceremony is started a few times, so this is many vaults an hour. A creation that loses all its floor can spare may be
        /// started up to 267 times and a re-key up to 852 (FrostMPCService.MostAttemptsWithoutAFee), and a leader runs one re-key at a
        /// time. Settable for tests only.
        /// </summary>
        internal static int MaxSeenDkgStartsPerLeader = 1_000;

        /// <summary>
        /// Most kept starts of all leaders together: an account that may lead costs next to nothing, and each could have its own thousand kept. At the
        /// limit the leader with the most of them has the older half of its own forgotten, or, where each has one alone, the leader of the oldest that one. None that
        /// it signed up to the latest of those is taken any more, so none is used twice for it, and its next start is signed later. No start is
        /// refused for the starts of others: that would let one party with many accounts keep everybody's creations and re-keys out. Settable for tests only.
        /// </summary>
        internal static int MaxSeenDkgStarts = 100_000;

        public const string DkgStartsOfLeaderFullReason = "This leader has started as many ceremonies here as it may for now. Try again later.";

        /// <summary>Drops the starts past their time, oldest first. Called with <see cref="SeenDkgStartsGate"/> held.</summary>
        private static void DropExpiredDkgStarts(long nowSeconds)
        {
            if (SeenDkgStartsInOrder.Count == 0 || SeenDkgStartsInOrder.Min.At >= nowSeconds - 2 * DKG_START_MAX_AGE_SECONDS) return;
            var rows = new List<int>();
            while (SeenDkgStartsInOrder.Count > 0 && SeenDkgStartsInOrder.Min.At < nowSeconds - 2 * DKG_START_MAX_AGE_SECONDS) rows.Add(ForgetDkgStart(SeenDkgStartsInOrder.Min));
            UsedDkgStartStore.Delete(rows);
        }

        /// <summary>
        /// The same by the clean-up of every five minutes (FrostServer), a few at a time: left to the next start, however late that comes, it waited for all of
        /// them. Not part of <see cref="CleanupOldSessions"/>, which a withdrawal's signing start runs too: that one waits for no record of key ceremonies.
        /// </summary>
        internal static void DropKeyCeremonyStartsPastTheirTime(long nowSeconds) { lock (SeenDkgStartsGate) DropExpiredDkgStarts(nowSeconds); }

        /// <summary>Drops a start from memory and gives its row, for the caller to delete with the others it drops.</summary>
        private static int ForgetDkgStart((long At, string SessionId) start)
        {
            SeenDkgStartsInOrder.Remove(start);
            SeenDkgStarts.Remove(start.SessionId, out var seen);
            if (--SeenDkgStartsByLeader[seen.Leader] == 0) SeenDkgStartsByLeader.Remove(seen.Leader);
            return seen.Row;
        }

        /// <summary>Makes room at the limit of all (<see cref="MaxSeenDkgStarts"/>). Called with <see cref="SeenDkgStartsGate"/> held.</summary>
        private static void ForgetStartsForRoom()
        {
            var (leader, kept) = SeenDkgStartsByLeader.MaxBy(l => l.Value);
            if (kept == 1) leader = SeenDkgStarts[SeenDkgStartsInOrder.Min.SessionId].Leader;
            var forgotten = SeenDkgStartsInOrder.Where(s => SeenDkgStarts[s.SessionId].Leader == leader).Take(Math.Max(1, kept / 2)).ToList();
            var entry = ForgottenEntryOf(leader);
            ref var upTo = ref (_forgottenUpTo ??= new long[FORGOTTEN_ENTRIES])[entry];
            upTo = Math.Max(upTo, forgotten.Max(start => SeenDkgStarts[start.SessionId].NamesTime));
            UsedDkgStartStore.SaveForgotten(entry, upTo);                       // before their rows go: whenever this validator stops, they are known by one or the other
            UsedDkgStartStore.Delete(forgotten.Select(ForgetDkgStart).ToList());
        }

        /// <summary>
        /// A signed start took the place of a copy of it: it is kept as from the time that it names, where that is later, and anew where the copy's record was
        /// forgotten since. Its session is held by now, so it is kept whatever room its leader has left: without a record it could be taken again once it is ended.
        /// </summary>
        private static void KeepReplacingDkgStart(DKGSession kept, long nowSeconds)
        {
            lock (SeenDkgStartsGate)
            {
                if (SeenDkgStarts.TryGetValue(kept.SessionId, out var copys))
                {
                    if (kept.StartNamesTime <= copys.NamesTime) return;
                    SeenDkgStartsInOrder.Remove((copys.At, kept.SessionId));
                    var at = Math.Max(copys.At, kept.StartNamesTime);
                    SeenDkgStarts[kept.SessionId] = (at, kept.StartNamesTime, copys.Leader, UsedDkgStartStore.Replace(copys.Row, Written(kept.SessionId, at, kept.StartNamesTime, copys.Leader)));
                    SeenDkgStartsInOrder.Add((at, kept.SessionId));
                }
                else
                {
                    DropExpiredDkgStarts(nowSeconds);
                    AddDkgStart(kept.SessionId, nowSeconds, kept.LeaderAddress ?? "", kept.StartNamesTime);
                }
            }
        }

        private static UsedDkgStartStore.Start Written(string sessionId, long at, long namesTime, string leader) => new() { SessionId = sessionId, Leader = leader, At = at, NamesTime = namesTime };

        /// <summary>
        /// Keeps a start of which no record is kept, once there is room among those of all, and writes it down, unless it is in <paramref name="row"/> already.
        /// Called with <see cref="SeenDkgStartsGate"/> held.
        /// </summary>
        private static void AddDkgStart(string sessionId, long nowSeconds, string leader, long namesTime, int? row = null)
        {
            if (SeenDkgStarts.Count >= MaxSeenDkgStarts) ForgetStartsForRoom();
            var at = Math.Max(nowSeconds, namesTime);
            SeenDkgStarts.Add(sessionId, (at, namesTime, leader, row ?? UsedDkgStartStore.Add(Written(sessionId, at, namesTime, leader))));
            SeenDkgStartsInOrder.Add((at, sessionId));
            SeenDkgStartsByLeader[leader] = SeenDkgStartsByLeader.GetValueOrDefault(leader) + 1;
        }

        /// <summary>Records an accepted start. False when this session id was accepted before, or its leader has no room left.</summary>
        public static bool NoteDkgStart(string sessionId, long nowSeconds, string? leaderAddress = null) => NoteDkgStart(sessionId, nowSeconds, leaderAddress, out _);

        /// <summary>
        /// Records an accepted start. False when this session id was accepted before (<paramref name="refusal"/> null), or
        /// when it has no room (<see cref="DkgStartRecordRefusal"/>; <paramref name="refusal"/> says why). The room is judged with the
        /// start's insertion, under one lock: starts recorded at the same time
        /// cannot pass the limit between them. <paramref name="namesTime"/> is the time the start names.
        /// </summary>
        public static bool NoteDkgStart(string sessionId, long nowSeconds, string? leaderAddress, out string? refusal, long? namesTime = null)
        {
            refusal = null;
            lock (SeenDkgStartsGate)
            {
                DropExpiredDkgStarts(nowSeconds);
                var leader = leaderAddress ?? "";
                if (SeenDkgStarts.ContainsKey(sessionId)) return false;
                if ((refusal = DkgStartRecordRefusal(leader, nowSeconds, namesTime)) != null) return false;
                AddDkgStart(sessionId, nowSeconds, leader, namesTime ?? nowSeconds);
                return true;
            }
        }

        /// <summary>
        /// What this validator knew of the starts before it stopped: those it took and those it refused, for as long as it would have known them.
        /// The refused ones are used from now on, for their own leader alone as before. Of those that were forgotten at the limit of all, the times up
        /// to which their leaders' are refused. Called before the first request is served.
        /// </summary>
        internal static void RestoreDkgStarts(long nowSeconds)
        {
            lock (SeenDkgStartsGate)
            {
                _forgottenKey ??= UsedDkgStartStore.ForgottenKey();             // before the times are read: they are of no use without it
                foreach (var (entry, upTo) in UsedDkgStartStore.LoadForgotten(nowSeconds - 2 * DKG_START_MAX_AGE_SECONDS))
                    if (entry is >= 0 and < FORGOTTEN_ENTRIES)
                        (_forgottenUpTo ??= new long[FORGOTTEN_ENTRIES])[entry] = Math.Max(_forgottenUpTo[entry], Math.Min(upTo, nowSeconds + DKG_START_MAX_AGE_SECONDS));
                var (starts, ofNoUse) = (UsedDkgStartStore.Load(), new List<int>());
                // One start has two rows where a change of its first one failed and it was written anew: the later one stands, which comes last here.
                var stands = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var start in starts.Where(s => s.RefusedSigner == null && s.SessionId != null)) stands[start.SessionId] = start.Id;
                foreach (var start in starts)
                {
                    // No further ahead than a start may name, where this computer's clock was set right since: it would be kept for that much longer.
                    var (at, leader) = (Math.Min(start.At, nowSeconds + DKG_START_MAX_AGE_SECONDS), start.Leader ?? "");
                    if (!IsDkgSessionId(start.SessionId) || at < nowSeconds - 2 * DKG_START_MAX_AGE_SECONDS || (start.RefusedSigner == null && stands[start.SessionId] != start.Id)) ofNoUse.Add(start.Id);
                    else if (start.RefusedSigner == null) { if (!SeenDkgStarts.ContainsKey(start.SessionId)) AddDkgStart(start.SessionId, at, leader, Math.Min(start.NamesTime, at), start.Id); }
                    else if (AskedForFee(start.SessionId, leader).All(s => s.Signer != start.RefusedSigner))
                        AddDkgStartAskedForFee(new StartAskedForFee(start.SessionId, leader, at, start.RefusedSigner) { GivenUp = true, Unknown = start.Unknown, Row = start.Id }, start.Holds, nowSeconds);
                }
                UsedDkgStartStore.Delete(ofNoUse);
            }
        }

        /// <summary>
        /// How long a start refused for want of the priority fee may still be taken when its coordinator asks again, in seconds: a
        /// coordinator's tries of one start share its limit for a single request (FrostMPCService.SendRetryingBusy).
        /// </summary>
        public const int DKG_FEE_ASKED_SECONDS = 30;

        /// <summary>A start refused for want of the priority fee or of a place: when, the key that signed it in full, and whether its coordinator gave it up.</summary>
        private sealed record StartAskedForFee(string SessionId, string Leader, long At, string Signer)
        {
            public bool GivenUp { get; set; }
            /// <summary>Nothing was known here of the start when it was given up (<see cref="MayGiveUpUnknownDkgStart"/>).</summary>
            public bool Unknown { get; init; }
            /// <summary>Its row in <see cref="UsedDkgStartStore"/>.</summary>
            public int Row { get; init; }
        }

        /// <summary>One leader's refused starts, oldest first, and what its account held on chain at the last of them.</summary>
        private sealed class LeadersRefusedStarts
        {
            public readonly List<StartAskedForFee> Starts = new(1);
            public decimal Holds;
        }

        /// <summary>The refused starts by leader. Under <see cref="SeenDkgStartsGate"/>.</summary>
        private static readonly Dictionary<string, LeadersRefusedStarts> DkgStartsAskedForFee = new(StringComparer.Ordinal);
        private static int _dkgStartsAskedForFee;

        /// <summary>
        /// Most refused starts kept of one leader, and of all. A refusal costs its sender no place and no fee, and each was kept for an
        /// hour, a thousand a leader, for as many leaders as asked. A coordinator needs those of the creation it runs, so a leader has as
        /// many as that has attempts at most: past its own limit a leader's oldest goes, and past the limit of all the oldest of the leader
        /// that holds least on chain for each start kept of it. What a start is kept for is the place its leader pays
        /// <see cref="DkgPriorityFeePerPlace"/> for, so that leader holds more than the fee; to have its start forgotten, others must have
        /// held as much, when they were refused, for each of all the starts kept here.
        /// Not judged by the network a start came from: anyone may send on a copy from a network of their own.
        /// </summary>
        internal static int MaxDkgStartsAskedForFeePerLeader => VerifiedXCore.Bitcoin.Services.FrostMPCService.MaxDelegatedDkgAttempts;
        /// <summary>See <see cref="MaxDkgStartsAskedForFeePerLeader"/>. Settable for tests only.</summary>
        internal static int MaxDkgStartsAskedForFee = 10_000;

        /// <summary>
        /// Records a start refused here for want of the priority fee (<see cref="DkgPriorityFee"/>), or of a place its leader or its
        /// network may still hold. Its coordinator gives that attempt
        /// up, pays, and comes back with a new start; with nothing kept of the first, a copy of it sent on by a participant
        /// once the fee was mined took the place the fee was paid for, and the new start was asked for a second fee. The start may
        /// be asked again for <see cref="DKG_FEE_ASKED_SECONDS"/>, and is used after that, or once its coordinator gives it up
        /// (<see cref="GiveUpDkgStartAskedForFee"/>). Used for its own leader alone: an id without a leader's tag can be put on a
        /// start of another's, whose refusal must not use up, or give up, the first leader's. <paramref name="holds"/> is what the
        /// leader's account holds on chain (read here unless given).
        /// </summary>
        /// <remarks>
        /// One is kept for each key that signed a start under the id, <paramref name="contentSigner"/>: with the first alone kept, a coordinator the
        /// owner delegated to before, refused under a plain id first, left the start of the one that goes on with the creation unknown here, and it
        /// could not be given up. With <paramref name="givenUp"/> it is given up at once.
        /// </remarks>
        public static void NoteDkgStartAskedForFee(string sessionId, long nowSeconds, string leaderAddress, string contentSigner, decimal? holds = null, bool givenUp = false, bool unknown = false)
        {
            // One that may lead by its seat, or by a move it has open, whatever its account holds, counts as one that holds the least a leader needs.
            var balance = holds ?? Math.Max(MinDkgLeaderBalance, LeaderBalanceNow(leaderAddress, nowSeconds));
            lock (SeenDkgStartsGate)
            {
                if (AskedForFee(sessionId, leaderAddress).FirstOrDefault(s => s.Signer == contentSigner) is { } known) { known.GivenUp |= givenUp; return; }
                var row = UsedDkgStartStore.Add(new() { SessionId = sessionId, Leader = leaderAddress, At = nowSeconds, RefusedSigner = contentSigner, Holds = balance, Unknown = unknown });
                AddDkgStartAskedForFee(new StartAskedForFee(sessionId, leaderAddress, nowSeconds, contentSigner) { GivenUp = givenUp, Unknown = unknown, Row = row }, balance, nowSeconds);
            }
        }

        /// <summary>Called with <see cref="SeenDkgStartsGate"/> held.</summary>
        private static void AddDkgStartAskedForFee(StartAskedForFee start, decimal balance, long nowSeconds)
        {
            // Those past their time are of no use to anybody (a start that old is refused for its age): dropped when the room is needed.
            bool Expired(StartAskedForFee s) => s.At < nowSeconds - 2 * DKG_START_MAX_AGE_SECONDS;
            if (_dkgStartsAskedForFee >= MaxDkgStartsAskedForFee)
            {
                var rows = new List<int>();
                foreach (var kept in DkgStartsAskedForFee.Values.Where(kept => Expired(kept.Starts[0])).ToList())
                    while (kept.Starts.Count > 0 && Expired(kept.Starts[0])) rows.Add(Drop(kept, 0));
                UsedDkgStartStore.Delete(rows);
            }
            if (!DkgStartsAskedForFee.TryGetValue(start.Leader, out var own)) DkgStartsAskedForFee[start.Leader] = own = new LeadersRefusedStarts();
            own.Holds = balance;
            own.Starts.Add(start);
            _dkgStartsAskedForFee++;
            if (own.Starts.Count > MaxDkgStartsAskedForFeePerLeader) DropOldest(own);
            // Judged with this one among them: a leader that holds less than any other for each start loses its own, not another's.
            if (_dkgStartsAskedForFee > MaxDkgStartsAskedForFee)
                DropOldest(DkgStartsAskedForFee.Values.MinBy(kept => (kept.Holds / kept.Starts.Count, -kept.Starts.Count, kept.Starts[0].At))!);
        }

        /// <summary>The oldest that was not known here goes first: a participant may pass on what ended attempts that this validator was not in, and must not have a start refused here forgotten by it.</summary>
        private static void DropOldest(LeadersRefusedStarts of) => UsedDkgStartStore.Delete(Drop(of, Math.Max(0, of.Starts.FindIndex(s => s.Unknown))));

        /// <summary>Drops one from memory and gives its row, for the caller to delete.</summary>
        private static int Drop(LeadersRefusedStarts of, int at)
        {
            var (leader, row) = (of.Starts[at].Leader, of.Starts[at].Row);
            of.Starts.RemoveAt(at);
            _dkgStartsAskedForFee--;
            if (of.Starts.Count == 0) DkgStartsAskedForFee.Remove(leader);
            return row;
        }

        /// <summary>The refused starts kept of this leader under this id, one for each key that signed one. Called with <see cref="SeenDkgStartsGate"/> held.</summary>
        private static IEnumerable<StartAskedForFee> AskedForFee(string sessionId, string leaderAddress) =>
            DkgStartsAskedForFee.TryGetValue(leaderAddress, out var kept) ? kept.Starts.Where(s => s.SessionId == sessionId) : Enumerable.Empty<StartAskedForFee>();

        /// <summary>A start signed in full that this validator is working on, for as long as the request with it.</summary>
        private sealed record DkgStartInWork(string SessionId, string Leader, string Signer) : IDisposable
        {
            public void Dispose() { lock (SeenDkgStartsGate) DkgStartsInWork.Remove(this); }
        }

        /// <summary>Those starts, one entry for each request. Under <see cref="SeenDkgStartsGate"/>.</summary>
        private static readonly List<DkgStartInWork> DkgStartsInWork = new();

        /// <summary>
        /// A start of <paramref name="leaderAddress"/>, signed in full by <paramref name="contentSigner"/>, is worked on here until what is
        /// returned is disposed of: its coordinator may give it up meanwhile, as one refused for want of the fee
        /// (<see cref="GiveUpDkgStartAskedForFee"/>), and it is not kept then. Unlike such a one it may be asked again at any time.
        /// </summary>
        public static IDisposable WorkOnDkgStart(string sessionId, string leaderAddress, string contentSigner)
        {
            var start = new DkgStartInWork(sessionId, leaderAddress, contentSigner);
            lock (SeenDkgStartsGate) DkgStartsInWork.Add(start);
            return start;
        }

        /// <summary>
        /// The keys that signed in full a start of <paramref name="leaderAddress"/> under this id that this validator refused for want of the
        /// fee, or is working on now. Several only under an id without a coordinator's tag, which any coordinator the leader ever delegated to
        /// may put on a start of its own.
        /// </summary>
        public static List<string> SignersOfDkgStartAskedForFee(string sessionId, string leaderAddress)
        {
            lock (SeenDkgStartsGate)
                return AskedForFee(sessionId, leaderAddress).Select(s => s.Signer).Concat(DkgStartsInWork.Where(s => s.SessionId == sessionId && s.Leader == leaderAddress).Select(s => s.Signer))
                    .Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// A start of <paramref name="leaderAddress"/> refused here for want of the fee, or worked on now, is given up by its coordinator: used
        /// from now on, as is every other start of that leader under the id: another coordinator's could take the place that is paid for. Gives the session held under its id now, if any, for the caller to give up: not one that another key than
        /// <paramref name="signedBy"/> signed in full, unless that is the leader's own. So is one this validator knows nothing of, with <paramref name="unknown"/>.
        /// </summary>
        public static DKGSession? GiveUpDkgStartAskedForFee(string sessionId, string leaderAddress, string signedBy, bool unknown = false)
        {
            if (unknown || SignersOfDkgStartAskedForFee(sessionId, leaderAddress).Count > 0) NoteDkgStartAskedForFee(sessionId, TimeUtil.GetTime(), leaderAddress, signedBy, givenUp: true, unknown: unknown);
            // A copy being settled now is waited for; one settled later finds the start used.
            return HeldDkg(sessionId) is { } held && string.Equals(held.LeaderAddress, leaderAddress, StringComparison.Ordinal)
                && (!held.LeaderSigned || IsTheLeadersOr(held.ContentSigner, signedBy, leaderAddress)) ? held : null;
        }

        /// <summary>
        /// Whether <paramref name="signedBy"/> may give up a start of <paramref name="leaderAddress"/> that this validator knows nothing of: its request
        /// was lost, or it was refused before its signatures were looked at. A copy of it, sent on by a participant, was taken for as long as it was
        /// recent, and held one of the leader's places. The id must be the leader's, or name no leader, and name <paramref name="signedBy"/> where that
        /// is not the leader itself; it is not that of a start taken before; and the leader has an account that may lead a ceremony, or, where the start was a
        /// re-key's of <paramref name="rekeyOf"/>, has a move of that vault open, which its owner leads whatever its account holds. It is kept as a refused start is
        /// (<see cref="NoteDkgStartAskedForFee"/>).
        /// </summary>
        public static bool MayGiveUpUnknownDkgStart(string sessionId, string leaderAddress, string signedBy, string? rekeyOf = null)
        {
            if (!IsDkgSessionId(sessionId) || FrostDkgLeaderAuth.IsReserved(sessionId)) return false;
            if (FrostDkgLeaderAuth.IsTagged(sessionId) && !sessionId.StartsWith(FrostDkgLeaderAuth.LeaderTag(leaderAddress), StringComparison.Ordinal)) return false;
            if (!string.Equals(signedBy, leaderAddress, StringComparison.Ordinal) && !string.Equals(FrostDkgLeaderAuth.CoordinatorTagOf(sessionId), FrostDkgLeaderAuth.CoordinatorTag(signedBy), StringComparison.Ordinal)) return false;
            return !DkgStartWasSeen(sessionId) && (LeaderBalanceRefusal(leaderAddress) == null || RekeyLeaderRefusal(leaderAddress) == null
                || (VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(rekeyOf) is { MoveRequestedAtVfxHeight: > 0 } move && string.Equals(move.MoveRequestedBy, leaderAddress, StringComparison.Ordinal)));
        }

        /// <summary>
        /// What the checks of a leader's messages that give up starts not known here are counted in (FrostSignatureChecks.TakeForSession): its refused
        /// starts. While none are kept a new object each time, and the leader's count over all sessions alone.
        /// </summary>
        public static object ChecksOfUnknownStarts(string leaderAddress)
        {
            lock (SeenDkgStartsGate) return DkgStartsAskedForFee.TryGetValue(leaderAddress, out var kept) ? kept : new object();
        }

        /// <summary>
        /// Whether <paramref name="signedBy"/> gave up before what it may give up under this id, where no session and no place is held for it: its
        /// start, or every start where it is the leader. None of them is taken any more, so a further message of its has nothing left to do.
        /// </summary>
        public static bool GaveUpDkgStart(string sessionId, string leaderAddress, string signedBy)
        {
            lock (SeenDkgStartsGate) return AskedForFee(sessionId, leaderAddress).Any(s => s.GivenUp && s.Signer == signedBy);
        }

        /// <summary>Whether a message signed by <paramref name="signedBy"/> speaks for what <paramref name="contentSigner"/> (the leader itself where null) signed: that key's, or the leader's.</summary>
        internal static bool IsTheLeadersOr(string? contentSigner, string signedBy, string leaderAddress) =>
            string.Equals(signedBy, leaderAddress, StringComparison.Ordinal) || string.Equals(signedBy, contentSigner, StringComparison.Ordinal);

        /// <summary>Whether a start of <paramref name="leaderAddress"/> under this id was given up before it was kept (<see cref="GiveUpDkgStartAskedForFee"/>).</summary>
        private static bool DkgStartWasGivenUp(string sessionId, string? leaderAddress)
        {
            lock (SeenDkgStartsGate) return !string.IsNullOrEmpty(leaderAddress) && AskedForFee(sessionId, leaderAddress).Any(s => s.GivenUp);
        }

        /// <summary>
        /// Why a new start of <paramref name="leaderAddress"/>, which names <paramref name="namesTime"/> (now unless given), cannot be recorded now, or null: its leader has as many as it may
        /// (<see cref="MaxSeenDkgStartsPerLeader"/>), or had one that names as late a time forgotten (<see cref="MaxSeenDkgStarts"/>).
        /// </summary>
        public static string? DkgStartRecordRefusal(string? leaderAddress, long nowSeconds, long? namesTime = null)
        {
            lock (SeenDkgStartsGate)
            {
                DropExpiredDkgStarts(nowSeconds);
                var leader = leaderAddress ?? "";
                return SeenDkgStartsByLeader.GetValueOrDefault(leader) >= MaxSeenDkgStartsPerLeader
                    || (_forgottenUpTo != null && (namesTime ?? nowSeconds) <= _forgottenUpTo[ForgottenEntryOf(leader)]) ? DkgStartsOfLeaderFullReason : null;
            }
        }

        /// <summary>
        /// Whether a start of this session id is used: accepted before, or, of <paramref name="leaderAddress"/>, refused for the fee and
        /// no longer to be asked again (<see cref="NoteDkgStartAskedForFee"/>).
        /// </summary>
        public static bool DkgStartWasSeen(string? sessionId, string? leaderAddress = null, long? nowSeconds = null)
        {
            if (string.IsNullOrEmpty(sessionId)) return false;
            lock (SeenDkgStartsGate)
                return SeenDkgStarts.ContainsKey(sessionId)
                    || (!string.IsNullOrEmpty(leaderAddress) && AskedForFee(sessionId, leaderAddress).Any(asked => asked.GivenUp || (nowSeconds ?? TimeUtil.GetTime()) - asked.At > DKG_FEE_ASKED_SECONDS));
        }

        /// <summary>
        /// Whether the signed start of <paramref name="leaderAddress"/> (<paramref name="signedHash"/>) may replace the session
        /// held under its id: one that a copy without the leader's full signature opened under the same leader, unless it is
        /// that very start (then it is only marked signed). Never a signed session, a finished one or one that reported a share:
        /// a session that reported and was then replaced by a signed copy of its own start attested a key its reports still
        /// opened. Never a session another leader holds: a session id is its first leader's, and a start signed by any other
        /// key ended a web wallet's ceremony (unsigned, under a plain id) at every participant that received it.
        /// </summary>
        public static bool SignedStartReplaces(DKGSession held, string signedHash, string? leaderAddress) =>
            !held.LeaderSigned && !held.IsCompleted && !held.Reported && held.StartBodyHash != signedHash
            && !string.IsNullOrEmpty(leaderAddress) && string.Equals(held.LeaderAddress, leaderAddress, StringComparison.Ordinal);

        /// <summary>The session held under this id that the signed start of this leader may replace, or null.</summary>
        public static DKGSession? SessionSignedStartReplaces(string sessionId, string signedHash, string? leaderAddress) =>
            DKGSessions.TryGetValue(sessionId, out var held) && SignedStartReplaces(held, signedHash, leaderAddress) ? held : null;

        /// <summary>
        /// The leader's signed start (<paramref name="kept"/>, <paramref name="signedHash"/>) takes the place of a session of
        /// the same id that a copy without the leader's full signature opened (<see cref="SignedStartReplaces"/>): a participant
        /// could otherwise open a validator's session first with content of its choosing, or the leader's own content with a
        /// Round 2 set of its own, and the leader's start was refused or ran on that set. Called once every other check of the
        /// start has passed, the leader's signatures among them. The held session is swapped out only if it is still the one
        /// that was judged (two replacements at once: one wins), and it is given up only once <paramref name="settle"/> has
        /// settled the start's place; when that fails it is put back as it was. Null when there was nothing to replace (or
        /// another replacement got there first), or the start was given up meanwhile, true when the start took its place, false when it was refused for room.
        /// </summary>
        public static bool? ReplaceWithSignedStart(DKGSession kept, string signedHash, Func<DKGSession, bool> settle) =>
            ReplaceWithSignedStart(kept, signedHash, settle, TimeUtil.GetTime(), out _);

        /// <summary>
        /// <see cref="ReplaceWithSignedStart(DKGSession, string, Func{DKGSession, bool})"/>, with everything a start kept fresh is
        /// settled by (<see cref="KeepDkgStart"/>): its leader's and network's places counted again before <paramref name="settle"/> settles
        /// its room place. The swap, the settlements and the putting back of the held session on a refusal are one step under the lock
        /// every place settles under: no other start settles against the place the held session gives up meanwhile, and the
        /// held session is never put back beside a start that took its place. <paramref name="outcome"/> is what became of the start.
        /// </summary>
        public static bool? ReplaceWithSignedStart(DKGSession kept, string signedHash, Func<DKGSession, bool> settle, long nowSeconds, out DkgKeep outcome)
        {
            outcome = DkgKeep.HeldAlready;
            if (!DKGSessions.TryGetValue(kept.SessionId, out var held)) return null;
            // The held session's gate is kept throughout, so no share batch is taken (and nothing reported or finished) in it
            // between its judgement and its end; one busy with a batch has done something, and is not replaced.
            if (!held.Gate.Wait(0)) return null;
            try
            {
                if (!SignedStartReplaces(held, signedHash, kept.LeaderAddress)) return null;
                lock (DkgPlaceGate)
                {
                    if (DkgStartWasGivenUp(kept.SessionId, kept.LeaderAddress) || !DKGSessions.TryUpdate(kept.SessionId, kept, held)) return null;
                    outcome = DkgKeep.RoomFull;
                    try { outcome = SettleKept(kept, settle, nowSeconds, out _); }
                    finally
                    {
                        // Refused, or a read it is judged by failed: the start gave its place back, and the held session keeps
                        // the place it had, unless it ended meanwhile.
                        if (outcome == DkgKeep.Kept || !PutBack(held)) AbortDkg(held);
                    }
                    if (outcome == DkgKeep.Kept)
                    {
                        KeepReplacingDkgStart(kept, nowSeconds);
                        SavePlacesKeptFor(kept.LeaderAddress);
                    }
                    return outcome == DkgKeep.Kept;
                }
            }
            finally { held.Gate.Release(); }
        }

        /// <summary>What became of a start that passed every check of its own (<see cref="KeepDkgStart"/>).</summary>
        public enum DkgKeep
        {
            /// <summary>Its session is kept, holds its places, and its id is recorded as used.</summary>
            Kept,
            /// <summary>A session is held under its id: a copy of it, or another start, got here first.</summary>
            HeldAlready,
            /// <summary>Its id was used by a start whose session is gone.</summary>
            UsedBefore,
            /// <summary>No start of its leader can be recorded now (<see cref="DkgStartRecordRefusal"/>).</summary>
            LeaderRecordFull,
            /// <summary>Its leader runs a ceremony for the same UID that it signed in full, and this start was not.</summary>
            LeaderSignedOneRuns,
            /// <summary>Its leader or its network holds as many places as its cap.</summary>
            LeaderPlacesFull,
            /// <summary>No place of its room was left to take.</summary>
            RoomFull,
            /// <summary>Its leader's earlier ceremony for the same UID has all its shares here, or its key: it is that one's (<see cref="HoldsItsShares"/>).</summary>
            EarlierOneFinishes,
        }

        /// <summary>
        /// Keeps a start's session, in one step under the lock every place settles under: the id is free, the leader's record has room,
        /// the leader's earlier sessions for the UID are replaced, the leader's and the network's places are counted with it
        /// (<see cref="SettleLeaderPlaces"/>) and its room place is settled (<paramref name="settle"/>). Only a start kept is recorded
        /// as used. One refused leaves everything as it was: a copy of the leader's start, sent on by a participant from a
        /// network whose places were taken, had its id recorded and was then refused, and the leader's own start was refused as
        /// used for an hour. Nobody sees a session here before it is settled (<see cref="HeldDkg"/>).
        /// </summary>
        public static DkgKeep KeepDkgStart(DKGSession kept, Func<DKGSession, bool> settle, long nowSeconds, out int superseded)
        {
            superseded = 0;
            lock (DkgPlaceGate)
            {
                if (DKGSessions.ContainsKey(kept.SessionId)) return DkgKeep.HeldAlready;
                if (DkgStartWasSeen(kept.SessionId, kept.LeaderAddress, nowSeconds)) return DkgKeep.UsedBefore;
                if (DkgStartRecordRefusal(kept.LeaderAddress, nowSeconds, kept.StartNamesTime) != null) return DkgKeep.LeaderRecordFull;
                if (!DKGSessions.TryAdd(kept.SessionId, kept)) return DkgKeep.HeldAlready;
                var outcome = SettleKept(kept, settle, nowSeconds, out superseded);
                if (outcome == DkgKeep.Kept)
                {
                    NoteDkgStart(kept.SessionId, nowSeconds, kept.LeaderAddress, out _, kept.StartNamesTime);
                    SavePlacesKeptFor(kept.LeaderAddress);
                }
                return outcome;
            }
        }

        /// <summary>
        /// Settles a session just put under its id, called with the lock every place settles under held: its leader's earlier sessions for
        /// the UID give way to it, and its places are counted. When one of them refuses it, it is taken out again and its leader's
        /// earlier sessions are put back. What it replaces, its leader's sessions for the UID, an attempt at the same vault whose place it takes, and another
        /// leader's whose place it takes, is ended last, all of it or none, judged again under the step locks (<see cref="EndTogether"/>): one that received its
        /// shares meanwhile finishes, and the new start is refused; where it is the one whose place it takes, the next in line gives its own. What is dropped
        /// to have the memory for it goes after that.
        /// </summary>
        private static DkgKeep SettleKept(DKGSession kept, Func<DKGSession, bool> settle, long nowSeconds, out int superseded)
        {
            superseded = 0;
            var (outcome, takenOut, replaces) = (DkgKeep.RoomFull, new List<DKGSession>(), new List<(DKGSession Session, bool WithItsShares, DkgKeep Refuses)>());
            var inPlaceOf = kept.InPlaceOf = new List<DKGSession>();
            KeptDkgPlace? place = null;
            var (takenBy, takenAt, starts, network, signer) = ("", 0L, 0, (string?)null, (string?)null);
            void Replaces(DKGSession s, bool withItsShares, DkgKeep refuses)
            {
                if (s.SessionId != null && DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(s.SessionId, s))) takenOut.Add(s);
                replaces.Add((s, withItsShares, refuses));
            }
            // Another's place that it takes in its room is out of the room from here on, and ends with the rest.
            bool HasPlace()
            {
                if (!settle(kept)) return false;
                foreach (var other in inPlaceOf) Replaces(other, GivesPlaceWithItsShares(kept, other), DkgKeep.RoomFull);
                return true;
            }
            // Its place counts for all the ceremony will hold here (FullCeremonyBytes), so its room is made now or not at all.
            var dropped = new List<DKGSession>();
            bool HasMemory()
            {
                dropped.Clear();
                lock (DkgMemoryGate) return DropForRoom(kept, 0, nowSeconds, dropped);
            }
            try
            {
                // One key is kept here for a UID. With the shares of an earlier ceremony in, its key is the one, and this start could not keep another.
                // Read once: one that finishes from here on is judged with the others at the end. One that its leader did not sign in full gives way to one
                // that it did whatever it has: anybody may have opened it, with shares of their own making.
                var ofTheUid = OwnDkgSessions(kept.SmartContractUID, kept.LeaderAddress, kept.SessionId, kept.LeaderSigned)
                    .Select(s => (Session: s, WithItsShares: kept.LeaderSigned && !s.LeaderSigned)).ToList();
                if (ofTheUid.Any(s => !GivesWay(s.Session, s.WithItsShares))) return outcome = DkgKeep.EarlierOneFinishes;
                foreach (var (session, withItsShares) in ofTheUid) Replaces(session, withItsShares, DkgKeep.EarlierOneFinishes);
                var last = EarlierRekeyAttempt(kept.RekeyOf, kept.LeaderAddress, kept.LeaderSigned, kept.LeaderSignedTime, kept.StartNamesTime, kept.SessionId, nowSeconds);
                if (last != null) Replaces(last, false, DkgKeep.RoomFull);
                superseded = takenOut.Count;
                // The place kept for this leader is this start's: one for one, so its room is not settled again.
                if (KeptPlaceFor(kept, nowSeconds) is { } itsOwn)
                {
                    (takenBy, takenAt, starts, network, signer) = (itsOwn.TakenBy, itsOwn.TakenAt, itsOwn.Starts, itsOwn.SourceIp, itsOwn.ContentSigner);
                    TakePlace(place = itsOwn, kept, nowSeconds);
                }
                if (!KeepsItsPlaceAfterStart(kept)) return outcome = DkgKeep.LeaderSignedOneRuns;
                if (!SettleLeaderPlaces(kept, nowSeconds)) return outcome = DkgKeep.LeaderPlacesFull;
                while (true)
                {
                    if ((place == null && !HasPlace()) || !HasMemory()) return outcome = DkgKeep.RoomFull;
                    if (EndTogether(replaces) is not { } refuses) return outcome = DkgKeep.Kept;
                    // The one whose place it takes has its shares by now, or its key: it goes on, and the next in line is chosen. It is not chosen again, so
                    // there is an end to it.
                    if (!inPlaceOf.Remove(refuses.Session)) return outcome = refuses.Refuses;
                    replaces.Remove(refuses);
                    takenOut.Remove(refuses.Session);
                    PutBack(refuses.Session);
                }
            }
            finally
            {
                kept.InPlaceOf = null;
                // Refused, or a read it is judged by failed: it holds nothing here.
                if (outcome != DkgKeep.Kept)
                {
                    AbortDkg(kept);
                    DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(kept.SessionId, kept));
                    foreach (var session in takenOut) PutBack(session);
                    superseded = 0;
                    if (place != null) (place.TakenBy, place.TakenAt, place.Starts, place.SourceIp, place.ContentSigner) = (takenBy, takenAt, starts, network, signer);
                }
                // Kept: the earlier sessions it replaced are ended, and what was still being read for them with them.
                else
                {
                    dropped.ForEach(DropDkg);
                    inPlaceOf.ForEach(KeepNoPlaceOf);
                    KeepPlaceIfPaid(kept, place, nowSeconds);
                }
            }
        }

        /// <summary>
        /// Ends all of these or none, each judged under its step lock and ended with the locks of all of them held. One that has its key, or has received its
        /// shares here and does not give way with them, refuses, and is returned; null where all are ended.
        /// </summary>
        private static (DKGSession Session, bool WithItsShares, DkgKeep Refuses)? EndTogether(IReadOnlyList<(DKGSession Session, bool WithItsShares, DkgKeep Refuses)> ones, int at = 0)
        {
            if (at == ones.Count) return null;
            lock (ones[at].Session.StageGate)
            {
                if (!GivesWay(ones[at].Session, ones[at].WithItsShares)) return ones[at];
                var refuses = EndTogether(ones, at + 1);
                if (refuses == null) AbortDkg(ones[at].Session);
                return refuses;
            }
        }

        /// <summary>Puts a session that a start was to replace back under its id, unless it has ended meanwhile: whoever ended it found it gone from there. False then, and where another is held under the id.</summary>
        private static bool PutBack(DKGSession session)
        {
            lock (session.StageGate) return !session.IsAborted && DKGSessions.TryAdd(session.SessionId, session);
        }

        /// <summary>Whether a ceremony gives way: ended already, or not finished and, unless it does so <paramref name="withItsShares"/>, without its shares. Under its step lock.</summary>
        private static bool GivesWay(DKGSession session, bool withItsShares) => session.IsAborted || (!session.IsCompleted && (withItsShares || !HoldsItsShares(session)));

        /// <summary>A creation, and an S3C vault's move, gives its place to <paramref name="start"/> only while it has not received its shares; another re-key at any time.</summary>
        private static bool GivesPlaceWithItsShares(DKGSession start, DKGSession one) => !string.IsNullOrEmpty(start.RekeyOf) && !IsS3CMove(one.RekeyOf);

        /// <summary>
        /// How long after a start took a place that is kept (<see cref="KeptDkgPlace"/>) it is that leader's for the next one, in seconds. An attempt that fails is over
        /// in about six minutes at the most (FrostMPCService.RunDkgAttempt: the limits of its steps one after another), and the next start
        /// comes at once after it.
        /// </summary>
        public const int DKG_PLACE_KEPT_SECONDS = 600;

        /// <summary>The places kept (<see cref="KeptDkgPlace"/>). Replaced as a whole under <see cref="DkgPlaceGate"/>, read without it.</summary>
        private static volatile KeptDkgPlace[] KeptDkgPlaces = Array.Empty<KeptDkgPlace>();

        /// <summary>Every ceremony held here, and the places kept for a leader's next start: what the places taken are counted over.</summary>
        public static IEnumerable<DKGSession> DkgPlaceHolders() => DKGSessions.Values.Concat(KeptDkgPlaces);

        /// <summary>
        /// How long a re-key's place is kept, in seconds, from the last start that its leader held the vault's turn at. Six minutes, the most an
        /// attempt takes, for each validator that its floor can spare (<see cref="DKGSession.RekeyFloor"/>), and an hour for the attempts that are refused.
        /// </summary>
        internal static long RekeyPlaceKeptSeconds(double floor)
        {
            var validators = CeremonyValidatorsNow();
            return 3600 + 360L * (validators - FrostDkgAttestation.RequiredParticipants(validators, floor));
        }

        /// <summary>
        /// Of the <paramref name="slots"/> places that stay with their re-keys (<see cref="RekeyPlaceToTake"/>), for how long the one numbered
        /// <paramref name="slot"/> stays with this one: a third of them for as long as the longest re-key takes, a third for a sixth of that,
        /// about an hour, and a third for a sixth of that again. With each of them given for hours, a few leaders that held on and never made a
        /// key kept every re-key out that took longer than its leader's turn, which one validator that fails slowly is enough for.
        /// </summary>
        private static long StaysFor(KeptDkgPlace rekey, int slot, int slots) => RekeyPlaceKeptSeconds(rekey.RekeyFloor) / (3 * slot / slots) switch { 0 => 1, 1 => 6, _ => 36 };

        /// <summary>Whether a kept place is its leader's still: not given up, and within the starts, or for a re-key the time, that it is kept for.</summary>
        private static bool IsKept(KeptDkgPlace place, long nowSeconds) => !place.IsAborted && (string.IsNullOrEmpty(place.RekeyOf)
            ? place.Starts < VerifiedXCore.Bitcoin.Services.FrostMPCService.MaxCreationAttempts(CeremonyValidatorsNow())
            : nowSeconds - place.PaidAt <= RekeyPlaceKeptSeconds(place.RekeyFloor));

        /// <summary>Whether a kept place waits for its leader's next start: within its time, and the start that took it last is under way here no more.</summary>
        private static bool WaitsForItsLeader(KeptDkgPlace place, long nowSeconds) => nowSeconds - place.TakenAt <= DKG_PLACE_KEPT_SECONDS && IsKept(place, nowSeconds)
            && !(DKGSessions.TryGetValue(place.TakenBy, out var last) && DkgIsUnderWay(last, nowSeconds));

        /// <summary>
        /// The place kept here for the next start of <paramref name="leaderAddress"/>, a creation's that it signed in full, or a re-key's of the
        /// same vault, or null. Of several, one whose ceremony has ended before one whose ceremony only went no step further and may go on;
        /// then the one kept longest.
        /// </summary>
        internal static KeptDkgPlace? KeptPlaceFor(string? leaderAddress, bool leaderSigned, string? rekeyOf, long nowSeconds) =>
            !leaderSigned || string.IsNullOrEmpty(leaderAddress) ? null
                : KeptDkgPlaces.Where(p => string.Equals(p.KeptFor, leaderAddress, StringComparison.Ordinal) && string.Equals(p.RekeyOf ?? "", rekeyOf ?? "", StringComparison.Ordinal) && WaitsForItsLeader(p, nowSeconds))
                    .OrderBy(p => DKGSessions.TryGetValue(p.TakenBy, out var last) && !last.IsCompleted).ThenBy(p => p.TakenAt).FirstOrDefault();

        private static KeptDkgPlace? KeptPlaceFor(DKGSession kept, long nowSeconds) => KeptPlaceFor(kept.LeaderAddress, kept.LeaderSigned, kept.RekeyOf, nowSeconds);

        /// <summary>
        /// The start of <paramref name="by"/> takes the place kept for its leader. It counts with that start's network while it waits for the
        /// next one, and the key that start's leader signs with may give it back. Called with <see cref="DkgPlaceGate"/> held.
        /// </summary>
        private static void TakePlace(KeptDkgPlace place, DKGSession by, long nowSeconds) =>
            (place.TakenBy, place.TakenAt, place.Starts, place.SourceIp, place.ContentSigner) = (by.SessionId, nowSeconds, place.Starts + 1, by.SourceIp, by.ContentSigner);

        /// <summary>
        /// The start just kept has its place, <paramref name="place"/> if one was kept for it. Its leader's fees counting for each place it
        /// holds, those that wait for its other starts among them, the place is kept for its next start, as from a first one. Not for a
        /// start given up meanwhile: its place may be another's by now. Called with <see cref="DkgPlaceGate"/> held.
        /// </summary>
        private static void KeepPlaceIfPaid(DKGSession kept, KeptDkgPlace? place, long nowSeconds)
        {
            if (!kept.LeaderSigned || !DkgIsUnderWay(kept, nowSeconds)) return;
            if (!string.IsNullOrEmpty(kept.RekeyOf)) { KeepRekeyPlace(kept, place, nowSeconds); return; }
            var paid = LeaderTicketNow(kept.LeaderAddress);
            var holds = DkgPlaceHolders().Count(s => !ReferenceEquals(s, place) && DkgIsUnderWay(s, nowSeconds) && string.IsNullOrEmpty(s.RekeyOf)
                && string.Equals(s is KeptDkgPlace other ? other.KeptFor : s.LeaderAddress, kept.LeaderAddress, StringComparison.Ordinal));
            if (paid <= 0 || paid < DkgPriorityFeePerPlace * holds) return;
            if (place != null) (place.Starts, place.PaidAt) = (1, nowSeconds);
            else KeepNewPlace(kept, nowSeconds);
        }

        private static KeptDkgPlace KeepNewPlace(DKGSession kept, long nowSeconds)
        {
            var place = new KeptDkgPlace { KeptFor = kept.LeaderAddress, RekeyOf = kept.RekeyOf, PaidAt = nowSeconds };
            TakePlace(place, kept, nowSeconds);
            KeptDkgPlaces = KeptDkgPlaces.Where(p => !p.IsAborted && nowSeconds - p.TakenAt <= DKG_PLACE_KEPT_SECONDS).Append(place).ToArray();
            return place;
        }

        /// <summary>
        /// The same for a re-key's start, <paramref name="place"/> if it took the one kept for it: its leader holding the vault's turn, the place is
        /// kept for its next starts from now on, and the one kept for that leader before, for whichever vault, is kept no more. A start out of
        /// turn keeps what the last one in turn got: also where the attempt before it was not given up here, and still runs.
        /// </summary>
        private static void KeepRekeyPlace(DKGSession kept, KeptDkgPlace? place, long nowSeconds)
        {
            if (place == null)
            {
                place = KeptDkgPlaces.FirstOrDefault(p => !string.IsNullOrEmpty(p.RekeyOf) && string.Equals(p.KeptFor, kept.LeaderAddress, StringComparison.Ordinal)
                    && (kept.TurnSince != null || string.Equals(p.RekeyOf, kept.RekeyOf, StringComparison.Ordinal)));
                if (place != null) TakePlace(place, kept, nowSeconds);
            }
            if (kept.TurnSince == null) return;
            place ??= KeepNewPlace(kept, nowSeconds);
            (place.RekeyOf, place.TurnSince, place.RekeyFloor, place.Starts, place.PaidAt) = (kept.RekeyOf, kept.TurnSince, kept.RekeyFloor, 1, nowSeconds);
        }

        /// <summary>
        /// A place given up for another leader's start, or given back, is kept for nobody: the kept place itself, or the one a ceremony had.
        /// Marked so, for a start that chose it before. Called with <see cref="DkgPlaceGate"/> held.
        /// </summary>
        private static void KeepNoPlaceOf(DKGSession gaveUp)
        {
            foreach (var place in KeptDkgPlaces)
                if (ReferenceEquals(place, gaveUp) || string.Equals(place.TakenBy, gaveUp.SessionId, StringComparison.Ordinal)) place.IsAborted = true;
            if (KeptDkgPlaces.All(p => !p.IsAborted)) return;
            KeptDkgPlaces = KeptDkgPlaces.Where(p => !p.IsAborted).ToArray();
            SaveKeptDkgPlaces();
        }

        /// <summary>
        /// Writes the kept places down as they are now, for a restart (<see cref="RestoreKeptDkgPlaces"/>): with each change, which is a start of such
        /// a leader or a place given up. Called with <see cref="DkgPlaceGate"/> held: an older state is not written over a newer one.
        /// </summary>
        private static void SaveKeptDkgPlaces() => KeptDkgPlaceStore.Save(KeptDkgPlaces.Select(p => new KeptDkgPlaceStore.Place
        {
            KeptFor = p.KeptFor, TakenBy = p.TakenBy, TakenAt = p.TakenAt, Starts = p.Starts, PaidAt = p.PaidAt, SourceIp = p.SourceIp, ContentSigner = p.ContentSigner,
            RekeyOf = p.RekeyOf, TurnSince = p.TurnSince, RekeyFloor = p.RekeyFloor,
        }).ToList());

        /// <summary>The same, after a start of <paramref name="leader"/>: where a place is kept for it.</summary>
        private static void SavePlacesKeptFor(string leader)
        {
            if (KeptDkgPlaces.Length == 0) return;
            lock (DkgPlaceGate) if (KeptDkgPlaces.Any(p => string.Equals(p.KeptFor, leader, StringComparison.Ordinal))) SaveKeptDkgPlaces();
        }

        /// <summary>
        /// The places kept when this validator stopped are kept on, for what is left of their time. The ceremonies that had them are gone. Called
        /// before the first request is served, once the starts used before are known again (<see cref="RestoreDkgStarts"/>): a copy of one, sent on by
        /// a participant, does not take the place from its leader's next start. Places kept since then stand.
        /// </summary>
        internal static void RestoreKeptDkgPlaces(long nowSeconds)
        {
            // Nor is one kept that this computer's clock, set right since, would have taken in the future: it had no end.
            var saved = KeptDkgPlaceStore.Load().Where(p => IsDkgSessionId(p.TakenBy) && Math.Abs(nowSeconds - p.TakenAt) <= DKG_PLACE_KEPT_SECONDS).ToList();
            if (saved.Count == 0) return;
            lock (DkgPlaceGate)
            {
                if (KeptDkgPlaces.Length > 0) return;
                KeptDkgPlaces = saved.Select(p => new KeptDkgPlace
                {
                    KeptFor = p.KeptFor, TakenBy = p.TakenBy, TakenAt = p.TakenAt, Starts = p.Starts, PaidAt = p.PaidAt, SourceIp = p.SourceIp, ContentSigner = p.ContentSigner,
                    RekeyOf = p.RekeyOf, TurnSince = p.TurnSince, RekeyFloor = p.RekeyFloor ?? FrostDkgAttestation.RekeyParticipationShare,
                }).ToArray();
            }
            VerifiedXCore.Utilities.LogUtility.Log($"[FROST] {saved.Count} key ceremony place(s) are kept on after the restart, for leaders that paid the priority fee or held a vault's turn.", "FrostSessionStorage.RestoreKeptDkgPlaces");
        }

        /// <summary>The place a start of this leader under this session id was the last to take, or null. Called with <see cref="DkgPlaceGate"/> held.</summary>
        private static KeptDkgPlace? KeptPlaceOf(string sessionId, string leaderAddress) =>
            KeptDkgPlaces.FirstOrDefault(p => string.Equals(p.TakenBy, sessionId, StringComparison.Ordinal) && string.Equals(p.KeptFor, leaderAddress, StringComparison.Ordinal));

        /// <summary>
        /// Whose signature gives back the place that a start of <paramref name="leaderAddress"/> under this session id was the last to take:
        /// the start's coordinator, or its leader. Null when there is no such place. The start's ceremony may be gone: given up, it is not kept.
        /// </summary>
        public static string? SignerOfKeptDkgPlace(string sessionId, string leaderAddress)
        {
            lock (DkgPlaceGate) return KeptPlaceOf(sessionId, leaderAddress) is { } place ? place.ContentSigner ?? place.KeptFor : null;
        }

        /// <summary>
        /// The creation, or re-key, a start was for has its key (its leader says so): no start follows, and the place kept for one is
        /// free. A validator finishes before the slowest does, whose failing makes another start necessary, so it does not know it itself;
        /// nor does one that was dropped, or whose place was only held for the creation: its ceremony here is given up. Not a place that
        /// another start of the leader has taken since, or that one another key than <paramref name="signedBy"/> signed has. False when none was kept.
        /// </summary>
        public static bool GiveBackDkgPlace(string sessionId, string leaderAddress, string signedBy)
        {
            lock (DkgPlaceGate)
            {
                if (KeptPlaceOf(sessionId, leaderAddress) is not { } place || !IsTheLeadersOr(place.ContentSigner, signedBy, leaderAddress)) return false;
                KeepNoPlaceOf(place);
                return true;
            }
        }

        /// <summary>The settled session held under an id, or null: one still being settled (<see cref="KeepDkgStart"/>) is waited for, and may yet be refused.</summary>
        public static DKGSession? HeldDkg(string sessionId)
        {
            lock (DkgPlaceGate) return DKGSessions.TryGetValue(sessionId, out var held) ? held : null;
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetDkgStarts()
        {
            lock (SeenDkgStartsGate) { SeenDkgStarts.Clear(); SeenDkgStartsInOrder.Clear(); SeenDkgStartsByLeader.Clear(); (_forgottenUpTo, _forgottenKey) = (null, null); DkgStartsAskedForFee.Clear(); _dkgStartsAskedForFee = 0; }
            lock (DkgPlaceGate) KeptDkgPlaces = Array.Empty<KeptDkgPlace>();
        }

        /// <summary>Tests only: how many starts are kept.</summary>
        internal static int SeenDkgStartCount { get { lock (SeenDkgStartsGate) return SeenDkgStarts.Count; } }

        /// <summary>Tests only: how many starts refused for want of the fee are kept.</summary>
        internal static int DkgStartsAskedForFeeCount { get { lock (SeenDkgStartsGate) return _dkgStartsAskedForFee; } }

        /// <summary>
        /// Whether a ceremony has gone a step further here than its start. Commitments posted with a Round 2 request are
        /// not a step: anybody who knows the session id could post them (the session's own leader among them).
        /// </summary>
        public static bool DkgHasProgressed(DKGSession s) => s.Stage > 0;

        /// <summary>
        /// Whether a ceremony holds a place: not finished or given up, started within the window, and gone a step further
        /// (or started) within the last <see cref="DKG_UNPROGRESSED_SECONDS"/>. A step keeping state holds the place until
        /// the step ends. For a creation, reading the request or sending the answer holds bytes only. Re-keys keep
        /// their place for the whole request. A finished ceremony holds no place.
        /// A place kept for its leader's next start (<see cref="KeptDkgPlace"/>) is held while it waits for it.
        /// </summary>
        public static bool DkgIsUnderWay(DKGSession s, long nowSeconds) => s is KeptDkgPlace place ? WaitsForItsLeader(place, nowSeconds) : !s.IsAborted && !s.IsCompleted && (s.RoomsTaken > 0
            || (s.StartTimestamp >= nowSeconds - DKG_LEADER_CAP_WINDOW_SECONDS
                && Math.Max(s.StartTimestamp, s.LastProgressTimestamp) >= nowSeconds - DKG_UNPROGRESSED_SECONDS));

        /// <summary>
        /// Whether what holds a place counts toward the places <paramref name="leader"/> may have here, of its starts signed in full or of the others.
        /// So does the place a re-key of its waits for; not a creation's, which its owner paid for.
        /// </summary>
        private static bool CountsFor(DKGSession s, string? leader, bool? leaderSigned) => s is KeptDkgPlace kept
            ? leaderSigned != false && !string.IsNullOrEmpty(kept.RekeyOf) && string.Equals(kept.KeptFor, leader, StringComparison.Ordinal)
            : string.Equals(s.LeaderAddress, leader, StringComparison.Ordinal) && (leaderSigned == null || s.LeaderSigned == leaderSigned);

        /// <summary>
        /// Why a ceremony start is refused for want of room, age or novelty; null when it may go on. Counted over the
        /// sessions given, so the rule can be tested without the store. With no leader given only what can be judged
        /// before the leader's signature is checked (the validator's total, the start's age) is judged.
        /// </summary>
        /// <remarks>
        /// A re-key's start (<paramref name="rekeyOf"/> set) is counted among re-keys only, and not per network: its leader
        /// is a validator, checked by the caller (<see cref="RekeyLeaderRefusal"/>), and validators may share a host.
        /// </remarks>
        public static string? DkgStartRefusal(IEnumerable<DKGSession> sessions, long nowSeconds, string? sessionId, long startTimestamp, string? leaderAddress, string? sourceIp, string? rekeyOf = null, bool? leaderSigned = null, bool countRoom = true, bool replacesHeld = false)
        {
            if (Math.Abs(nowSeconds - startTimestamp) > DKG_START_MAX_AGE_SECONDS)
                return "This ceremony start is not recent. Sign a new one.";
            var rekey = !string.IsNullOrEmpty(rekeyOf);
            var underWay = sessions.Where(s => DkgIsUnderWay(s, nowSeconds) && string.IsNullOrEmpty(s.RekeyOf) != rekey).ToList();
            if (countRoom && underWay.Count >= DkgPlaces(rekey))
                return rekey ? RekeyRoomFullReason : DkgRoomFullReason;
            if (string.IsNullOrEmpty(leaderAddress)) return null;
            if (!replacesHeld && DkgStartWasSeen(sessionId, leaderAddress, nowSeconds))
                return DkgStartUsedReason;
            if (!replacesHeld && DkgStartRecordRefusal(leaderAddress, nowSeconds, startTimestamp) is { } recordFull)
                return recordFull;
            var perLeader = rekey ? MAX_REKEY_DKG_SESSIONS_PER_LEADER : MAX_DKG_SESSIONS_PER_LEADER;
            // A leader's signed starts and its unsigned ones have places of their own: an unsigned start's signature may be one
            // the leader gave for something else, carried here by another, and must not fill the places its own node needs.
            if (underWay.Count(s => CountsFor(s, leaderAddress, leaderSigned)) >= perLeader)
                return $"Too many open DKG sessions for this leader (cap {perLeader}). Finish or abandon them first.";
            if (!rekey && !string.IsNullOrEmpty(sourceIp) && underWay.Count(s => string.Equals(s.SourceIp, sourceIp, StringComparison.Ordinal)) >= MAX_DKG_SESSIONS_PER_SOURCE)
                return $"{NetworkHasAsManyAsItMay} (cap {MAX_DKG_SESSIONS_PER_SOURCE}). Try again shortly.";
            return null;
        }

        /// <summary>
        /// When every creation's place is taken: the ceremony whose place a start led by <paramref name="leaderAddress"/>
        /// takes, or null. Places are ranked first by what their leader spent: the fees its address paid in the last
        /// <see cref="DkgTicketBlocks"/> blocks (<see cref="LeaderTicketNow"/>; fees are burned, so this is spent for good),
        /// for each place it holds here; then by what it holds. Holding funds alone, an attacker kept an owner out for as long
        /// as it held more for each of the 200 places, at no cost; now an owner kept out can send a transaction with a fee
        /// (to itself) once, and keeping it out costs more than that fee for every place, burned again every 50 blocks.
        /// A ceremony that has received its shares here (<see cref="DkgStage.SharesIn"/>) is never given up: it ends or
        /// lapses on its own shortly. Only for a start its leader signed in full (the caller's check): a start signed only over
        /// "{sessionId}.{leader}.{timestamp}" may carry a signature the leader gave a signing ceremony, and must not end
        /// another owner's ceremony with the funds of a leader whose key its sender does not hold. Among leaders that spent
        /// alike, places are ranked by what their leader's account holds on chain for each place it holds here, read now (funds
        /// moved to another key after a start count where they are now); the newcomer takes the lowest if it ranks strictly
        /// above it for each place it would hold. Ties go to the ceremony that has gone fewest steps, then the
        /// newest. A start's other limits (its leader's places, its network's) are judged before this.
        /// <para>
        /// A place kept for its leader's next start, and a ceremony in one, whose fees count no more, come after those nothing was paid for:
        /// what others hold there does not put them lowest. Among them the one paid for longest ago comes first, not the one whose leader
        /// holds least, which costs nothing. To a leader whose fees count now they give way like those.
        /// </para>
        /// <para>
        /// Without it the places went to whoever came first: fresh keys holding one creation's fee each, from 25 networks,
        /// filled them and renewed them every two minutes, and a vault creation that needs nine in ten validators (or every
        /// member of an S3C pool) found enough of them full. Now keeping an owner out takes holding more than that owner,
        /// for each of the 200 places, for as long as it lasts; nothing is charged, and an owner kept out can hold more.
        /// </para>
        /// </summary>
        public static DKGSession? DkgPlaceToTake(IEnumerable<DKGSession> sessions, long nowSeconds, string? leaderAddress, Func<string, decimal>? balanceOf = null, Func<string, decimal>? ticketOf = null)
        {
            if (string.IsNullOrEmpty(leaderAddress)) return null;
            var (lowest, mine, _) = LowestDkgPlace(sessions, nowSeconds, leaderAddress, balanceOf, ticketOf);
            // A full room's place goes only to a leader that paid the priority fee for each place it would hold.
            if (mine.Ticket < DkgPriorityFeePerPlace) return null;
            return lowest.Session != null && RanksAbove(mine, lowest.Each) ? lowest.Session : null;
        }

        private static bool RanksAbove((decimal Ticket, decimal Balance) a, (decimal Ticket, decimal Balance) b) =>
            a.Ticket > b.Ticket || (a.Ticket == b.Ticket && a.Balance > b.Balance);

        /// <summary>
        /// The creation that would give its place first to a start led by <paramref name="leaderAddress"/> (null when none may), what
        /// its leader spent and holds for each place, the same for this leader with one place more, and how many it would then hold.
        /// </summary>
        private static ((DKGSession? Session, (decimal Ticket, decimal Balance) Each) Lowest, (decimal Ticket, decimal Balance) Mine, int Places) LowestDkgPlace(
            IEnumerable<DKGSession> sessions, long nowSeconds, string leaderAddress, Func<string, decimal>? balanceOf, Func<string, decimal>? ticketOf)
        {
            var read = balanceOf ?? (a => LeaderBalanceNow(a, nowSeconds));
            var spent = ticketOf ?? LeaderTicketNow;
            var places = sessions.Where(s => DkgIsUnderWay(s, nowSeconds) && string.IsNullOrEmpty(s.RekeyOf)).ToList();
            var held = places.GroupBy(s => s.LeaderAddress ?? "", StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var known = new Dictionary<string, (decimal Ticket, decimal Balance)>(StringComparer.Ordinal);
            (decimal Ticket, decimal Balance) Each(string leader, int count)
            {
                if (!known.TryGetValue(leader, out var of)) known[leader] = of = leader.Length == 0 ? (0M, 0M) : (spent(leader), read(leader));
                return (of.Ticket / Math.Max(1, count), of.Balance / Math.Max(1, count));
            }
            var paidAt = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var p in KeptDkgPlaces) paidAt[p.TakenBy] = p.PaidAt;
            long PaidAt(DKGSession s) => s is KeptDkgPlace kept ? kept.PaidAt : s.SessionId != null && paidAt.TryGetValue(s.SessionId, out var at) ? at : 0;
            // A place that waits for its leader's next start has that leader's rank, as one of all the places it has. Ranked as if nothing was
            // paid, it went for a fee that its leader's next start then outbid.
            string Of(DKGSession s) => (s is KeptDkgPlace kept ? kept.KeptFor : s.LeaderAddress) ?? "";
            var has = places.GroupBy(Of, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var mine = (held.TryGetValue(leaderAddress, out var own) ? own : 0) + 1;
            var lowest = places.Where(s => !string.Equals(s.LeaderAddress, leaderAddress, StringComparison.Ordinal) && !HoldsItsShares(s))
                .Select(s => (Session: (DKGSession?)s, Each: Each(Of(s), (s is KeptDkgPlace ? has : held)[Of(s)])))
                .OrderBy(x => x.Each.Ticket >= DkgPriorityFeePerPlace ? (x.Each.Ticket, 0L) : (0M, PaidAt(x.Session!))).ThenBy(x => x.Each.Ticket).ThenBy(x => x.Each.Balance).ThenBy(x => x.Session!.Stage).ThenByDescending(x => x.Session!.StartTimestamp).ThenBy(x => x.Session!.SessionId, StringComparer.Ordinal)
                .FirstOrDefault();
            return (lowest, Each(leaderAddress, mine), mine);
        }

        /// <summary>The fees that win a place are named in steps of this many VFX.</summary>
        internal const decimal DkgFeeStep = 0.01M;

        /// <summary>
        /// The least that <paramref name="leaderAddress"/> must have paid in fees over the last <see cref="DkgTicketBlocks"/> blocks, all
        /// of them together, for a start of its own to take a place of a full room as it is now (<see cref="DkgPlaceToTake"/>); null when no fee
        /// wins one, as every ceremony it could take the place of has its shares and ends shortly.
        /// </summary>
        public static decimal? DkgFeeThatWins(IEnumerable<DKGSession> sessions, long nowSeconds, string leaderAddress, Func<string, decimal>? balanceOf = null, Func<string, decimal>? ticketOf = null)
        {
            var (lowest, mine, places) = LowestDkgPlace(sessions, nowSeconds, leaderAddress, balanceOf, ticketOf);
            if (lowest.Session == null) return null;
            // As much for each place as the lowest paid is enough for a leader that then still holds more; else a step above it.
            // (Rounded as a fee is: what each place comes to may have no last decimal, and as many times it is a little more than was paid.)
            var fee = Math.Ceiling(Math.Round(Math.Max(lowest.Each.Ticket, DkgPriorityFeePerPlace) * places, 8) / DkgFeeStep) * DkgFeeStep;
            var left = mine.Balance - Math.Max(0M, fee / places - mine.Ticket);
            return RanksAbove((fee / places, left), lowest.Each) ? fee : fee + DkgFeeStep;
        }

        /// <summary>
        /// The most that <see cref="DkgFeeThatWins"/> can be anywhere, by the blocks this node holds: no leader paid more for a place than the
        /// address that paid most, and none holds more places than its cap, its signed starts and its unsigned ones each. A validator's
        /// word is held to it: a fee nobody could have to pay is not passed on to an owner.
        /// </summary>
        public static decimal MostDkgFeeThatWins() =>
            Math.Max(TicketsNow().Values.DefaultIfEmpty().Max(), DkgPriorityFeePerPlace) * 2 * MAX_DKG_SESSIONS_PER_LEADER + DkgFeeStep;

        /// <summary>How many blocks back the fees a creation's leader paid count for its place in a full room.</summary>
        public const int DkgTicketBlocks = 50;

        /// <summary>
        /// The fees a creation's leader must have paid for each place it would hold, over the last <see cref="DkgTicketBlocks"/>
        /// blocks, to take a place when every place is taken (<see cref="DkgPlaceToTake"/>). Without it a full room's places went
        /// to whoever paid more than the owner, and an ordinary owner had paid next to nothing: keeping every owner out cost a
        /// few thousandths of a VFX. A web wallet's owner signs this fee beforehand and its coordinator sends it only when needed
        /// (DkgPriorityFee). With free places nothing is asked.
        /// </summary>
        public static decimal DkgPriorityFeePerPlace { get; internal set; } = 1M;

        /// <summary>
        /// Why a creation's start finds no place in a full room: the priority fee (<see cref="DkgPriorityFee.Marker"/>, which a
        /// coordinator holding the owner's signed fee answers by sending it) when this leader paid less than it for each place
        /// it would hold, else <see cref="DkgRoomFullReason"/>: it paid, and those holding the places paid or hold more. With it, the fee that
        /// would win a place now, if one does (<see cref="DkgFeeThatWins"/>). A leader outbid was told only that the room is full, and its owner
        /// never learned that a higher fee would get it in.
        /// </summary>
        public static (string Why, decimal? FeeThatWins) DkgFullRoomRefusal(IEnumerable<DKGSession> sessions, long nowSeconds, string? leaderAddress, Func<string, decimal>? ticketOf = null, Func<string, decimal>? balanceOf = null)
        {
            if (string.IsNullOrEmpty(leaderAddress)) return (DkgRoomFullReason, null);
            var held = sessions.Count(s => DkgIsUnderWay(s, nowSeconds) && string.IsNullOrEmpty(s.RekeyOf) && string.Equals(s.LeaderAddress, leaderAddress, StringComparison.Ordinal));
            var paid = (ticketOf ?? LeaderTicketNow)(leaderAddress);
            var needed = DkgPriorityFeePerPlace * (held + 1);
            var wins = DkgFeeThatWins(sessions, nowSeconds, leaderAddress, balanceOf, ticketOf);
            var now = wins == null ? "" : $" As the places are held now, {wins} VFX in fees over the last {DkgTicketBlocks} blocks would win one ({paid} VFX paid).";
            return (paid < needed
                ? $"{DkgPriorityFee.Marker}: every key ceremony place here is taken; a place goes to a leader that paid at least {DkgPriorityFeePerPlace} VFX in fees for each place it holds over the last {DkgTicketBlocks} blocks ({needed} VFX for this one, {paid} VFX paid).{now}"
                : DkgRoomFullReason + now, wins);
        }
        private static readonly object TicketGate = new();
        private static (long Tip, string? Hash, Dictionary<string, decimal> Fees)? _ticketFees;
        /// <summary>Tests only: what each leader spent, in place of the blocks.</summary>
        internal static Func<string, decimal>? TicketFeesForTests;

        /// <summary>
        /// The fees <paramref name="leader"/>'s address paid in the last <see cref="DkgTicketBlocks"/> blocks this node holds.
        /// Read for a creation's start that its leader signed in full, once for every leader per new block. Node-local: a node that lacks a block
        /// counts nothing for it, which only ranks that leader lower here.
        /// </summary>
        public static decimal LeaderTicketNow(string leader)
        {
            if (TicketFeesForTests != null) return TicketFeesForTests(leader);
            return TicketsNow().TryGetValue(leader, out var paid) ? paid : 0M;
        }

        /// <summary>What of it still counts <paramref name="ahead"/> blocks from now.</summary>
        public static decimal LeaderTicketAhead(string leader, int ahead)
        {
            if (TicketFeesForTests != null) return TicketFeesForTests(leader);
            var tip = Globals.LastBlock?.Height ?? 0;
            return FeesPaid(leader, tip - DkgTicketBlocks + 1 + ahead, tip);
        }

        /// <summary>
        /// What of the priority fees it paid still counts <paramref name="ahead"/> blocks from now, and after each later block in which some of it
        /// stops counting: less each time, and nothing at the last. The first is what an owner about to pay a priority fee need not pay again. Not the fees of its
        /// other transactions, which validators count as well: taken off a fee, they left it less than a place's price once they counted no more.
        /// </summary>
        public static List<decimal> PriorityFeesAhead(string leader, int ahead)
        {
            if (TicketFeesForTests != null) return new() { TicketFeesForTests(leader), 0M };
            var tip = Globals.LastBlock?.Height ?? 0;
            var counts = new List<decimal> { 0M };
            for (var h = tip; h > tip - DkgTicketBlocks + ahead; h--)
                if (FeesPaid(leader, h, h, onlyPriorityFees: true) is > 0M and var paid) counts.Insert(0, counts[0] + paid);
            return counts;
        }

        /// <summary>Tests only: <see cref="BlocksAFeeStillCounts"/>, where <see cref="TicketFeesForTests"/> stands in place of the blocks.</summary>
        internal static Func<string, decimal, long>? BlocksAFeeStillCountsForTests;

        /// <summary>For how many blocks from now on what <paramref name="leader"/> paid still comes to <paramref name="fee"/>: 0 in the last block it does, below 0 where it does not now. Of all its fees, as validators count them, or of those paid for a place alone.</summary>
        internal static long BlocksAFeeStillCounts(string leader, decimal fee, bool onlyPriorityFees = false)
        {
            if (TicketFeesForTests != null) return BlocksAFeeStillCountsForTests?.Invoke(leader, fee) ?? -1;
            var (tip, paid) = (Globals.LastBlock?.Height ?? 0, 0M);
            for (var h = tip; h > tip - DkgTicketBlocks && h >= 0; h--)
                if ((paid += FeesPaid(leader, h, h, onlyPriorityFees)) >= fee) return h + DkgTicketBlocks - 1 - tip;
            return -1;
        }

        /// <summary>
        /// The fees <paramref name="address"/> paid in the blocks from <paramref name="from"/> to <paramref name="to"/> that this node holds: all of
        /// them, as validators count them, or only those of transactions that do nothing else (<see cref="DkgPriorityFee.OnlyPaysAFee"/>).
        /// </summary>
        internal static decimal FeesPaid(string address, long from, long to, bool onlyPriorityFees = false) => FeesPaid(from, to, onlyPriorityFees).TryGetValue(address, out var paid) ? paid : 0M;

        private static Dictionary<string, decimal> FeesPaid(long from, long to, bool onlyPriorityFees = false)
        {
            var fees = new Dictionary<string, decimal>(StringComparer.Ordinal);
            try
            {
                for (var h = Math.Max(0, from); h <= to; h++)
                    foreach (var tx in VerifiedXCore.Data.BlockchainData.GetBlockByHeight(h)?.Transactions ?? new List<VerifiedXCore.Models.Transaction>())
                        if (!string.IsNullOrEmpty(tx.FromAddress) && tx.Fee > 0 && (!onlyPriorityFees || DkgPriorityFee.OnlyPaysAFee(tx, tx.FromAddress)))
                            fees[tx.FromAddress] = (fees.TryGetValue(tx.FromAddress, out var sum) ? sum : 0M) + tx.Fee;
            }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"The fees of recent blocks could not be read: {ex.Message}", "FrostSessionStorage.LeaderTicketNow"); }
            return fees;
        }

        /// <summary>The fees each address paid in the blocks that count now, read anew for each tip: a branch can have another block at the same height. Not changed once given out.</summary>
        private static Dictionary<string, decimal> TicketsNow()
        {
            var last = Globals.LastBlock;
            var (tip, hash) = (last?.Height ?? 0, last?.Hash);
            lock (TicketGate)
            {
                if (_ticketFees is not { } known || known.Tip != tip || known.Hash != hash)
                    _ticketFees = known = (tip, hash, FeesPaid(tip - DkgTicketBlocks + 1, tip));
                return known.Fees;
            }
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetTicketFees() { lock (TicketGate) _ticketFees = null; }

        /// <summary>Tests only: the turn holder of a vault's due key, in place of BtcVaultKeyService.TurnHolder.</summary>
        internal static Func<string, string?>? RekeyTurnHolderForTests;

        /// <summary>
        /// When every re-key's place is taken: the ceremony whose place a start by the leader holding its vault's turn takes,
        /// or null. Only a ceremony whose own leader does not hold its vault's turn gives its place up; of those, the one
        /// that has gone fewest steps, then the newest. The turns go round the eligible validators (BtcVaultKeyService), one
        /// at a time a vault, so the room needs at most one such place for each due vault, and keeping the room full takes
        /// holding the turn. A re-key begun in turn, whose place is kept (<see cref="KeptDkgPlace"/>), gives it up after all that are not:
        /// the one whose turn began last, those that are not their vault's first before those that are. Up to half the places stay
        /// theirs whoever asks: a re-key that has to get past many validators runs on for hours after its turn, while each due vault's turn passes
        /// from one leader to the next. Some of these stay for hours, the others for less (<see cref="StaysFor"/>). Ranked by the chain, so that every validator keeps the places of the same ones. When every one of them is led in turn, the leader that holds the most gives up one, to a start
        /// whose leader (<paramref name="leaderAddress"/>) then still holds fewer. The turn of an S3C vault's move does not pass
        /// on: it stays its owner's while the move is open, and owners holding one place each would keep another's move out for
        /// as long as they liked. So where each holds one, a move of a vault (<paramref name="vaultUid"/>) whose owner holds none
        /// takes the place of the move whose vault holds the least Bitcoin, if its own holds more. An S3C vault's move that received
        /// its shares here is never chosen (<see cref="HoldsItsShares"/>), as it is not given up: a leader that holds more places than
        /// the others, all of such moves, is passed over. A start's other limits (its leader's two places) are judged before this.
        /// </summary>
        public static DKGSession? RekeyPlaceToTake(IEnumerable<DKGSession> sessions, long nowSeconds, string? leaderAddress = null, string? vaultUid = null)
        {
            // The eligible validators are read once, and each vault's turn holder once, however many places name it.
            var tip = Globals.LastBlock?.Height ?? 0;
            List<string>? eligible = null;
            var holders = new Dictionary<string, string?>(StringComparer.Ordinal);
            string? HolderOf(string vault)
            {
                if (!holders.TryGetValue(vault, out var holder))
                    holders[vault] = holder = RekeyTurnHolderForTests != null ? RekeyTurnHolderForTests(vault)
                        : VerifiedXCore.Bitcoin.Attestation.BtcVaultKeyService.TurnHolder(vault, tip, eligible ??= VerifiedXCore.Bitcoin.Attestation.BtcVaultKeyService.Eligible(tip));
                return holder;
            }
            static string Of(DKGSession s) => (s is KeptDkgPlace kept ? kept.KeptFor : s.LeaderAddress) ?? "";
            static DKGSession? Least(IEnumerable<DKGSession> of) =>
                of.OrderBy(s => s is KeptDkgPlace ? 0 : 1).ThenBy(s => s.Stage).ThenByDescending(s => s.StartTimestamp).ThenBy(s => s.SessionId, StringComparer.Ordinal).FirstOrDefault();
            var held = sessions.ToList();
            var places = held.Where(s => DkgIsUnderWay(s, nowSeconds) && !s.IsCompleted && !string.IsNullOrEmpty(s.RekeyOf)).ToList();
            static bool FinishesAtOnce(DKGSession s) => HoldsItsShares(s) && IsS3CMove(s.RekeyOf);
            // Kept only while the vault's key is due: a re-key of one that has its new key ends at its next start.
            var kept = held.OfType<KeptDkgPlace>().Where(p => !string.IsNullOrEmpty(p.RekeyOf) && IsKept(p, nowSeconds) && HolderOf(p.RekeyOf) != null).ToList();
            KeptDkgPlace? KeptFor(DKGSession s) => kept.FirstOrDefault(p => ReferenceEquals(p, s) || string.Equals(p.TakenBy, s.SessionId, StringComparison.Ordinal));
            var outOfTurn = places.Where(s => !FinishesAtOnce(s) && !string.Equals(HolderOf(s.RekeyOf!), Of(s), StringComparison.Ordinal)).Select(s => (Place: s, Kept: KeptFor(s))).ToList();
            var ranked = outOfTurn.Where(s => s.Kept != null).GroupBy(s => s.Kept!.RekeyOf, StringComparer.Ordinal)
                .SelectMany(vault => vault.OrderBy(s => s.Kept!.TurnSince).ThenBy(s => Of(s.Place), StringComparer.Ordinal).Select((s, rank) => (s.Place, Kept: s.Kept!, Rank: rank, Vault: vault.Key)))
                .OrderBy(s => s.Rank).ThenBy(s => s.Kept.TurnSince).ThenBy(s => s.Vault, StringComparer.Ordinal).ToList();
            var (stay, slots) = (new HashSet<DKGSession>(), DkgPlaces(rekey: true) / 2);
            foreach (var s in ranked)
                if (stay.Count < slots && nowSeconds - s.Kept.PaidAt <= StaysFor(s.Kept, stay.Count, slots)) stay.Add(s.Place);
            var gives = Least(outOfTurn.Where(s => s.Kept == null).Select(s => s.Place)) ?? ranked.Select(s => s.Place).LastOrDefault(s => !stay.Contains(s));
            if (gives != null || string.IsNullOrEmpty(leaderAddress)) return gives;
            var mine = places.Count(s => string.Equals(Of(s), leaderAddress, StringComparison.Ordinal));
            var ofMost = places.GroupBy(Of, StringComparer.Ordinal).Where(g => g.Count() > mine + 1).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => Least(g.Where(s => !FinishesAtOnce(s) && !stay.Contains(s)))).FirstOrDefault(s => s != null);
            if (ofMost != null) return ofMost;
            if (mine > 0 || !IsS3CMove(vaultUid)) return null;
            static long Sats(string? vault) => VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Total(vault!).HeldSats;
            var sats = Sats(vaultUid);
            var lowest = places.Where(s => IsS3CMove(s.RekeyOf) && !HoldsItsShares(s)).Select(s => (Place: s, Sats: Sats(s.RekeyOf)))
                .Where(p => p.Sats < sats).GroupBy(p => p.Sats).OrderBy(g => g.Key).FirstOrDefault();
            return lowest == null ? null : Least(lowest.Select(p => p.Place));
        }

        /// <summary>
        /// Where a re-key's start finds no place, its room or its leader's own two being taken: the place that an earlier attempt of the same leader
        /// at the same vault still holds, the earliest of them, or null. What ended that attempt did not arrive, and the next one waited two minutes for
        /// it. One for one, so nobody else gives a place up for it, and in a room over its size it would be one over still: the rule for any start holds
        /// there. By when the leader signed the two, <paramref name="signedAt"/> and, where that is the same, by the time each names, <paramref name="namesTime"/>: neither a copy of
        /// an older start nor a coordinator that the owner has replaced since ends the attempt after it. Not one that has received its shares, which finishes at once.
        /// </summary>
        public static DKGSession? EarlierRekeyAttempt(string? vaultUid, string? leaderAddress, bool leaderSigned, long signedAt, long namesTime, string? exceptSessionId, long nowSeconds)
        {
            if (!leaderSigned || string.IsNullOrEmpty(vaultUid) || string.IsNullOrEmpty(leaderAddress)) return null;
            var places = DkgPlaceHolders().Where(s => DkgIsUnderWay(s, nowSeconds) && !string.IsNullOrEmpty(s.RekeyOf) && !string.Equals(s.SessionId, exceptSessionId, StringComparison.Ordinal)).ToList();
            var own = places.Where(s => string.Equals(s.LeaderAddress, leaderAddress, StringComparison.Ordinal)).ToList();
            var room = DkgPlaces(rekey: true);
            if (own.Count == 0 || places.Count > room || (places.Count < room && places.Count(s => CountsFor(s, leaderAddress, null)) < MAX_REKEY_DKG_SESSIONS_PER_LEADER)) return null;
            return own.Where(s => string.Equals(s.RekeyOf, vaultUid, StringComparison.Ordinal) && (s.LeaderSignedTime, s.StartNamesTime).CompareTo((signedAt, namesTime)) < 0 && !HoldsItsShares(s))
                .OrderBy(s => (s.LeaderSignedTime, s.StartNamesTime)).ThenBy(s => s.SessionId, StringComparer.Ordinal).FirstOrDefault();
        }

        /// <summary>Whether a re-key of this vault is an S3C vault's move: it is made by every validator its owner named, so one ended here is made again from its start.</summary>
        private static bool IsS3CMove(string? vaultUid) =>
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(vaultUid) is { MoveRequestedAtVfxHeight: > 0 };

        private static readonly object DkgPlaceGate = new();

        /// <summary>
        /// Makes a session that an unsigned copy of its start opened its leader's own, now the start signed in full has come:
        /// its round messages then come from <paramref name="contentSigner"/> only. Counted under the lock every place settles
        /// under: a leader already holding as many signed places as its cap does not gain one this way (a signed start's
        /// places are ranked by its fees and may take others' places), and false is returned.
        /// </summary>
        public static bool MakeLeaderSigned(DKGSession s, string contentSigner, long nowSeconds)
        {
            lock (DkgPlaceGate)
            {
                if (s.LeaderSigned) return true;
                var rekey = !string.IsNullOrEmpty(s.RekeyOf);
                var perLeader = rekey ? MAX_REKEY_DKG_SESSIONS_PER_LEADER : MAX_DKG_SESSIONS_PER_LEADER;
                var itsOwn = KeptPlaceFor(s.LeaderAddress, true, s.RekeyOf, nowSeconds);      // that it has from now on
                var signedHeld = DkgPlaceHolders().Count(o => !ReferenceEquals(o, s) && !ReferenceEquals(o, itsOwn) && DkgIsUnderWay(o, nowSeconds)
                    && string.IsNullOrEmpty(o.RekeyOf) != rekey && CountsFor(o, s.LeaderAddress, true));
                if (signedHeld >= perLeader) return false;
                s.LeaderSigned = true;
                s.ContentSigner = contentSigner;
                // Its leader's from now on, as if the start signed in full had opened it: also in the place kept for that.
                var place = KeptPlaceFor(s, nowSeconds);
                if (place != null) TakePlace(place, s, nowSeconds);
                KeepPlaceIfPaid(s, place, nowSeconds);
                SavePlacesKeptFor(s.LeaderAddress);
                return true;
            }
        }

        /// <summary>
        /// The per-leader and per-network caps of <see cref="DkgStartRefusal"/>, judged again once the start's session
        /// <paramref name="kept"/> is kept, with it counted. The first judgement runs before the session is kept, with no
        /// place held for it, so starts of one leader (or one network) under different session ids at once each passed it
        /// and the leader held more places than its cap. Judged one start at a time (the lock every place settles under):
        /// one over a cap gives its own place back and false is returned, so of starts at once exactly as many as the cap
        /// allows keep theirs.
        /// </summary>
        public static bool SettleLeaderPlaces(DKGSession kept, long nowSeconds)
        {
            lock (DkgPlaceGate)
            {
                var rekey = !string.IsNullOrEmpty(kept.RekeyOf);
                var underWay = DkgPlaceHolders().Where(s => DkgIsUnderWay(s, nowSeconds) && string.IsNullOrEmpty(s.RekeyOf) != rekey).ToList();
                var perLeader = rekey ? MAX_REKEY_DKG_SESSIONS_PER_LEADER : MAX_DKG_SESSIONS_PER_LEADER;
                var overLeader = underWay.Count(s => CountsFor(s, kept.LeaderAddress, kept.LeaderSigned)) > perLeader;
                var overSource = !rekey && !string.IsNullOrEmpty(kept.SourceIp)
                    && underWay.Count(s => string.Equals(s.SourceIp, kept.SourceIp, StringComparison.Ordinal)) > MAX_DKG_SESSIONS_PER_SOURCE;
                if (!overLeader && !overSource) return true;
                AbortDkg(kept);
                DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(kept.SessionId, kept));
                return false;
            }
        }

        /// <summary>
        /// Settles the place of <paramref name="kept"/>, a start just kept that found every place of its room (creations' or
        /// re-keys') taken and chose <paramref name="chosen"/> (<see cref="DkgPlaceToTake"/>, <see cref="RekeyPlaceToTake"/>). One start at a time: if the room is no longer
        /// over its places (keeping the start replaced its leader's own earlier session or a copy of itself, or a place came
        /// free), nothing is given up. Otherwise the chosen ceremony is given up, or, when another start took it meanwhile,
        /// the one ranked lowest now. When none ranks below the kept start, the kept start gives its own place back and
        /// false is returned: two starts choosing the same place otherwise left the room one over.
        /// <paramref name="gaveUp"/> is the ceremony given up for it, if any.
        /// </summary>
        public static bool SettleDkgPlace(DKGSession? chosen, DKGSession kept, long nowSeconds, out DKGSession? gaveUp)
        {
            gaveUp = null;
            lock (DkgPlaceGate)
            {
                var rekey = !string.IsNullOrEmpty(kept.RekeyOf);
                if (DkgPlaceHolders().Count(s => DkgIsUnderWay(s, nowSeconds) && string.IsNullOrEmpty(s.RekeyOf) != rekey)
                    <= DkgPlaces(rekey)) return true;
                // A start that found room, and took no other's place, finds the room over its places now: starts at once took
                // the last ones. It gives its own back, so the room never ends over its size.
                if (chosen == null)
                {
                    AbortDkg(kept);
                    DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(kept.SessionId, kept));
                    return false;
                }
                var others = DkgPlaceHolders().Where(s => !ReferenceEquals(s, kept));
                // A creation, and an S3C vault's move, is given up only while it has not received its shares (judged under its
                // step lock); a creation that has by now leaves the next lowest, chosen again, to give its place. While the start is
                // settled with what else it replaces, it is only chosen here, and all of it ends together (SettleKept).
                bool GiveUp(DKGSession? v)
                {
                    if (v == null || ReferenceEquals(v, kept)) return false;
                    var withItsShares = GivesPlaceWithItsShares(kept, v);
                    if (kept.InPlaceOf is { } later)
                    {
                        lock (v.StageGate) if (!GivesWay(v, withItsShares)) return false;
                        later.Add(v);
                        return true;
                    }
                    if (!(withItsShares ? AbortDkg(v) : EvictDkg(v))) return false;
                    KeepNoPlaceOf(v);
                    return true;
                }
                var victim = DkgIsUnderWay(chosen, nowSeconds) ? chosen
                    : rekey ? RekeyPlaceToTake(others, nowSeconds, kept.LeaderAddress, kept.RekeyOf) : DkgPlaceToTake(others, nowSeconds, kept.LeaderAddress);
                if (GiveUp(victim)) { gaveUp = victim; return true; }
                // One that is not given up (its shares came after it was chosen): the next is chosen, again and again, until
                // one gives its place or none ranks below the kept start. Each refused one holds its shares, so is not chosen
                // twice; the room's size bounds the search.
                if (victim != null)
                {
                    var refused = new HashSet<DKGSession> { victim };
                    for (var tries = 0; tries < MAX_DKG_SESSIONS; tries++)
                    {
                        var next = rekey ? RekeyPlaceToTake(others, nowSeconds, kept.LeaderAddress, kept.RekeyOf)
                            : DkgPlaceToTake(others.Where(s => !refused.Contains(s)), nowSeconds, kept.LeaderAddress);
                        if (next == null || refused.Contains(next)) break;
                        if (GiveUp(next)) { gaveUp = next; return true; }
                        refused.Add(next);
                    }
                }
                AbortDkg(kept);
                DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(kept.SessionId, kept));
                return false;
            }
        }

        private static readonly ConcurrentDictionary<string, (long At, decimal Balance)> LeaderBalances = new(StringComparer.Ordinal);

        /// <summary>
        /// What a leader's account holds on chain, read at most every five seconds a leader: ranking a full room reads every
        /// leader holding a place, and starts can come many a second.
        /// </summary>
        private static decimal LeaderBalanceNow(string leader, long nowSeconds)
        {
            if (LeaderBalances.TryGetValue(leader, out var known) && nowSeconds - known.At < 5) return known.Balance;
            if (LeaderBalances.Count > 4_096) LeaderBalances.Clear();
            var balance = VerifiedXCore.Data.StateData.GetSpecificAccountStateTrei(leader)?.Balance ?? 0M;
            LeaderBalances[leader] = (nowSeconds, balance);
            return balance;
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetLeaderBalances() => LeaderBalances.Clear();

        /// <summary>
        /// What a vault's key ceremony leader holds on chain: the fee of the largest vault creation its owner then sends.
        /// Nothing is charged for it. A ceremony's leader is the vault's owner, whose account pays that creation, so an
        /// honest leader always holds it; a key made up for the occasion does not.
        /// </summary>
        public static decimal MinDkgLeaderBalance => VerifiedXCore.Services.FeeCalcService.CalculateFeeForBytes(Globals.MaxVbtcVaultTxSizeBytes);

        /// <summary>
        /// Why this leader may not start a vault's key ceremony, or null: its account on chain holds less than
        /// <see cref="MinDkgLeaderBalance"/>. Read from the state, as every validator holds it.
        /// </summary>
        public static string? LeaderBalanceRefusal(string? leaderAddress, Func<string, decimal?>? balanceOf = null)
        {
            if (string.IsNullOrEmpty(leaderAddress)) return "A key ceremony needs a leader.";
            var balance = (balanceOf ?? (a => VerifiedXCore.Data.StateData.GetSpecificAccountStateTrei(a)?.Balance))(leaderAddress);
            return balance >= MinDkgLeaderBalance ? null
                : $"A key ceremony is led by the vault's owner, whose account holds at least {MinDkgLeaderBalance} VFX on chain (nothing is charged for it).";
        }

        /// <summary>
        /// The least memory all creations here may hold, and all re-keys: each kind has a room of its own, so creations, which
        /// anyone may lead, never take what a re-key needs. See <see cref="DkgRoomBytes"/>.
        /// </summary>
        public const long DkgRoomLeastBytes = 256L * 1024 * 1024;

        /// <summary>The part of a room no place is given for: what ceremonies that hold no place (finished ones and ones left without progress) keep there when every place is taken.</summary>
        public const long DkgKeptBytes = 32L * 1024 * 1024;

        /// <summary>The creations there is always room for, up to <see cref="PlannedMaxValidators"/>: three networks' worth.</summary>
        public const int CreationPlacesAtLeast = 3 * MAX_DKG_SESSIONS_PER_SOURCE;

        /// <summary>The re-keys there is always room for, up to <see cref="PlannedMaxValidators"/>: eight leaders' worth.</summary>
        public const int RekeyPlacesAtLeast = 8 * MAX_REKEY_DKG_SESSIONS_PER_LEADER;

        /// <summary>The most validators the rooms grow for. Past it they stay at this size, with fewer places.</summary>
        public const int PlannedMaxValidators = 350;

        /// <summary>
        /// The most one ceremony holds here at any time, from its start to its finish: what it keeps (each participant's
        /// commitment, of a coefficient of 66 hex digits for each of <paramref name="signers"/>, as text, and the shares made and
        /// received) and the largest body read for it. A ceremony under way counts for this much whatever it holds yet, so one
        /// given a place is never refused the memory for its next step.
        /// </summary>
        public static long FullCeremonyBytes(int participants, int signers)
        {
            long n = Math.Clamp(participants, 1, MAX_PARTICIPANTS), t = Math.Clamp(signers, 1, n);
            var largestBody = Math.Max(FrostRequestBodyLimits.SmallBodyBytes, Math.Max(FrostRequestBodyLimits.CommitmentSetBytes((int)n), FrostRequestBodyLimits.ShareBatchBytes((int)n)));
            return 2 * n * (t * 70 + 512) + 2048 * n + DkgSessionBaseBytes + HonestSessionTextBytes + n * HonestParticipantBytes + largestBody;
        }

        private static long FullCeremonyBytes(DKGSession s)
        {
            var n = s.ParticipantAddresses?.Count ?? 0;
            return FullCeremonyBytes(n, FrostDkgAttestation.CeremonyThreshold(n, s.RequiredThreshold, s.RekeyOf));
        }

        /// <summary>What a place counts for: the largest ceremony <paramref name="validators"/> may run, a creation's signed by all of them, a re-key's by the share every re-key uses.</summary>
        private static long DkgPlaceBytes(bool rekey, int validators) =>
            FullCeremonyBytes(validators, rekey ? Math.Max(FrostDkgAttestation.PairThreshold(validators), FrostDkgAttestation.RekeyThreshold(validators)) : validators);

        /// <summary>
        /// What all creations, or all re-keys, on this validator may hold in memory. A session is kept for an hour
        /// (<see cref="CleanupOldSessions"/>) and gives up its place after <see cref="DKG_UNPROGRESSED_SECONDS"/> without progress, so
        /// places alone did not bound it. The room follows the validator set up to <see cref="PlannedMaxValidators"/>.
        /// </summary>
        public static long DkgRoomBytes(bool rekey) => Math.Max(DkgRoomLeastBytes,
            (rekey ? RekeyPlacesAtLeast : CreationPlacesAtLeast) * DkgPlaceBytes(rekey, Math.Min(CeremonyValidatorsNow(), PlannedMaxValidators)) + DkgKeptBytes);

        /// <summary>
        /// How many creations, or re-keys, may be under way here at once: <see cref="MAX_DKG_SESSIONS"/> or <see cref="RekeyRoomSize"/>, or as
        /// many as their room holds in full (<see cref="DkgPlaceBytes"/>) when that is fewer. When they are taken, the ranking of
        /// the places says who gives one up (<see cref="DkgPlaceToTake"/>, <see cref="RekeyPlaceToTake"/>); the memory never does.
        /// </summary>
        public static int DkgPlaces(bool rekey) =>
            (int)Math.Clamp((DkgRoomBytes(rekey) - DkgKeptBytes) / DkgPlaceBytes(rekey, CeremonyValidatorsNow()), 1, rekey ? RekeyRoomSize() : MAX_DKG_SESSIONS);

        /// <summary>Tests only: how many validators may take part in a key ceremony, in place of the registry.</summary>
        internal static Func<int>? CeremonyValidatorsForTests;
        private static readonly object CeremonyValidatorsGate = new();
        private static ((long, string?, long) At, int Count)? _ceremonyValidators;

        /// <summary>How many validators may take part in a key ceremony now (<see cref="FrostDkgAttestation.EligibleAtTip"/>), read once for each state of the chain (<see cref="StateNow"/>).</summary>
        internal static int CeremonyValidatorsNow()
        {
            if (CeremonyValidatorsForTests != null) return CeremonyValidatorsForTests();
            var at = StateNow();
            lock (CeremonyValidatorsGate)
            {
                if (_ceremonyValidators is { } known && known.At == at) return known.Count;
                try
                {
                    var count = Math.Max(1, FrostDkgAttestation.EligibleAtTip().Count);
                    _ceremonyValidators = (at, count);
                    return count;
                }
                catch (Exception ex)
                {
                    // Not kept: the next start reads again, and meanwhile the last count read holds, or the most there is room for.
                    ErrorLogUtility.LogError($"The validators of a key ceremony could not be counted: {ex.Message}", "FrostSessionStorage.CeremonyValidatorsNow");
                    return _ceremonyValidators?.Count ?? PlannedMaxValidators;
                }
            }
        }

        /// <summary>
        /// What a session holds for each participant beside its commitment and shares (<see cref="DkgHeldBytes"/>): its
        /// address in the list, its key, the one-time key its share was sealed with, and its place in each table.
        /// </summary>
        public const long HonestParticipantBytes = 2048;

        /// <summary>What a session holds once, beside its tables: its ids, its leader, where it came from, and its result.</summary>
        public const long HonestSessionTextBytes = 8192;

        /// <summary>
        /// The leaders the holders' and casters' room is for: the key holders' set (FrostDkgAttestation.SigningLeadersAtTip:
        /// the seats and S3C validators from SeatRolesHeight, the active validators below it), and the casters (a caster
        /// leads there whether or not that set names it), each with <see cref="MAX_SIGNING_SESSIONS_PER_LEADER"/> places. A
        /// caster the set also names is counted twice, which only makes the room larger.
        /// </summary>
        /// <summary>The holders' and casters' room as a start is judged against now.</summary>
        internal static int HoldersRoomNow() => SigningRoomForValidators(ActiveValidatorCount());

        private static int ActiveValidatorCount()
        {
            var validators = 0;
            try { validators = FrostDkgAttestation.SigningLeadersAtTip().Count; }   // the leaders a holder is checked against
            catch { }
            int casters;
            lock (Globals.KnownCastersLock) casters = Globals.KnownCasters.Count;
            return validators + casters + Globals.BootstrapCasterAddresses.Count;
        }
        /// <summary>1 while an answer with every Round 1 commitment of a ceremony is being written (GET /frost/dkg/round1): one at a time over all of them.</summary>
        internal static int WholeRound1SetAnswers;

        private static readonly object DkgMemoryGate = new();
        /// <summary>Room taken for state a session is about to keep, until it keeps it (<see cref="MakeRoomForDkgState"/>).</summary>
        private static readonly Dictionary<DKGSession, long> DkgReserved = new(ReferenceEqualityComparer.Instance);

        /// <summary>Sessions holding taken room now: none once every request that took it has ended.</summary>
        internal static int DkgReservedCount { get { lock (DkgMemoryGate) return DkgReserved.Count; } }

        /// <summary>Room taken by <see cref="MakeRoomForDkgState"/>, given back when the work it was taken for ends.</summary>
        public sealed class DkgRoom : IDisposable
        {
            private readonly DKGSession _session;
            private readonly long _bytes;
            private bool _givenBack;
            private bool _holdsPlace;
            internal DkgRoom(DKGSession session, long bytes, bool holdsPlace)
            {
                _session = session;
                _bytes = bytes;
                _holdsPlace = holdsPlace;
            }

            // Handing off a creation's answer ends its step even if sending the answer takes time.
            // Keep the reservation until disposal. Re-keys keep both through the answer.
            internal void Answering()
            {
                if (string.IsNullOrEmpty(_session.RekeyOf))
                    lock (DkgMemoryGate) EndStep();
            }

            private void EndStep()
            {
                if (!_holdsPlace) return;
                _holdsPlace = false;
                _session.RoomsTaken--;
            }

            public void Dispose()
            {
                lock (DkgMemoryGate)
                {
                    if (_givenBack) return;
                    _givenBack = true;
                    EndStep();
                    if (!DkgReserved.TryGetValue(_session, out var held)) return;
                    if (held > _bytes) DkgReserved[_session] = held - _bytes;
                    else DkgReserved.Remove(_session);
                }
            }
        }

        /// <summary>
        /// What a session holds before anything is kept in it: itself and its eight tables, each made with a lock for
        /// every processor.
        /// </summary>
        public static long DkgSessionBaseBytes => 1024 + 8L * (512 + 40L * Environment.ProcessorCount);

        /// <summary>What a kept text holds beside its characters: the string itself and its place in a list or a table.</summary>
        public const int DkgTextOverheadBytes = 64;

        private static long DkgText(string? text) => text == null ? 0 : 2L * text.Length + DkgTextOverheadBytes;

        private static long DkgTexts(IEnumerable<KeyValuePair<string, string>> table) => table.Sum(e => DkgText(e.Key) + DkgText(e.Value));

        private static long DkgParticipantBytes(DKGSession s)
        {
            var counted = s.ParticipantBytes;
            int count = s.ParticipantAddresses?.Count ?? 0, keyCount = s.ParticipantKeys.Count;
            if (ReferenceEquals(counted.List, s.ParticipantAddresses) && counted.Count == count && ReferenceEquals(counted.Keys, s.ParticipantKeys) && counted.KeyCount == keyCount)
                return counted.Bytes;
            var bytes = (s.ParticipantAddresses?.Sum(DkgText) ?? 0) + DkgTexts(s.ParticipantKeys);
            s.ParticipantBytes = (s.ParticipantAddresses, count, s.ParticipantKeys, keyCount, bytes);
            return bytes;
        }

        /// <summary>
        /// About what a session holds in memory: everything kept with it, from its start on. The participant list and
        /// each participant's key are kept from the start, so a session that never went further holds them too, and
        /// they are most of what such a session holds.
        /// </summary>
        public static long DkgHeldBytes(DKGSession s) => DkgSessionBaseBytes
            + DkgText(s.SessionId) + DkgText(s.SmartContractUID) + DkgText(s.LeaderAddress) + DkgText(s.SourceIp) + DkgText(s.RekeyOf)
            + DkgText(s.ContentSigner) + DkgText(s.StartRemoteIp) + DkgText(s.StartBodyHash)
            + DkgParticipantBytes(s) + DkgTexts(s.SealEphemerals)
            + DkgTexts(s.Round1Commitments) + DkgTexts(s.CommitmentHashes) + DkgTexts(s.ReceivedSharesJson) + s.Round3Verifications.Keys.Sum(DkgText)
            + DkgText(s.GeneratedSharesJson) + DkgText(s.Round1SecretPackage) + DkgText(s.Round2Secret)
            + DkgText(s.FinalKeyPackage) + DkgText(s.FinalPubkeyPackage)
            + DkgText(s.GroupPublicKey) + DkgText(s.TaprootAddress) + DkgText(s.DKGProof);

        /// <summary>What a session holds, with the room taken for it. Called with <see cref="DkgMemoryGate"/> held.</summary>
        private static long DkgTakenBytes(DKGSession s) => DkgHeldBytes(s) + (DkgReserved.TryGetValue(s, out var reserved) ? reserved : 0);

        /// <summary>
        /// Room for <paramref name="session"/> to hold <paramref name="incomingBytes"/> more. A ceremony under way has had it since its
        /// start, up to its full size (<see cref="FullCeremonyBytes(int, int)"/>): nothing another ceremony holds refuses it. One left
        /// without progress takes a place again first, if one is free. Null when there is room; otherwise why not, and the
        /// caller refuses what it was given. The room is held by <paramref name="room"/> until the caller has kept what it was
        /// taken for, and until then the ceremony holds its place (<see cref="DkgIsUnderWay"/>).
        /// </summary>
        public static string? MakeRoomForDkgState(DKGSession session, long incomingBytes, long nowSeconds, out DkgRoom? room) =>
            ReserveDkgRoom(session, incomingBytes, nowSeconds, true, out room);

        /// <summary>A creation's incoming body needs memory but does not count as progress.
        /// The step that keeps state checks its place again after the read.</summary>
        internal static string? MakeRoomForDkgBody(DKGSession session, long incomingBytes, long nowSeconds, out DkgRoom? room) =>
            ReserveDkgRoom(session, incomingBytes, nowSeconds, !string.IsNullOrEmpty(session.RekeyOf), out room);

        private static string? ReserveDkgRoom(DKGSession session, long incomingBytes, long nowSeconds, bool holdsPlace, out DkgRoom? room)
        {
            room = null;
            lock (DkgPlaceGate)
            {
                var again = !DkgIsUnderWay(session, nowSeconds);
                if (again && PlaceAgainRefusal(session, nowSeconds) is { } noPlace) return noPlace;
                lock (DkgMemoryGate)
                {
                    if ((again || DkgTakenBytes(session) + incomingBytes > FullCeremonyBytes(session)) && !DropForRoom(session, incomingBytes, nowSeconds))
                        return "Busy: key ceremonies hold all the memory this validator gives them. Ask again later.";
                    // Nothing is held for no bytes: an entry is only ever made for room that its release gives back.
                    if (incomingBytes > 0) DkgReserved[session] = (DkgReserved.TryGetValue(session, out var reserved) ? reserved : 0) + incomingBytes;
                    if (holdsPlace) session.RoomsTaken++;
                    room = new DkgRoom(session, Math.Max(0, incomingBytes), holdsPlace);
                    return null;
                }
            }
        }

        /// <summary>Why a ceremony that lost its place (<see cref="DKG_UNPROGRESSED_SECONDS"/>) cannot take one again, or null: every limit a start has. Called with <see cref="DkgPlaceGate"/> held.</summary>
        private static string? PlaceAgainRefusal(DKGSession session, long nowSeconds)
        {
            if (session.IsCompleted || session.IsAborted) return "This ceremony has ended here.";
            var rekey = !string.IsNullOrEmpty(session.RekeyOf);
            var others = DkgPlaceHolders().Where(s => !ReferenceEquals(s, session) && string.IsNullOrEmpty(s.RekeyOf) != rekey && DkgIsUnderWay(s, nowSeconds)).ToList();
            // The place kept since its own start is not another's, and is among those taken as it is: the ceremony goes on in it also where
            // the room became smaller since.
            var hasItsOwn = others.RemoveAll(s => s is KeptDkgPlace place && string.Equals(place.TakenBy, session.SessionId, StringComparison.Ordinal)) > 0;
            var free = (hasItsOwn || others.Count < DkgPlaces(rekey))
                && others.Count(s => CountsFor(s, session.LeaderAddress, session.LeaderSigned))
                    < (rekey ? MAX_REKEY_DKG_SESSIONS_PER_LEADER : MAX_DKG_SESSIONS_PER_LEADER)
                && (rekey || string.IsNullOrEmpty(session.SourceIp) || others.Count(s => string.Equals(s.SourceIp, session.SourceIp, StringComparison.Ordinal)) < MAX_DKG_SESSIONS_PER_SOURCE);
            return free ? null : $"Busy: this ceremony went no step further for {DKG_UNPROGRESSED_SECONDS} seconds, and its place was taken. Ask again later.";
        }

        /// <summary>
        /// Whether <paramref name="session"/>, under way, and everything else of its kind fit their room (<see cref="DkgRoomBytes"/>), each
        /// ceremony under way counted at its full size. Where they do not, ceremonies that hold no place are dropped until they do:
        /// first those left without progress, oldest first, then finished ones, the oldest of the network (a re-key's: of the
        /// leader) that keeps the most of them, so one network finishing many does not push out another's before its result is
        /// collected. With <paramref name="later"/> they are only put there, for a start that may be refused still: the caller drops them (<see cref="DropDkg"/>)
        /// before it gives <see cref="DkgPlaceGate"/> up, and until then none of them takes a place again. Called with that and <see cref="DkgMemoryGate"/> held.
        /// </summary>
        private static bool DropForRoom(DKGSession session, long incomingBytes, long nowSeconds, List<DKGSession>? later = null)
        {
            var rekey = !string.IsNullOrEmpty(session.RekeyOf);
            var others = DKGSessions.Values.Where(s => !ReferenceEquals(s, session) && string.IsNullOrEmpty(s.RekeyOf) != rekey).ToList();
            var noPlace = others.Where(s => !DkgIsUnderWay(s, nowSeconds)).ToDictionary(s => s, DkgTakenBytes);
            var limit = DkgRoomBytes(rekey);
            var total = Math.Max(FullCeremonyBytes(session), DkgTakenBytes(session) + incomingBytes) + noPlace.Values.Sum()
                + others.Where(s => !noPlace.ContainsKey(s)).Sum(s => Math.Max(FullCeremonyBytes(s), DkgTakenBytes(s)));
            // A creation can lose its place during a read. Count its actual bytes until the
            // request ends, including a reservation whose session has just been replaced.
            if (!rekey)
            {
                foreach (var (held, bytes) in DkgReserved)
                    if (!ReferenceEquals(held, session) && string.IsNullOrEmpty(held.RekeyOf)
                        && (held.SessionId == null || !DKGSessions.TryGetValue(held.SessionId, out var current) || !ReferenceEquals(current, held)))
                        total += bytes;
            }
            void Drop(DKGSession s)
            {
                if (!rekey && DkgReserved.ContainsKey(s)) return;
                if (later != null) later.Add(s); else DropDkg(s);
                total -= noPlace[s];
            }
            foreach (var s in noPlace.Keys.Where(s => !s.IsCompleted).OrderBy(s => s.StartTimestamp).ToList())
            {
                if (total <= limit) return true;
                Drop(s);
            }
            var finished = noPlace.Keys.Where(s => s.IsCompleted).GroupBy(s => (rekey ? s.LeaderAddress : s.SourceIp) ?? "", StringComparer.Ordinal)
                .Select(g => new Queue<DKGSession>(g.OrderBy(s => s.StartTimestamp))).ToList();
            while (total > limit && finished.Count > 0)
            {
                var most = finished.MaxBy(q => q.Count)!;
                Drop(most.Dequeue());
                if (most.Count == 0) finished.Remove(most);
            }
            return total <= limit;
        }

        private static void DropDkg(DKGSession s)
        {
            AbortDkg(s);
            DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(s.SessionId, s));
        }

        /// <summary>
        /// Drops what a finished ceremony no longer needs: the participants' commitments but this validator's own, kept as the
        /// hashes a report names them by (<see cref="FrostDkgBlame.CommitmentHash"/>), the shares made and received, and the secrets its key
        /// was made from. Its result, its attestation and what a report against it asks for are answered as before. A finished
        /// ceremony kept several megabytes until a quarter of an hour after its start, and a few networks finishing their own
        /// filled the room.
        /// </summary>
        public static void KeepOnlyTheResult(DKGSession s, string? ownAddress)
        {
            lock (s.StageGate)
            {
                foreach (var (member, commitment) in s.Round1Commitments) s.CommitmentHashes[member] = FrostDkgBlame.CommitmentHash(commitment);
                foreach (var member in s.Round1Commitments.Keys.Where(m => !string.Equals(m, ownAddress, StringComparison.Ordinal)).ToList()) s.Round1Commitments.TryRemove(member, out _);
                s.ReceivedSharesJson.Clear();
                s.ReceivedShares.Clear();
                s.GeneratedSharesJson = null;
                s.Round2Secret = null;
                s.FinalKeyPackage = null; // it is in the key store (FrostValidatorKeyStore), which is read to sign
            }
        }

        /// <summary>The hash a report names a participant's commitment by, or null when this session has none of it: from the commitment, or once the ceremony is finished as it was kept.</summary>
        public static string? CommitmentHashOf(DKGSession s, string member) =>
            s.Round1Commitments.TryGetValue(member, out var commitment) && !string.IsNullOrEmpty(commitment) ? FrostDkgBlame.CommitmentHash(commitment)
            : s.CommitmentHashes.TryGetValue(member, out var hash) ? hash : null;

        /// <summary>
        /// Counts a creation with <paramref name="network"/>, the one its key holder's signed post came from, while that network
        /// has a place left: a start is signed for every participant, so a copy a participant sent on may have opened the
        /// session, and it was then counted with the sender's network.
        /// </summary>
        public static void CountWithNetwork(DKGSession s, string? network, long nowSeconds)
        {
            if (string.IsNullOrEmpty(network) || !string.IsNullOrEmpty(s.RekeyOf) || string.Equals(s.SourceIp, network, StringComparison.Ordinal)) return;
            lock (DkgPlaceGate)
                if (DkgPlaceHolders().Count(o => !ReferenceEquals(o, s) && string.IsNullOrEmpty(o.RekeyOf) && DkgIsUnderWay(o, nowSeconds)
                        && string.Equals(o.SourceIp, network, StringComparison.Ordinal)) < MAX_DKG_SESSIONS_PER_SOURCE)
                {
                    s.SourceIp = network;
                    if (KeptPlaceOf(s.SessionId, s.LeaderAddress) is { } place)
                    {
                        place.SourceIp = network;
                        SaveKeptDkgPlaces();
                    }
                }
        }

        /// <summary>
        /// Why a re-key's start is not taken from this leader: only a validator that may hold a key share leads one (active,
        /// funded, its stake bonded for the minimum age, as for a ceremony's participants). Null when it may.
        /// </summary>
        public static string? RekeyLeaderRefusal(string? leaderAddress, Func<string, bool>? mayHoldAShare = null)
        {
            if (string.IsNullOrEmpty(leaderAddress)) return "A re-key's ceremony needs a leader.";
            var eligible = mayHoldAShare ?? (a =>
            {
                var v = UnlistedSeats.Find(a);
                return v?.IsActive == true && VerifiedXCore.Services.ValidatorBond.CeremonyEligible(new[] { v }, (Globals.LastBlock?.Height ?? 0) + 1).Count > 0;
            });
            return eligible(leaderAddress) ? null : "A re-key's ceremony is led by an active vBTC validator whose stake has been bonded for the minimum age.";
        }

        /// <summary>
        /// Gives a ceremony up (its coordinator's attempt failed): it holds no place from now on and its secrets are
        /// dropped. A finished ceremony is left alone: its key package may be the vault's. False when there is nothing to give up.
        /// </summary>
        public static bool AbortDkg(DKGSession s)
        {
            // Under the ceremony's step lock, the lock every share is taken under (TakeDkgShare): however a ceremony is
            // given up, no share lands in it after what it held was cleared.
            lock (s.StageGate)
            {
                if (s.IsCompleted || s.IsAborted) return false;
                s.IsAborted = true;
                s.Round1SecretPackage = null;
                s.Round2Secret = null;
                s.GeneratedSharesJson = null;
                s.ReceivedSharesJson.Clear();
                s.ReceivedShares.Clear();
                // Nothing is asked of a given-up ceremony again (a later attempt runs under a new session id, and this one's
                // id stays refused as a start already used): it is not kept, so what it held is free at once.
                if (s.SessionId != null) DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(s.SessionId, s));
            }
            // A body still being read for it, or an answer being made, ends now: it would hold its memory outside every room.
            s.EndRequests();
            return true;
        }

        /// <summary>
        /// Marks a ceremony finished, its key made here. False for one given up meanwhile (<see cref="AbortDkg"/>, under the same lock): its key is not
        /// kept, as another ceremony may run under its UID by now.
        /// </summary>
        public static bool FinishDkg(DKGSession s)
        {
            lock (s.StageGate) return !s.IsAborted && (s.IsCompleted = true);
        }

        /// <summary>
        /// Max IN-PROGRESS DKG sessions a single leader address may hold open. Without a per-leader
        /// cap, any address can fill the global cap and block legitimate contract creation. Must
        /// exceed the coordinator's own start-retry count (each retry opens a new session id under
        /// the same leader) or a legitimate retry would be refused by exactly the validators it needs.
        /// A web wallet's attempts signed by its owner alone, up to MaxPreSignedDkgAttempts, are not given up on the
        /// participants and hold their places for two minutes, so the fifth and sixth were refused (#274). A coordinator
        /// holding the leader's key, or the key a web wallet's owner delegated to, gives up each failed attempt here before
        /// the next, so its later attempts take the places its earlier ones left.
        /// </summary>
        public const int MAX_DKG_SESSIONS_PER_LEADER = 7;

        /// <summary>An in-progress DKG session older than this no longer counts against its leader.</summary>
        public const int DKG_LEADER_CAP_WINDOW_SECONDS = 900;
        
        /// <summary>
        /// The least room there is here for signing sessions led by a key's holders and by casters
        /// (<see cref="SigningRoomForValidators"/>: it follows the validator set). One session signs one input of one
        /// Bitcoin transaction, and a vault the chain watches can have many withdrawals being signed at once, each led in
        /// turn by several of its signers: 50 sessions kept for an hour were used up by a handful of ordinary withdrawals,
        /// and could be filled on purpose by the requester of one small pinned withdrawal (second path audit, 14 October
        /// 2026).
        /// </summary>
        public const int MAX_SIGNING_SESSIONS = 500;

        /// <summary>
        /// Finished signing sessions kept here (a finished session holds no place, but is kept for its ten minutes). A
        /// number of their own, beside the rooms and not over them: the oldest make way for a new start
        /// (<see cref="DropFinishedForRoom"/>), and a session that holds a place is counted in its room and nowhere else.
        /// Counted together with the open sessions, the sessions of rooms that between them hold more than this number
        /// reached it before either room was full, and every start was refused with places to spare. What a validator
        /// keeps is then at most its rooms' places and this many more.
        /// </summary>
        public const int MAX_SIGNING_SESSIONS_HELD = 2_000;

        /// <summary>A signing session whose share was given is dropped this long after it was started.</summary>
        public const int SIGNING_SESSION_SECONDS = 600;

        /// <summary>
        /// How long a signing session holds its place, and is kept, without its Round 2: as a key ceremony that goes no
        /// step further (<see cref="DKG_UNPROGRESSED_SECONDS"/>). A leader asks for the shares as soon as it has the
        /// commitments, within about a minute of its start (two requests, each answered or given up within thirty
        /// seconds); a session whose leader never did kept its place for ten minutes.
        /// </summary>
        public const int SIGNING_UNPROGRESSED_SECONDS = 120;

        /// <summary>
        /// Signing sessions one leader may have open on this validator. A leader signs a transaction one input after
        /// another, each session done before the next is started, and a key's holders lead the pinned payments one after
        /// another, so signing needs one open session a leader. Eight leaves room for an address that leads several
        /// payments at once (an exchange's node), and for sessions of attempts whose end did not reach this validator,
        /// which keep their place for <see cref="SIGNING_UNPROGRESSED_SECONDS"/>. A limit far above what signing needs let
        /// a few leaders hold most of a validator's room between them.
        /// </summary>
        public const int MAX_SIGNING_SESSIONS_PER_LEADER = 8;

        /// <summary>
        /// Signing sessions led by requesters (addresses that hold no share of the key and are no caster) that may be open
        /// here for one vault. A requester's place is its vault's, never another vault's: an address costs nothing to
        /// make, so places charged to requesters alone, in one room for every vault, were all taken by a few of them,
        /// whichever vault they signed for.
        /// </summary>
        public const int MAX_REQUESTER_LED_SIGNING_SESSIONS_PER_VAULT = 8;

        /// <summary>
        /// Requester-led signing sessions open here in all: what they may hold in memory together. Reached only with
        /// many vaults each at <see cref="MAX_REQUESTER_LED_SIGNING_SESSIONS_PER_VAULT"/>, and then it refuses requesters
        /// only: the places of a key's holders and of casters are apart (<see cref="SigningRoomForValidators"/>).
        /// </summary>
        public const int MAX_REQUESTER_LED_SIGNING_SESSIONS = 1_000;

        /// <summary>
        /// Signing sessions one leader may have open here for the same thing to sign (one input of one transaction).
        /// Counted per leader: a limit across leaders let one leader's sessions refuse every other leader of that input
        /// for as long as it renewed them. A leader's new start for an input takes the place of its earlier one
        /// (<see cref="DropSupersededSigningSessions"/>).
        /// </summary>
        public const int MAX_SIGNING_SESSIONS_PER_LEADER_AND_HASH = 1;

        /// <summary>
        /// The room for signing sessions led by a key's holders and by casters, with <paramref name="validators"/> active
        /// validators: every one of them may hold <see cref="MAX_SIGNING_SESSIONS_PER_LEADER"/>, and there is never less
        /// than <see cref="MAX_SIGNING_SESSIONS"/>. A fixed number is outgrown by the validator set, and is filled by the
        /// few leaders whose limits add up to it.
        /// </summary>
        public static int SigningRoomForValidators(int validators) =>
            Math.Max(MAX_SIGNING_SESSIONS, MAX_SIGNING_SESSIONS_PER_LEADER * Math.Max(0, validators));

        /// <summary>
        /// A room of signing places: what a place is charged to, how many places one such party may hold, and how many
        /// there are for a validator set of a given size.
        /// </summary>
        public sealed record SigningRoom(string Name, string ChargedTo, int PerParty, Func<int, int> Places);

        /// <summary>
        /// The rooms <see cref="SigningStartRefusal"/> keeps. A place is charged to something that is not made for
        /// nothing (a validator, a vault), and a room is filled only by many such parties, each at its limit: a test
        /// holds every room declared here to that.
        /// </summary>
        public static IReadOnlyList<SigningRoom> SigningRooms { get; } = new[]
        {
            new SigningRoom("led by a holder of the key or a caster", "the leader", MAX_SIGNING_SESSIONS_PER_LEADER, SigningRoomForValidators),
            new SigningRoom("led by a requester", "the vault", MAX_REQUESTER_LED_SIGNING_SESSIONS_PER_VAULT, _ => MAX_REQUESTER_LED_SIGNING_SESSIONS),
        };

        /// <summary>Whether a signing session holds a place: its share not given, and started within <see cref="SIGNING_UNPROGRESSED_SECONDS"/>.</summary>
        public static bool SigningHoldsAPlace(SigningSession s, long nowSeconds) =>
            !s.NonceConsumed && s.StartTimestamp >= nowSeconds - SIGNING_UNPROGRESSED_SECONDS;

        /// <summary>How far a signing start's timestamp may be from this validator's clock, in seconds: an old start cannot be sent again to use up its leader's room.</summary>
        private static readonly ConcurrentDictionary<string, long> _signingStartsSeen = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, (long Timestamp, long SeenAt)> _newestStart = new(StringComparer.Ordinal);
        private static readonly object _newestStartLock = new();

        /// <summary>
        /// A watched vault's verified start for (leader, vault, request, input): false when a newer start of the leader's for
        /// the same input was verified here before. Otherwise it becomes the newest, whatever happens to it after (refused
        /// for room or clock, or opened). Starts the leader gave up stay given up: a signer holding them could open them one
        /// after another as each place came free and keep a recovered validator out of the leader's signing (round 20).
        /// </summary>
        public static bool TakeStartOrder(string leader, string? scUID, string? requestHash, int inputIndex, long timestamp)
        {
            var key = $"{leader}|{scUID}|{requestHash}|{inputIndex}";
            var now = TimeUtil.GetTime();
            lock (_newestStartLock)
            {
                if (_newestStart.TryGetValue(key, out var newest) && timestamp < newest.Timestamp)
                    return false;
                _newestStart[key] = (Math.Max(timestamp, newest.Timestamp), now);
                if (_newestStart.Count > 10_000)
                    foreach (var old in _newestStart.Where(kv => now - kv.Value.SeenAt > 2 * SIGNING_START_MAX_AGE_SECONDS).Select(kv => kv.Key).ToList())
                        _newestStart.Remove(old);
                return true;
            }
        }

        /// <summary>
        /// The leader's other sessions here for one input, opened by starts no newer than <paramref name="timestamp"/>:
        /// given up by the start that has it (<paramref name="sessionId"/>, whose own session is left). A start with the
        /// same timestamp takes the earlier one's place too: kept beside it, a leader held two places for one input, and
        /// only the later of the two could ever be given a share.
        /// </summary>
        /// <remarks>With <paramref name="finishedOnly"/> only sessions whose share was given are dropped (a start that is not signed in full gives up nothing still open).</remarks>
        public static void DropSupersededSigningSessions(string leader, string? scUID, string? requestHash, int inputIndex, long timestamp, string? sessionId = null, bool finishedOnly = false)
        {
            foreach (var (id, s) in SigningSessions.Where(kv => kv.Value.LeaderAddress == leader && kv.Value.SmartContractUID == scUID
                         && kv.Value.WithdrawalRequestHash == requestHash && kv.Value.InputIndex == inputIndex && kv.Value.LeaderStartTimestamp <= timestamp
                         && (!finishedOnly || kv.Value.NonceConsumed)
                         && !string.Equals(kv.Key, sessionId, StringComparison.Ordinal)).ToList())
                DropSigningSession(id);
        }

        /// <summary>
        /// What the finished signing sessions kept here may hold together. A session keeps what its start named (the
        /// signers, the transaction's outpoints, the signatures), and <see cref="MAX_SIGNING_SESSIONS_HELD"/> counts
        /// sessions whatever their size: this bounds what they hold. Past it the leader whose finished sessions hold
        /// the most gives up its oldest (<see cref="DropFinishedForRoom"/>), so one leader's large sessions do not push
        /// out every other leader's.
        /// </summary>
        public const long MAX_FINISHED_SIGNING_BYTES = 128L * 1024 * 1024;

        /// <summary>What a signing session holds in memory, from the texts it keeps (two bytes a character).</summary>
        public static long SigningHeldBytes(SigningSession s)
        {
            static long Of(string? text) => text?.Length ?? 0;
            static long All(IEnumerable<string>? texts) => texts?.Sum(t => 16L + (t?.Length ?? 0)) ?? 0;
            return 2L * (Of(s.SessionId) + Of(s.MessageHash) + Of(s.SmartContractUID) + Of(s.LeaderAddress) + Of(s.VaultUID) + Of(s.WithdrawalRequestHash)
                + Of(s.StartContentSignature) + Of(s.StartMessage) + Of(s.LeaderStartSignature) + Of(s.LeaderRemoteIp) + Of(s.BtcTxId) + Of(s.MyKeyPackage)
                + All(s.SignerAddresses) + All(s.TxInputOutpoints) + All(s.StoredParticipantOrder)
                + s.Round1Nonces.Sum(n => 16L + n.Key.Length + (n.Value?.Length ?? 0))) + (s.NonceSecret?.Length ?? 0);
        }

        /// <summary>
        /// Takes a signing session out of the store. A nonce it still holds is zeroed with it rather than left in memory
        /// until the collector reuses it; a Round 2 already running for the session finds no nonce and gives no share.
        /// </summary>
        public static bool DropSigningSession(string id)
        {
            if (!SigningSessions.TryRemove(id, out var dropped)) return false;
            dropped.WipeNonceSecret();
            return true;
        }

        /// <summary>Notes a signing session id this validator opened (kept twice the longest a start's signature is in date).</summary>
        public static void NoteSigningStart(string sessionId)
        {
            var now = TimeUtil.GetTime();
            _signingStartsSeen[sessionId] = now;
            if (_signingStartsSeen.Count > 10_000)
                foreach (var old in _signingStartsSeen.Where(kv => now - kv.Value > 2 * SIGNING_START_MAX_AGE_SECONDS).Select(kv => kv.Key).ToList())
                    _signingStartsSeen.TryRemove(old, out _);
        }

        /// <summary>Whether this validator opened a signing session under this id within twice a start's signature's life.</summary>
        public static bool SigningStartSeen(string sessionId) =>
            _signingStartsSeen.TryGetValue(sessionId, out var at) && TimeUtil.GetTime() - at <= 2 * SIGNING_START_MAX_AGE_SECONDS;

        public const int SIGNING_START_MAX_AGE_SECONDS = 1800; // wide enough for a wallet that signs its start, then asks for the ceremony a while later

        /// <summary>
        /// Makes room under <see cref="MAX_SIGNING_SESSIONS_HELD"/> by dropping the oldest finished sessions (their share
        /// given). Finished sessions are kept ten minutes and counted against that number, though no per-leader cap
        /// counts them: one leader starting, finishing and starting again (the same start may be sent again) filled it
        /// and every start here, the vault's holders' and the casters' included, was refused (fifth review, round 35).
        /// Only the finished ones are counted, and only they are dropped: open sessions are their rooms' matter.
        /// </summary>
        /// <remarks>
        /// Called when a start arrives and when a session finishes. <paramref name="keep"/> is the session that has just
        /// finished, whose share is being given: it is counted and never dropped.
        /// </remarks>
        public static void DropFinishedForRoom(string? keep = null)
        {
            var finished = SigningSessions.Where(kv => kv.Value.NonceConsumed).ToList();
            bool Kept(KeyValuePair<string, SigningSession> kv) => keep != null && string.Equals(kv.Key, keep, StringComparison.Ordinal);
            var over = finished.Count - MAX_SIGNING_SESSIONS_HELD + (keep == null ? 1 : 0); // a start needs a place for its own session
            if (over > 0)
            {
                var oldest = finished.Where(kv => !Kept(kv)).OrderBy(kv => kv.Value.StartTimestamp).Take(over).ToList();
                foreach (var kv in oldest) DropSigningSession(kv.Key);
                finished = finished.Except(oldest).ToList();
            }

            // What they hold: past the bound, the leader holding the most gives up its oldest, until it is met.
            var held = finished.ToDictionary(kv => kv.Key, kv => SigningHeldBytes(kv.Value), StringComparer.Ordinal);
            var total = held.Values.Sum();
            if (total <= MAX_FINISHED_SIGNING_BYTES) return;
            // A leader's total counts every finished session it has here, the kept one too; the kept one is only never dropped.
            var leaderBytes = finished.GroupBy(kv => kv.Value.LeaderAddress ?? "", StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(kv => held[kv.Key]), StringComparer.Ordinal);
            var droppable = finished.Where(kv => !Kept(kv)).GroupBy(kv => kv.Value.LeaderAddress ?? "", StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new Queue<KeyValuePair<string, SigningSession>>(g.OrderBy(kv => kv.Value.StartTimestamp)), StringComparer.Ordinal);
            while (total > MAX_FINISHED_SIGNING_BYTES && droppable.Count > 0)
            {
                var most = droppable.Keys.OrderByDescending(l => leaderBytes[l]).ThenBy(l => l, StringComparer.Ordinal).First();
                var drop = droppable[most].Dequeue();
                DropSigningSession(drop.Key);
                total -= held[drop.Key];
                leaderBytes[most] -= held[drop.Key];
                if (droppable[most].Count == 0) droppable.Remove(most);
            }
        }

        private static readonly object SigningPlaceGate = new();

        /// <summary>
        /// Keeps <paramref name="session"/> if its room still has a place for it, one start at a time. The route's earlier
        /// <see cref="SigningStartRefusal"/> is a fast refusal: between it and here the route loads the key and makes the
        /// nonce, and other starts were kept meanwhile, so the place is judged again as the session is put in. Null when it
        /// was kept; otherwise why not, with <paramref name="idTaken"/> set when another session already has its id.
        /// A session not kept is never signed in: its nonce is zeroed here.
        /// </summary>
        public static string? TryKeepSigningSession(SigningSession session, out bool idTaken)
        {
            idTaken = false;
            lock (SigningPlaceGate)
            {
                if (SigningStartRefusal(SigningSessions.Values.ToList(), session.LeaderAddress, session.MessageHash, session.LedByRequester, session.VaultUID) is { } noRoom)
                {
                    session.WipeNonceSecret();
                    return noRoom;
                }
                if (SigningSessions.TryAdd(session.SessionId, session)) return null;
                session.WipeNonceSecret();
                idTaken = true;
                return "Signing session already exists";
            }
        }

        /// <summary>
        /// Why a new signing session is refused for want of room; null when there is room. Counted over the sessions
        /// given (the ones kept), so the rule can be tested without the store. With no leader given only what can be
        /// judged before the leader's signature has been checked is judged: the finished sessions kept, and whether every
        /// room is full.
        /// </summary>
        /// <remarks>
        /// There are two rooms (<see cref="SigningRooms"/>), and a session takes a place in one of them only. One led by a
        /// holder of the key or by a caster is counted against its leader, in a room that follows the validator set
        /// (<paramref name="validators"/>; this node's count when not given). One led by a requester
        /// (<paramref name="ledByRequester"/>) is counted against its vault (<paramref name="vaultUid"/>) as well. Neither
        /// room is refused for what the other holds, and no number over both rooms refuses a start that has a place in
        /// its own: the finished sessions kept have theirs (<see cref="MAX_SIGNING_SESSIONS_HELD"/>).
        /// </remarks>
        public static string? SigningStartRefusal(IEnumerable<SigningSession> open, string? leaderAddress, string? messageHash, bool ledByRequester = false,
            string? vaultUid = null, long? nowSeconds = null, int? validators = null)
        {
            var held = open as ICollection<SigningSession> ?? open.ToList();
            if (held.Count(x => x.NonceConsumed) >= MAX_SIGNING_SESSIONS_HELD)
                return "Maximum concurrent signing sessions reached. Try again later.";
            // A session whose share this validator has given is done here: it no longer holds a place. It held one for
            // its full ten minutes, and a leader that had signed one 50-input transaction was refused for the next
            // (fifth review, round 25). The finished ones are still kept (above) for their own ten minutes. Nor does one
            // whose Round 2 has not come within SIGNING_UNPROGRESSED_SECONDS.
            var now = nowSeconds ?? TimeUtil.GetTime();
            var sessions = held.Where(x => SigningHoldsAPlace(x, now)).ToList();
            var ledByRequesters = sessions.Count(x => x.LedByRequester);
            var roomForValidators = SigningRoomForValidators(validators ?? ActiveValidatorCount());
            var validatorsRoomFull = sessions.Count - ledByRequesters >= roomForValidators;
            var requestersRoomFull = ledByRequesters >= MAX_REQUESTER_LED_SIGNING_SESSIONS;
            if (string.IsNullOrEmpty(leaderAddress))
                return validatorsRoomFull && requestersRoomFull ? "Maximum concurrent signing sessions reached. Try again later." : null;
            if (ledByRequester)
            {
                if (requestersRoomFull)
                    return $"{MAX_REQUESTER_LED_SIGNING_SESSIONS} requester-led signing sessions are open here. Try again later; the vault's signers sign pinned transactions without you.";
                if (sessions.Count(x => x.LedByRequester && string.Equals(x.VaultUID, vaultUid, StringComparison.Ordinal)) >= MAX_REQUESTER_LED_SIGNING_SESSIONS_PER_VAULT)
                    return $"{MAX_REQUESTER_LED_SIGNING_SESSIONS_PER_VAULT} requester-led signing sessions are open here for this vault. Try again later.";
            }
            else if (validatorsRoomFull)
                return "Maximum concurrent signing sessions reached. Try again later.";
            if (sessions.Count(x => x.LeaderAddress == leaderAddress) >= MAX_SIGNING_SESSIONS_PER_LEADER)
                return $"This leader already has {MAX_SIGNING_SESSIONS_PER_LEADER} signing sessions open here. Try again later.";
            if (!string.IsNullOrEmpty(messageHash)
                && sessions.Count(x => x.LeaderAddress == leaderAddress && string.Equals(x.MessageHash, messageHash, StringComparison.OrdinalIgnoreCase)) >= MAX_SIGNING_SESSIONS_PER_LEADER_AND_HASH)
                return "This leader already has a signing session open here for the same input. Try again later.";
            return null;
        }
        
        /// <summary>
        /// Maximum number of participant addresses per session: the most a vault's key ceremony may have
        /// (<see cref="FrostDkgAttestation.MaxParticipants"/>). A lower cap here refused, at the start of a ceremony, the
        /// participant count consensus requires once the eligible validators outgrow it, so no public vault could be made.
        /// </summary>
        public const int MAX_PARTICIPANTS = FrostDkgAttestation.MaxParticipants;
        
        /// <summary>Minimum required threshold percentage</summary>
        public const int MIN_THRESHOLD = 51;
        
        /// <summary>Maximum required threshold percentage</summary>
        public const int MAX_THRESHOLD = 100;
        
        /// <summary>Maximum session ID length</summary>
        public const int MAX_SESSION_ID_LENGTH = 100;

        /// <summary>
        /// Whether a key ceremony's session id can be one: of letters, digits and marks alone, as every coordinator makes them. The database trims
        /// text and keeps an empty one as none, so an id with a space around it, or of spaces alone, was another one, or none, after a restart.
        /// </summary>
        public static bool IsDkgSessionId(string? sessionId) =>
            sessionId is { Length: > 0 and <= MAX_SESSION_ID_LENGTH } && sessionId.All(c => c is > ' ' and <= '~');

        /// <summary>
        /// Whether a key ceremony's contract id can be one: as <see cref="IsDkgSessionId"/>, and without capital letters, as every id is made. The key
        /// store takes an id with a space around it, or with other letters large, for the same one, and the rules for who leads a ceremony under an id do not.
        /// It compares text as en-US, which a node sets before it opens a database (Program.Main): each mark counts there, a hyphen and an apostrophe too,
        /// so no two ids that this lets in are the same one to it.
        /// </summary>
        public static bool IsDkgContractUid(string? smartContractUID) => IsDkgSessionId(smartContractUID) && !smartContractUID!.Any(c => c is >= 'A' and <= 'Z');
        
        /// <summary>Maximum commitment/share data length in characters (FIND-014: bound data before FFI, scaled for 200 participants)</summary>
        public const int MAX_COMMITMENT_DATA_LENGTH = 32768;
        
        public static ConcurrentDictionary<string, DKGSession> DKGSessions { get; } = new();

        /// <summary>
        /// Number of RECENT, IN-PROGRESS DKG sessions led by <paramref name="leaderAddress"/>.
        /// Completed sessions stay in storage until the hourly cleanup so results can be fetched, and
        /// abandoned ones linger too; neither may count against the leader, or a user creating a third
        /// contract (or the coordinator retrying a start) would be refused.
        /// </summary>
        public static int CountDkgSessionsForLeader(string? leaderAddress) => CountDkgSessionsForLeader(leaderAddress, TimeUtil.GetTime());

        public static int CountDkgSessionsForLeader(string? leaderAddress, long nowSeconds)
        {
            if (string.IsNullOrEmpty(leaderAddress)) return 0;
            var cutoff = nowSeconds - DKG_LEADER_CAP_WINDOW_SECONDS;
            return DKGSessions.Values.Count(s => !s.IsCompleted
                                                 && s.StartTimestamp >= cutoff
                                                 && string.Equals(s.LeaderAddress, leaderAddress, StringComparison.Ordinal));
        }

        /// <summary>
        /// True when another (not completed) DKG session already targets the same SmartContractUID.
        /// Two concurrent DKGs for one contract would finalize into two different group keys and
        /// split the validators; only one may be in flight.
        /// </summary>
        public static bool HasInProgressDkgForContract(string? smartContractUID, string? exceptSessionId)
        {
            if (string.IsNullOrEmpty(smartContractUID)) return false;
            return DKGSessions.Values.Any(s => !s.IsCompleted
                                               && string.Equals(s.SmartContractUID, smartContractUID, StringComparison.Ordinal)
                                               && !string.Equals(s.SessionId, exceptSessionId, StringComparison.Ordinal));
        }

        /// <summary>
        /// True when another in-progress DKG for the contract was started by a DIFFERENT leader.
        /// Two leaders racing one contract must be refused; a leader restarting its own ceremony
        /// (the coordinator retries a start with a fresh session id) is handled by
        /// <see cref="SupersedeOwnDkgSessions"/>.
        /// </summary>
        public static bool HasInProgressDkgForContractByOtherLeader(string? smartContractUID, string? leaderAddress, string? exceptSessionId)
        {
            if (string.IsNullOrEmpty(smartContractUID)) return false;
            // Only a ceremony under way: an idle or given-up one kept another leader off the UID for an hour, and a
            // validator could open such sessions under the UIDs it expected the next re-key leader to use (fourth review,
            // round 5). Two that both finish cannot both keep a key under one UID (the key store refuses a second).
            var now = TimeUtil.GetTime();
            return DKGSessions.Values.Any(s => DkgIsUnderWay(s, now)
                                               && string.Equals(s.SmartContractUID, smartContractUID, StringComparison.Ordinal)
                                               && !string.Equals(s.SessionId, exceptSessionId, StringComparison.Ordinal)
                                               && !string.Equals(s.LeaderAddress, leaderAddress, StringComparison.Ordinal));
        }

        /// <summary>
        /// Drops this leader's own earlier in-progress sessions for the contract (its start signature
        /// has already been verified by the caller). Returns how many were removed. A start without the leader's signature
        /// over the whole start (<paramref name="bySignedStart"/> false) drops only sessions like it: its signature covers
        /// "{sessionId}.{leader}.{timestamp}", which a signing start's signature also covers, so a holder could carry one to
        /// a participant under the UID of the vault the leader was creating and delete the leader's signed ceremony.
        /// </summary>
        public static int SupersedeOwnDkgSessions(string? smartContractUID, string? leaderAddress, string? exceptSessionId, bool bySignedStart)
        {
            var ended = 0;
            foreach (var session in OwnDkgSessions(smartContractUID, leaderAddress, exceptSessionId, bySignedStart))
                lock (session.StageGate)
                {
                    if (session.IsCompleted || !DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(session.SessionId, session))) continue;
                    AbortDkg(session);
                    ended++;
                }
            return ended;
        }

        /// <summary>This leader's other sessions for the contract, finished ones too: those a start signed in full (<paramref name="bySignedStart"/>), or not, may replace.</summary>
        private static List<DKGSession> OwnDkgSessions(string? smartContractUID, string? leaderAddress, string? exceptSessionId, bool bySignedStart)
        {
            if (string.IsNullOrEmpty(smartContractUID) || string.IsNullOrEmpty(leaderAddress)) return new List<DKGSession>();
            return DKGSessions.Where(kv => (bySignedStart || !kv.Value.LeaderSigned)
                                           && string.Equals(kv.Value.SmartContractUID, smartContractUID, StringComparison.Ordinal)
                                           && string.Equals(kv.Value.LeaderAddress, leaderAddress, StringComparison.Ordinal)
                                           && !string.Equals(kv.Key, exceptSessionId, StringComparison.Ordinal))
                .Select(kv => kv.Value).ToList();
        }

        /// <summary>
        /// True when this leader has a ceremony for the contract that it signed in full. A start for the same UID without that
        /// signature is then not the leader's: its own node always signs in full, and the start's signature may be one the
        /// leader gave for something else.
        /// </summary>
        public static bool HasLeaderSignedDkgForContract(string? smartContractUID, string? leaderAddress, string? exceptSessionId)
        {
            if (string.IsNullOrEmpty(smartContractUID) || string.IsNullOrEmpty(leaderAddress)) return false;
            return DKGSessions.Values.Any(s => s.LeaderSigned && !s.IsAborted
                                               && string.Equals(s.SmartContractUID, smartContractUID, StringComparison.Ordinal)
                                               && string.Equals(s.LeaderAddress, leaderAddress, StringComparison.Ordinal)
                                               && !string.Equals(s.SessionId, exceptSessionId, StringComparison.Ordinal));
        }

        /// <summary>
        /// Looks again once a start's session is kept. The route's check and the keeping are not one step, so the leader's
        /// signed start and a start for the same UID without that signature, arriving together, could both pass the check
        /// and both be kept. Now the signed session removes such sessions once it is kept, and an unsigned one that finds a
        /// signed session removes itself: whichever is kept second sees the other. False when the session was removed.
        /// </summary>
        public static bool KeepsItsPlaceAfterStart(DKGSession session)
        {
            if (session.LeaderSigned)
            {
                SupersedeOwnDkgSessions(session.SmartContractUID, session.LeaderAddress, session.SessionId, bySignedStart: false);
                return true;
            }
            if (!HasLeaderSignedDkgForContract(session.SmartContractUID, session.LeaderAddress, session.SessionId)) return true;
            if (DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(session.SessionId, session))) AbortDkg(session);
            return false;
        }

        /// <summary>
        /// The leader of the key ceremony this validator took part in under <paramref name="smartContractUID"/> with
        /// <paramref name="participant"/>: the leader of the one it finished with <paramref name="groupPublicKey"/>, else
        /// the leader of every session it holds under that id when they have one leader. Null when it holds none, or
        /// sessions of several leaders with none finished for that key. With <paramref name="finishedOnly"/>, only the
        /// leader of a ceremony it finished with that key: what this validator knows at first hand.
        /// </summary>
        public static string? CeremonyLeaderOf(string? smartContractUID, string? participant, string? groupPublicKey, bool finishedOnly = false)
        {
            if (string.IsNullOrEmpty(smartContractUID) || string.IsNullOrEmpty(participant)) return null;
            static string Key(string? k) => (k ?? "").Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? k!.Trim().Substring(2) : (k ?? "").Trim();
            var held = DKGSessions.Values.Where(s => string.Equals(s.SmartContractUID, smartContractUID, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(s.LeaderAddress) && s.ParticipantAddresses != null && s.ParticipantAddresses.Contains(participant)).ToList();
            var finished = held.Where(s => s.IsCompleted && Key(groupPublicKey).Length > 0 && string.Equals(Key(s.GroupPublicKey), Key(groupPublicKey), StringComparison.OrdinalIgnoreCase))
                .Select(s => s.LeaderAddress).Distinct(StringComparer.Ordinal).ToList();
            if (finished.Count == 1) return finished[0];
            if (finishedOnly) return null;
            var leaders = held.Select(s => s.LeaderAddress).Distinct(StringComparer.Ordinal).ToList();
            return leaders.Count == 1 ? leaders[0] : null;
        }

        /// <summary>Pure cap rule, testable without touching the storage.</summary>
        public static bool LeaderMayOpenDkgSession(int openSessionsForLeader) => openSessionsForLeader < MAX_DKG_SESSIONS_PER_LEADER;
        public static ConcurrentDictionary<string, SigningSession> SigningSessions { get; } = new();
        
        /// <summary>
        /// Clean up old sessions (older than 1 hour)
        /// </summary>
        public static void CleanupOldSessions()
        {
            var currentTime = VerifiedXCore.Utilities.TimeUtil.GetTime();
            var oneHourAgo = currentTime - 3600;
            
            // Cleanup DKG sessions
            foreach (var old in DKGSessions.Where(kvp => kvp.Value.StartTimestamp < oneHourAgo).ToList())
            {
                // Ended before it is out of the table: one gone from there that could still finish would keep a key under its UID beside a later
                // ceremony's, whose start did not find it. A finished one is only dropped.
                if (!AbortDkg(old.Value)) old.Value.EndRequests();
                DKGSessions.TryRemove(old);
            }
            
            // Cleanup signing sessions (a shorter life than a key ceremony's: see SIGNING_SESSION_SECONDS), and sooner
            // the ones whose Round 2 has not come (SIGNING_UNPROGRESSED_SECONDS): no share was given in them.
            var signingCutoff = currentTime - SIGNING_SESSION_SECONDS;
            var oldSigning = SigningSessions.Where(kvp => kvp.Value.StartTimestamp < signingCutoff || (!kvp.Value.NonceConsumed && !SigningHoldsAPlace(kvp.Value, currentTime)))
                .Select(kvp => kvp.Key).ToList();
            foreach (var key in oldSigning)
            {
                DropSigningSession(key);
            }
        }
    }
}
