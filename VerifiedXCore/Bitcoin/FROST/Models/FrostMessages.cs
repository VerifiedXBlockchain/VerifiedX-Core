using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST.Models
{
    #region DKG Messages

    /// <summary>
    /// DKG Start Request - Leader broadcasts to all validators
    /// </summary>
    public class FrostDKGStartRequest
    {
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SessionId { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SmartContractUID { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string LeaderAddress { get; set; }
        public long Timestamp { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string LeaderSignature { get; set; }
        [JsonBound(ListSize.KeyHolders, Bytes = FrostRequestBodyLimits.NameBytes)]
        public List<string> ParticipantAddresses { get; set; }
        public int RequiredThreshold { get; set; }
        /// <summary>A re-key's ceremony (plan 8.8): the vault the new key is for. Null for a vault's creation.</summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string? RekeyOf { get; set; }
        /// <summary>
        /// The leader's signature over the whole start (<see cref="FrostDkgLeaderAuth.StartMessage"/>). Given by a leader
        /// whose key is on the coordinating node (always for a re-key); the session's Round 2 set and share batch must
        /// then be signed by the leader too. A web wallet's pre-signed start has none.
        /// </summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string? BodySignature { get; set; }
        /// <summary>
        /// From Globals.CeremonyStartSignedHeight: the network the start is for (ConsensusMessageFormatter.NetworkName). The
        /// start's hash covers it, so a start signed for one network is never taken on another. Null on earlier starts.
        /// </summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string? Network { get; set; }
        /// <summary>
        /// A web wallet's ceremony (TM-K1): the single-use key the coordinating node made for it, which signs the whole start
        /// and its Round 2 set and share batches in the owner's place. The owner names it in <see cref="DelegationSignature"/>.
        /// </summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string? CoordinatorAddress { get; set; }
        /// <summary>The owner's (<see cref="LeaderAddress"/>) signature over <see cref="FrostDkgLeaderAuth.DelegationMessage"/>.</summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string? DelegationSignature { get; set; }
        /// <summary>
        /// From Globals.CeremonyLivenessHeight a web wallet's delegated start: the time its owner signed the session at
        /// (<see cref="LeaderSignature"/> is over it), while <see cref="Timestamp"/> is the attempt's own, set and signed by
        /// the coordinator. Before it the attempt took the owner's time, which a series of stalled attempts used up.
        /// </summary>
        public long? OwnerTimestamp { get; set; }
    }

    /// <summary>
    /// What a key ceremony's leader signs when its key is on the coordinating node (fourth review, round 4). The start's
    /// own signature covers only its session id and time, and the Round 2 set and the share batch were not bound to the
    /// leader at all: a participant could send other validators a start with other content, or a Round 2 set or shares
    /// of its choosing before the leader's arrived, have them dropped from the ceremony as failing, and never be blamed.
    /// With these, a leader-signed ceremony takes its content from its leader only.
    /// </summary>
    public static class FrostDkgLeaderAuth
    {
        /// <summary>The header carrying the leader's signature over a request's body.</summary>
        public const string ContentSignatureHeader = "X-Leader-Content-Signature";

        private static string Sha256Hex(string text) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

        /// <summary>The hash of everything a start says: its network and coordinator too, when it names them.</summary>
        public static string StartBodyHash(FrostDKGStartRequest r) =>
            Sha256Hex($"{r.SessionId}|{r.SmartContractUID}|{r.LeaderAddress}|{r.Timestamp}|{r.RequiredThreshold}|{r.RekeyOf}|"
                + string.Join(",", (r.ParticipantAddresses ?? new List<string>()).Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal))
                + (r.Network == null && r.CoordinatorAddress == null ? "" : $"|{r.Network}|{r.CoordinatorAddress}")
                + (r.OwnerTimestamp == null ? "" : $"|{r.OwnerTimestamp}"));

        /// <summary>When a start's leader signed its session: a delegated start names that time beside its own.</summary>
        public static long LeaderSignedTime(FrostDKGStartRequest r) => !string.IsNullOrEmpty(r.CoordinatorAddress) && r.OwnerTimestamp is { } at ? at : r.Timestamp;

        /// <summary>From this height every key ceremony's start is signed in full, names its network, and its round messages are signed (TM-K1).</summary>
        public static bool StartSignedActive(long height) => height >= Globals.CeremonyStartSignedHeight;

        /// <summary>
        /// The field of a validator's /health answer saying it takes a web wallet's start delegated to a coordinator key below
        /// the signed-start height (<see cref="StartSignature"/>). A validator on an earlier build refuses one: a web wallet's
        /// ceremony is delegated below the height only when every participant says it takes it.
        /// </summary>
        public const string DelegatedStartsField = "DelegatedStarts";

        /// <summary>
        /// What a vault's owner signs to let the coordinating node run its ceremony: the network, the vault and the single-use
        /// coordinator key that signs the starts and round messages in its place. Bound to the vault, so it opens no other.
        /// </summary>
        public static string DelegationMessage(string? network, string? smartContractUid, string? coordinatorAddress) =>
            $"DKG-DELEGATE|{network}|{smartContractUid}|{coordinatorAddress}";

        /// <summary>
        /// Why a start is refused at <paramref name="height"/> for its signature (TM-K1), or null, with the address its content
        /// is signed by. From the height: it names this network, a coordinator only with the owner's delegation, and is signed
        /// in full by its leader or that coordinator. Below it: a start signed in full by its leader, or by the coordinator a
        /// web wallet's owner delegated to (naming this network, as from the height), or (a creation only) none at all.
        /// </summary>
        /// <param name="verify">How a signature is checked (signer, message, signature); the plain check when null. The start
        /// route passes one counted with its sender's source (FrostSignatureChecks.CheckedOnce).</param>
        public static (string? Refusal, string ContentSigner, bool Signed) StartSignature(FrostDKGStartRequest r, string startBodyHash, long height,
            Func<string, string, string, bool>? verify = null)
        {
            verify ??= VerifiedXCore.Services.SignatureService.VerifySignature;
            var gate = StartSignedActive(height);
            var delegated = !string.IsNullOrEmpty(r.CoordinatorAddress);
            if ((gate || delegated) && !string.Equals(r.Network, VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, StringComparison.Ordinal))
                return ($"A key ceremony's start names its network ({VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName}).", r.LeaderAddress, false);
            if (delegated && (string.IsNullOrEmpty(r.DelegationSignature)
                || !verify(r.LeaderAddress, DelegationMessage(r.Network, r.SmartContractUID, r.CoordinatorAddress), r.DelegationSignature)))
                return ("A coordinator signs a ceremony's start only with the owner's delegation naming it, for this vault and network.", r.LeaderAddress, false);
            var signer = delegated ? r.CoordinatorAddress! : r.LeaderAddress;
            var signed = !string.IsNullOrEmpty(r.BodySignature)
                && verify(signer, StartMessage(startBodyHash), r.BodySignature);
            if ((gate || delegated) && !signed)
                return ("A key ceremony's start is signed in full by its leader or the coordinator its owner named.", signer, false);
            if (!signed && (!string.IsNullOrEmpty(r.BodySignature) || !string.IsNullOrEmpty(r.RekeyOf)))
                return ("A re-key's start is signed in full by its leader (and a signature given must be valid).", signer, false);
            return (null, signer, signed);
        }

        public static string StartMessage(string startBodyHash) => $"DKG-START|{startBodyHash}";

        /// <summary>The tag a leader's session ids begin with: the first 16 hex digits of a hash of its address.</summary>
        public static string LeaderTag(string? leaderAddress) => Sha256Hex("VFX-DKG-SESSION|" + (leaderAddress ?? "")).Substring(0, 16);

        /// <summary>
        /// A new session id for a ceremony this leader runs: its tag, a colon, a GUID. A session id was only a name: another
        /// validator could open one under the leader's id at a participant first, with its own signed start, and the
        /// leader's start was refused there, attempt after attempt (fourth review, round 7). A participant takes a tagged
        /// id only from the leader it names (<see cref="SessionIdRefusal"/>).
        /// </summary>
        public static string NewSessionId(string leaderAddress) => $"{LeaderTag(leaderAddress)}:{Guid.NewGuid()}";

        /// <summary>The tag of the coordinator key a web wallet's owner delegated to, in the session ids made for it.</summary>
        public static string CoordinatorTag(string? coordinatorAddress) => Sha256Hex("VFX-DKG-COORDINATOR|" + (coordinatorAddress ?? "")).Substring(0, 16);

        /// <summary>
        /// A new session id for a web wallet's ceremony its owner delegated to <paramref name="coordinatorAddress"/>: the
        /// owner's tag, a colon, the coordinator key's tag, a colon, a GUID. The owner's signature over the id ("{id}.{owner}.
        /// {time}") then binds the coordinator key too: a node the owner once delegated to, holding the owner's delegation
        /// for another vault UID, cannot open this id first under its own key (<see cref="SessionIdRefusal"/>). The id still
        /// begins with the owner's tag, as a validator on an earlier build reads it.
        /// </summary>
        public static string NewSessionId(string leaderAddress, string? coordinatorAddress) => string.IsNullOrEmpty(coordinatorAddress)
            ? NewSessionId(leaderAddress)
            : $"{LeaderTag(leaderAddress)}:{CoordinatorTag(coordinatorAddress)}:{Guid.NewGuid()}";

        /// <summary>The coordinator key's tag a session id carries after its leader's (<see cref="NewSessionId(string, string?)"/>), or null.</summary>
        public static string? CoordinatorTagOf(string? sessionId) =>
            IsTagged(sessionId) && sessionId!.Length > 34 && sessionId[33] == ':' && sessionId.Skip(17).Take(16).All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))
                ? sessionId.Substring(17, 16) : null;

        /// <summary>
        /// Everything a signing start says, as its leader signs it. The transaction's id and outpoints are not in it: the
        /// signer derives them from the unsigned transaction, which is.
        /// </summary>
        public static string SigningStartMessage(FrostSigningStartRequest r) =>
            "SIGN-START|" + Sha256Hex(string.Join("|", new[]
            {
                r.SessionId, r.SmartContractUID, r.CeremonyId, r.LeaderAddress, r.Timestamp.ToString(), r.MessageHash, r.WithdrawalRequestHash,
                r.InputIndex.ToString(), r.InputCount.ToString(), r.UnsignedTxHex, r.RequiredThreshold.ToString(),
                string.Join(",", r.AllInputSighashes ?? new List<string>()),
                string.Join(",", r.SignerAddresses ?? new List<string>()),
                string.Join(",", (r.Prevouts ?? new()).Select(p => $"{p.TxId}:{p.Vout}:{p.ValueSats}:{p.ScriptPubKeyHex}")),
            }.Select(x => x ?? "")));

        /// <summary>A watched vault's signing Round 2, as its leader signs it: the session and the nonce set it sends.</summary>
        public static string SigningRound2Message(string sessionId, string body) => $"SIGN-ROUND2|{sessionId}|{Sha256Hex(body ?? "")}";

        /// <summary>A watched vault's signing Round 2 sent as a manifest (FrostRound2Delivery), as its leader signs it.</summary>
        public static string SigningRound2ManifestMessage(string sessionId, string body) => $"{VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.SigningManifestTag}|{sessionId}|{Sha256Hex(body ?? "")}";

        /// <summary>A watched vault's signing abort, as its leader signs it.</summary>
        public static string SigningAbortMessage(string sessionId) => $"SIGN-ABORT|{sessionId}";

        /// <summary>The header a leader's own signature over a round message travels in.</summary>
        public const string SigningContentHeader = "X-Frost-Content-Signature";

        /// <summary>Whether a session id has a leader's tag (16 hex digits and a colon): only key ceremonies' ids do.</summary>
        public static bool IsTagged(string? sessionId) =>
            sessionId != null && sessionId.Length > 17 && sessionId[16] == ':' && sessionId.Take(16).All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        /// <summary>The session id under which an earlier build's key recovery signature reads as a start's leader signature.</summary>
        public const string LegacyRecoverySessionId = "frost-recovery";

        /// <summary>The start of the session ids under which a key ceremony abort's signature reads as a start's leader signature.</summary>
        public const string AbortSessionIdPrefix = "ABORT.";

        /// <summary>
        /// Whether no ceremony runs under this id, neither for a key nor to sign: a start's leader message is "{id}.{leader}.{timestamp}", and
        /// so reads another signature of the leader under it. An earlier build's key recovery request was signed over
        /// "frost-recovery.{address}.{timestamp}", and what gives a key ceremony up is signed over "ABORT.{sessionId}.{leader}.{timestamp}".
        /// </summary>
        public static bool IsReserved(string? sessionId) => string.Equals(sessionId, LegacyRecoverySessionId, StringComparison.Ordinal)
            || sessionId?.StartsWith(AbortSessionIdPrefix, StringComparison.Ordinal) == true;

        /// <summary>
        /// Why a start's session id is refused: a tagged id names another leader, or comes without the leader's signature
        /// over the whole start (every tagged id is made on the leader's own node, which always signs: an unsigned copy
        /// under it, carried to a finished ceremony before the leader's start arrived, held the id; fourth review,
        /// round 8), or a re-key's id is not tagged with its leader. Untagged ids (a web wallet's pre-signed creations,
        /// older coordinators) are taken for creations, except reserved ones (<see cref="IsReserved"/>).
        /// </summary>
        public static string? SessionIdRefusal(string? sessionId, string? leaderAddress, bool rekey, bool bodySigned, string? coordinatorAddress = null)
        {
            var id = sessionId ?? "";
            if (IsReserved(id))
                return "This session id is reserved.";
            var tagged = IsTagged(id);
            if (tagged && !string.Equals(id.Substring(0, 16), LeaderTag(leaderAddress), StringComparison.Ordinal))
                return "This session id belongs to another leader.";
            if (tagged && !bodySigned)
                return "A leader-tagged session is started only with its leader's signature over the whole start.";
            // An id made for a delegated coordinator key is started only by that key: another key the owner once delegated to
            // cannot open it first.
            if (CoordinatorTagOf(id) is { } coordinatorTag && !string.Equals(coordinatorTag, CoordinatorTag(coordinatorAddress), StringComparison.Ordinal))
                return "This session id belongs to another coordinator.";
            if (rekey && !tagged)
                return "A re-key's session id is tagged with its leader.";
            return null;
        }

        /// <summary>What the leader signs for a request body of one step ("ROUND2", "SHARES") of a session.</summary>
        public static string ContentMessage(string step, string sessionId, string body) => $"DKG-{step}|{sessionId}|{Sha256Hex(body ?? "")}";
    }

    /// <summary>A key ceremony's leader gives up a failed attempt, or says that the creation has its key (<c>POST /frost/dkg/abort</c>).</summary>
    public class FrostDKGAbortRequest
    {
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SessionId { get; set; } = "";
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string LeaderAddress { get; set; } = "";
        public long Timestamp { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string LeaderSignature { get; set; } = "";
        /// <summary>The creation has its key, and no other attempt follows (<see cref="FrostSessionStorage.GiveBackDkgPlace"/>).</summary>
        public bool Finished { get; set; }
        /// <summary>
        /// Of a start that a web wallet's owner delegated: the owner's signature over its session id (<see cref="FrostDKGStartRequest.LeaderSignature"/>).
        /// A validator that knows nothing of the start sees by it that the owner made that id, which names the coordinator that signs this.
        /// </summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string? OwnerSignature { get; set; }
        /// <summary>The time in <see cref="OwnerSignature"/>.</summary>
        public long? OwnerTimestamp { get; set; }
        /// <summary>Of a re-key's start: its vault (<see cref="FrostDKGStartRequest.RekeyOf"/>), for a validator that knows nothing of the start (<see cref="FrostSessionStorage.MayGiveUpUnknownDkgStart"/>).</summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string? RekeyOf { get; set; }

        /// <summary>
        /// What the leader signs: distinct from a start's "{sessionId}.{leader}.{timestamp}", so a start's signature does not abort, and for
        /// each of the two things it says. That the creation has its key is said to one validator, <paramref name="finishedAt"/>: passed on to
        /// another, it could free a place there that a second creation of the same leader still needs. Ending with an address, it is no
        /// start's message either.
        /// </summary>
        public static string Message(string sessionId, string leaderAddress, long timestamp, string? finishedAt = null) => finishedAt == null
            ? $"{FrostDkgLeaderAuth.AbortSessionIdPrefix}{sessionId}.{leaderAddress}.{timestamp}"
            : $"FINISHED.{sessionId}.{leaderAddress}.{timestamp}.{finishedAt}";
    }

    /// <summary>
    /// DKG Round 1 - Commitment Phase
    /// Each validator sends their polynomial commitments
    /// </summary>
    public class FrostDKGRound1Message
    {
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SessionId { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string ValidatorAddress { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SmallBodyBytes)]
        public string CommitmentData { get; set; }  // Base64 encoded commitment
        public long Timestamp { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string ValidatorSignature { get; set; }
    }

    /// <summary>
    /// DKG Round 2 - Share Distribution
    /// Validators send encrypted shares to each other (point-to-point)
    /// </summary>
    public class FrostDKGShareMessage
    {
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SessionId { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string FromValidatorAddress { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string ToValidatorAddress { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SmallBodyBytes)]
        public string EncryptedShare { get; set; }  // Encrypted with recipient's public key
        public long Timestamp { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string ValidatorSignature { get; set; }
    }

    /// <summary>
    /// DKG Round 3 - Verification Phase
    /// Validators report whether they successfully verified all shares
    /// </summary>
    public class FrostDKGRound3Message
    {
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SessionId { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string ValidatorAddress { get; set; }
        public bool Verified { get; set; }  // true if all shares verified successfully
        public long Timestamp { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string ValidatorSignature { get; set; }
    }

    /// <summary>
    /// DKG Result - Final output from successful DKG ceremony
    /// </summary>
    public class FrostDKGResult
    {
        public string SessionId { get; set; }
        public string SmartContractUID { get; set; }
        public string GroupPublicKey { get; set; }  // Aggregated FROST group public key
        public string TaprootAddress { get; set; }  // bc1p... Taproot address
        public string DKGProof { get; set; }  // Base64 encoded DKG completion proof
        public long CompletionTimestamp { get; set; }
        public List<string> ParticipantAddresses { get; set; }
        public int Threshold { get; set; }
    }

    #endregion

    #region Signing Messages

    /// <summary>
    /// Signing Start Request - Leader broadcasts to all validators
    /// </summary>
    public class FrostSigningStartRequest
    {
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SessionId { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string MessageHash { get; set; }  // Bitcoin transaction sighash (BIP 341)
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SmartContractUID { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string? CeremonyId { get; set; }  // MPC ceremony ID — key packages are stored under this ID
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string LeaderAddress { get; set; }
        public long Timestamp { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string LeaderSignature { get; set; }
        /// <summary>The leader's signature over the whole start (<see cref="FrostDkgLeaderAuth.SigningStartMessage"/>); required for a vault the chain watches (round 17).</summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string? ContentSignature { get; set; }
        [JsonBound(ListSize.KeyHolders, Bytes = FrostRequestBodyLimits.NameBytes)]
        public List<string> SignerAddresses { get; set; }
        public int RequiredThreshold { get; set; }
        /// <summary>
        /// FIND-028: VFX withdrawal request TX hash. When set, validators enforce one-time signing
        /// per withdrawal to prevent double-spend attacks. Null for non-withdrawal signings (e.g. bridge exits).
        /// </summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.ReferenceBytes)]
        public string? WithdrawalRequestHash { get; set; }

        /// <summary>
        /// Which transaction input this ceremony signs (multi-input withdrawals run one ceremony per
        /// input). Old coordinators omit this — defaults to 0 (legacy single-input behavior).
        /// </summary>
        public int InputIndex { get; set; }

        /// <summary>Total input count of the transaction being signed. 0/absent = legacy (treated as 1).</summary>
        public int InputCount { get; set; }

        /// <summary>
        /// Ordered BIP341 sighash per input for the WHOLE transaction. Validators pin this set on the
        /// first sign/start for a withdrawal; later inputs must match it, so a fake "input k" carrying
        /// a different transaction's sighash is refused.
        /// </summary>
        [JsonBound(ListSize.TransactionInputs, Bytes = FrostRequestBodyLimits.NameBytes)]
        public List<string>? AllInputSighashes { get; set; }

        /// <summary>
        /// "txid:vout" of every input the transaction spends. Drives the validator-side per-contract
        /// conflict rule: while a signed withdrawal tx is outstanding for a contract, a DIFFERENT
        /// withdrawal's tx must spend at least one of its inputs (so at most one can confirm).
        /// </summary>
        [JsonBound(ListSize.TransactionInputs, Bytes = FrostRequestBodyLimits.NameBytes)]
        public List<string>? TxInputOutpoints { get; set; }

        /// <summary>
        /// Txid of the unsigned transaction. For Taproot key-path spends the txid does not change
        /// when the witness is added, so this is also the final broadcast txid — validators use it to
        /// detect on-chain confirmation and release the contract-level pin.
        /// </summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string? BtcTxId { get; set; }

        /// <summary>
        /// Full unsigned transaction (hex). REQUIRED: validators rebuild every input's BIP341 sighash
        /// from this plus <see cref="Prevouts"/> and refuse to sign a MessageHash they cannot reproduce,
        /// or a transaction whose inputs/outputs are not an authorized spend of the contract vault.
        /// </summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.SigningBodyBytes)]
        public string? UnsignedTxHex { get; set; }

        /// <summary>Prevout (value + scriptPubKey) of every input, in input order. REQUIRED.</summary>
        [JsonBound(ListSize.TransactionInputs)]
        public List<VerifiedXCore.Bitcoin.Models.PinnedWithdrawalCoin>? Prevouts { get; set; }

        /// <summary>
        /// Inputs of this transaction the leader already holds signed (FrostKeptSignatures). Not covered by the start's
        /// signature and not needed to be: a holder keeps one only after checking it signs that input of the transaction
        /// it has just authorized. Older holders ignore it.
        /// </summary>
        [JsonBound(ListSize.TransactionInputs)]
        public List<KeptInputSignature>? KeptSignatures { get; set; }
    }

    /// <summary>A finished signature of one input of a transaction being signed.</summary>
    public class KeptInputSignature
    {
        public int InputIndex { get; set; }
        /// <summary>The 64-byte Schnorr signature, hex.</summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string Signature { get; set; } = "";
    }

    /// <summary>
    /// Signing Abort Request — coordinator tells validators a ceremony died so they can drop the
    /// session and (if no share was generated) mark the tracker Failed for a fast retry.
    /// Authenticated by REPLAYING the session's original start signature over
    /// "{SessionId}.{LeaderAddress}.{Timestamp}" — works for the web-wallet flow where no fresh
    /// signature can be minted.
    /// </summary>
    public class FrostSigningAbortRequest
    {
        /// <summary>The leader's signature over <see cref="FrostDkgLeaderAuth.SigningAbortMessage"/> (a watched vault's session; round 18).</summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string? ContentSignature { get; set; }
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string SessionId { get; set; } = "";
        [JsonBound(Bytes = FrostRequestBodyLimits.NameBytes)]
        public string LeaderAddress { get; set; } = "";
        /// <summary>The timestamp from the ORIGINAL start message.</summary>
        public long Timestamp { get; set; }
        /// <summary>The ORIGINAL start signature (replayed).</summary>
        [JsonBound(Bytes = FrostRequestBodyLimits.SignatureBytes)]
        public string LeaderSignature { get; set; } = "";
    }

    /// <summary>
    /// Per-transaction context threaded from the transaction builder through the signing
    /// coordinator into each input's sign/start request.
    /// </summary>
    public class FrostSigningTxContext
    {
        public int InputCount { get; set; }
        public List<string> AllInputSighashes { get; set; } = new();
        public List<string> TxInputOutpoints { get; set; } = new();
        public string BtcTxId { get; set; } = "";
        /// <summary>Unsigned transaction hex — validators rebuild sighashes from it.</summary>
        public string UnsignedTxHex { get; set; } = "";
        /// <summary>Prevouts in input order — validators rebuild sighashes from them.</summary>
        public List<VerifiedXCore.Bitcoin.Models.PinnedWithdrawalCoin> Prevouts { get; set; } = new();
        /// <summary>The key's group public key, as this node keeps its signatures under it (FrostSignatureStore).</summary>
        public string? GroupKey { get; set; }
    }

    /// <summary>
    /// Signing Round 1 - Nonce Commitment Phase
    /// Each signer sends their nonce commitment
    /// </summary>
    public class FrostSigningRound1Message
    {
        public string SessionId { get; set; }
        public string ValidatorAddress { get; set; }
        public string NonceCommitment { get; set; }  // Base64 encoded nonce commitment
        public long Timestamp { get; set; }
        public string ValidatorSignature { get; set; }
    }

    /// <summary>
    /// Signing Round 2 - Signature Share Generation
    /// Each signer sends their partial Schnorr signature
    /// </summary>
    public class FrostSigningRound2Message
    {
        public string SessionId { get; set; }
        public string ValidatorAddress { get; set; }
        public string SignatureShare { get; set; }  // Base64 encoded partial signature
        public long Timestamp { get; set; }
        public string ValidatorSignature { get; set; }
    }

    /// <summary>
    /// Signing Result - Final aggregated Schnorr signature
    /// </summary>
    public class FrostSigningResult
    {
        public string SessionId { get; set; }
        public string MessageHash { get; set; }
        public string SchnorrSignature { get; set; }  // Final aggregated Schnorr signature (64 bytes hex)
        public bool SignatureValid { get; set; }
        public long CompletionTimestamp { get; set; }
        public List<string> SignerAddresses { get; set; }
        public int Threshold { get; set; }
    }

    /// <summary>
    /// Pre-signed leader authentication for web wallet / external signer flows.
    /// When provided to FROST ceremony methods, the pre-signed signatures are used
    /// instead of calling AddressSignature() which requires a local private key.
    /// </summary>
    public class PreSignedLeaderAuth
    {
        /// <summary>
        /// The session ID the web wallet signed over. When set, CoordinateDKGCeremony /
        /// CoordinateSigningCeremony reuse this instead of generating a new Guid,
        /// ensuring the leader message matches the pre-signed signature.
        /// </summary>
        public string? SessionId { get; set; }

        /// <summary>
        /// Pre-signed signature for the DKG/signing start broadcast.
        /// Message format: "{sessionId}.{leaderAddress}.{timestamp}"
        /// </summary>
        public string StartSignature { get; set; } = "";

        /// <summary>
        /// Timestamp used when generating the start signature.
        /// Must match the timestamp embedded in StartSignature.
        /// </summary>
        public long StartTimestamp { get; set; }

        /// <summary>
        /// Pre-signed signature for DKG share distribution (Round 2).
        /// Only needed for DKG ceremonies. Message format: "{sessionId}.{leaderAddress}.{timestamp}"
        /// </summary>
        public string? ShareDistributionSignature { get; set; }

        /// <summary>
        /// TM-K1, from Globals.CeremonyStartSignedHeight: the owner's signature over FrostDkgLeaderAuth.DelegationMessage naming
        /// <see cref="Coordinator"/>, which then signs the starts and round messages in the owner's place.
        /// </summary>
        public string? DelegationSignature { get; set; }

        /// <summary>TM-K1: the vault UID this attempt runs under (a rerun's, as Prepare gave it); null: the coordinator's choice.</summary>
        public string? ContractUid { get; set; }

        /// <summary>The single-use coordinator key the owner delegated to; never sent anywhere.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKey? Coordinator { get; set; }

        /// <summary>
        /// Timestamp used when generating the share distribution signature.
        /// Only needed for DKG ceremonies.
        /// </summary>
        public long? ShareDistributionTimestamp { get; set; }

        /// <summary>
        /// Per-input pre-signed start auths for MULTI-INPUT withdrawals. Each transaction input runs
        /// its own FROST ceremony with its own session id (input 0 = the base SessionId, input k =
        /// "{base}:i{k}"), and validators verify each start against "{sessionId}.{leader}.{timestamp}"
        /// — so the web wallet must sign one start message per input at Prepare time. Null/empty for
        /// single-input withdrawals (fully backward compatible: input 0 uses the top-level fields).
        /// </summary>
        public List<PreSignedInputAuth>? InputAuths { get; set; }

        /// <summary>
        /// Resolves the auth to use for a given input index: input 0 (or anything without a
        /// per-input entry list) uses the top-level session/signature; higher inputs require a
        /// matching InputAuths entry and return null when it is missing — callers must treat a null
        /// as "the prepared auth does not cover this input" and fail with a re-Prepare instruction
        /// rather than reusing input 0's session (which validators reject as a session collision).
        /// </summary>
        public PreSignedLeaderAuth? ForInput(int inputIndex)
        {
            if (inputIndex == 0)
                return this;

            var entry = InputAuths?.FirstOrDefault(a => a.InputIndex == inputIndex);
            if (entry == null)
                return null;

            return new PreSignedLeaderAuth
            {
                SessionId = entry.SessionId,
                StartSignature = entry.Signature,
                StartTimestamp = entry.Timestamp,
                ShareDistributionSignature = ShareDistributionSignature,
                ShareDistributionTimestamp = ShareDistributionTimestamp
            };
        }
    }

    /// <summary>
    /// One input's pre-signed ceremony-start auth (multi-input withdrawals).
    /// </summary>
    public class PreSignedInputAuth
    {
        public int InputIndex { get; set; }
        public string SessionId { get; set; } = "";
        /// <summary>Signature over "{SessionId}.{leaderAddress}.{Timestamp}".</summary>
        public string Signature { get; set; } = "";
        public long Timestamp { get; set; }
    }

    #endregion

    #region Session Management

    /// <summary>
    /// FROST Session - Tracks ongoing ceremony state
    /// </summary>
    public class FrostSession
    {
        public string SessionId { get; set; }
        public FrostCeremonyType CeremonyType { get; set; }
        public FrostSessionStatus Status { get; set; }
        public string LeaderAddress { get; set; }
        public List<string> ParticipantAddresses { get; set; }
        public int RequiredThreshold { get; set; }
        public long StartTimestamp { get; set; }
        public long? CompletionTimestamp { get; set; }
        
        // DKG-specific
        public string? SmartContractUID { get; set; }
        public string? GroupPublicKey { get; set; }
        public string? TaprootAddress { get; set; }
        public string? DKGProof { get; set; }
        
        // Signing-specific
        public string? MessageHash { get; set; }
        public string? SchnorrSignature { get; set; }
        
        // Round data storage
        public Dictionary<string, string> Round1Data { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> Round2Data { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> Round3Data { get; set; } = new Dictionary<string, string>();
    }

    public enum FrostCeremonyType
    {
        DKG,
        Signing
    }

    public enum FrostSessionStatus
    {
        Initializing,
        Round1InProgress,
        Round2InProgress,
        Round3InProgress,
        Completed,
        Failed,
        Timeout
    }

    #endregion
}
