using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// NEW-26: validator attestations binding a vBTC V2 contract's deposit address to a real FROST DKG.
    ///
    /// Consensus accepted any DepositAddress, FrostGroupPublicKey and DKGProof a contract creator wrote into the contract
    /// body (the proof was unsigned JSON). A creator could therefore name a Bitcoin address it controls alone: deposits
    /// to it mint vBTC that others hold, while the creator can move the BTC without any validator. From the activation
    /// height (Globals.VbtcV2DkgAttestationHeight) a TokenizationV2 contract must carry:
    ///  - a DepositAddress that is the Taproot address of its FrostGroupPublicKey (raw x-only key, as the FROST signer
    ///    uses), and
    ///  - a DKGProof (DKG_ATTESTED_V2) in which EVERY participant of the key ceremony signed the contract UID, group key,
    ///    address, owner (the ceremony leader), signing threshold and the sorted participant list. A validator signs only
    ///    for a ceremony it took part in and whose key package it stored.
    /// Consensus then requires every participant to be an active validator of the contract's class holding the validator
    /// balance in committed state; a public ceremony to include at least 90% of those eligible validators (near-full
    /// participation, owner decision Sep 25 2026 - so neither a creator's unfunded registrations nor a funded minority can
    /// form the group and hold the key alone); an S3C ceremony its whole creator-chosen pool; a threshold of at least a
    /// majority of the participants; and the owner to be the transaction sender (attestations cannot be reused by another
    /// creator).
    /// </summary>
    public static class FrostDkgAttestation
    {
        public const string ProofType = "DKG_ATTESTED_V2";
        public const int MaxParticipants = 512;

        /// <summary>Only the name in a diagnostic is shortened. The checks use the original participant.</summary>
        internal static string ParticipantForMessage(string name) => VerifiedXCore.Models.TokenAccount.Cut(name, 64);
        /// <summary>A public ceremony must include at least this share of the eligible validators.</summary>
        public const double PublicParticipationShare = 0.90;
        /// <summary>FROST minimum: a threshold key needs at least three participants.</summary>
        public const int MinParticipants = 3;

        /// <summary>
        /// A vault's new key (a re-key, plan 8.8) is made at this share of its holders, whoever leads the ceremony and
        /// whatever the old key used: chosen by the leader, a key every holder had to sign with could be withheld by
        /// any one of them, and would fall due again at once.
        /// </summary>
        public const int RekeyThresholdPercent = 67;

        /// <summary>
        /// The share of eligible validators a re-key's ceremony must include. Lower than a creation's: a re-key is
        /// needed exactly when validators are leaving, and one that cannot be made in time loses the vault's Bitcoin.
        /// Still two thirds of every eligible stake, each attesting.
        /// </summary>
        public const double RekeyParticipationShare = 0.67;

        /// <summary>
        /// From <see cref="Globals.VaultKeyPairHeight"/>: the share of the eligible validators a public vault's key ceremony
        /// includes, at creation and at re-key, and the share of its holders the key signs with. At 67% a group under a third
        /// of the holders could freeze a re-keyed key by withholding its shares, and the key has no other path to its coins;
        /// at 55% the holders left when a third are dishonest or offline still sign.
        /// </summary>
        public const int PairParticipationPercent = 90;
        public const int PairThresholdPercent = 55;

        /// <summary>Whether a public vault's key judged at <paramref name="height"/> is held to the 90/55 pair.</summary>
        public static bool PairActive(long height) => height >= Globals.VaultKeyPairHeight;

        /// <summary>
        /// How many of a public key's <paramref name="participants"/> sign together under the pair: 55% of them rounded up,
        /// counted in integers (the floating-point <see cref="ThresholdFor"/> gives 56 of 100), and never fewer than a majority.
        /// </summary>
        public static int PairThreshold(int participants) =>
            Math.Max(Required(participants), (participants * PairThresholdPercent + 99) / 100);

        /// <summary>Participants a public ceremony needs under the pair: 90% of the eligible validators rounded up, in integers, and at least three.</summary>
        public static int PairParticipants(int eligible) => Math.Max(MinParticipants, (eligible * PairParticipationPercent + 99) / 100);

        /// <summary>The count a public vault's key must sign with to back vBTC.b at <paramref name="height"/>: the pair's from its height, the re-key count before.</summary>
        public static int FloorThreshold(int holders, long height) => PairActive(height) ? PairThreshold(holders) : RekeyThreshold(holders);

        /// <summary>The percentage a re-key's ceremony is asked for when its key would enter the block at <paramref name="nextHeight"/>.</summary>
        public static int RekeyThresholdPercentAt(long nextHeight) => PairActive(nextHeight) ? PairThresholdPercent : RekeyThresholdPercent;

        public class Attestation
        {
            public string ValidatorAddress { get; set; } = "";
            public string Signature { get; set; } = "";
        }

        public class Proof
        {
            public string ProofType { get; set; } = "";
            public string ContractUID { get; set; } = "";
            public string GroupPublicKey { get; set; } = "";
            public string TaprootAddress { get; set; } = "";
            public string Owner { get; set; } = "";
            public int Threshold { get; set; }
            public List<string> Participants { get; set; } = new();
            public List<Attestation> Attestations { get; set; } = new();
            /// <summary>
            /// SHA-256 of the public key package every participant finished with (the group key and every holder's
            /// verifying share, derived from all the commitments it was given), lowercase hex. Every attestation signs it,
            /// so a proof stands only if all participants were given the same commitments (see <see cref="KeyPackageHash"/>).
            /// </summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public string? PublicKeyPackageHash { get; set; }

            /// <summary>
            /// Each participant's Round 1 constant term and its proof of knowledge, by address (a creation's proof). The
            /// terms sum to the group key, and each proof shows its dealer knows its term's secret: together, that the
            /// participants hold the key (<see cref="KeyPossessionRefusal"/>).
            /// </summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public Dictionary<string, Round1Proof>? Round1Proofs { get; set; }
        }

        /// <summary>
        /// A dealer's Round 1 constant term (33-byte compressed point, hex) and its BIP340 signature, made with the term's
        /// secret, over <see cref="PossessionMessage"/> of this vault.
        /// </summary>
        public class Round1Proof
        {
            public string ConstantTerm { get; set; } = "";
            public string PossessionSignature { get; set; } = "";
        }

        // ── Possession of the key ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// What each dealer signs with its constant term's secret: this vault (UID), its owner and its group key. Bound to
        /// the vault, so a signature made for one creation proves nothing for another (round 12: FROST's own proofs of
        /// knowledge name only a participant's position, and anyone could copy a pending creation's into theirs).
        /// </summary>
        public static byte[] PossessionMessage(string contractUid, string owner, string groupPublicKey) =>
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"VFX-VAULT-KEY-POSSESSION|{contractUid}|{owner}|{groupPublicKey}"));

        /// <summary>
        /// A participant's possession proof from its own Round 1 secret (the native library's secret package: its first
        /// coefficient is the constant term's secret): the term and a BIP340 signature over this vault's possession
        /// message. Null when the package does not read.
        /// </summary>
        public static Round1Proof? SignPossession(string? round1SecretPackage, string contractUid, string owner, string groupPublicKey)
        {
            try
            {
                if (string.IsNullOrEmpty(round1SecretPackage)) return null;
                var json = Newtonsoft.Json.Linq.JObject.Parse(round1SecretPackage);
                var secret = Convert.FromHexString((string)json["coefficients"]![0]!);
                if (!NBitcoin.Secp256k1.ECPrivKey.TryCreate(secret, out var key) || key == null) return null;
                var term = key.CreatePubKey().ToBytes(true);
                var signature = key.SignBIP340(PossessionMessage(contractUid, owner, groupPublicKey));
                return new Round1Proof { ConstantTerm = Convert.ToHexString(term).ToLowerInvariant(), PossessionSignature = Convert.ToHexString(signature.ToBytes()).ToLowerInvariant() };
            }
            catch { return null; }
        }

        /// <summary>
        /// Why a creation's proof does not show that its participants hold the key it names, for this vault; null when it
        /// does. Every participant gives its Round 1 constant term with a BIP340 signature made with the term's secret over
        /// this vault's possession message, and the terms sum to the group key. An S3C vault needs only a few of its own
        /// validators' attestations, and the deposit address is the group key itself: three self-declared S3C validators
        /// could name any Taproot address (a pending vault's, a re-key's, anyone's) and have its Bitcoin credited to their
        /// vault (fourth review, round 11), and FROST's own proofs of knowledge, bound only to a participant's position,
        /// could be copied from a pending creation (round 12). Nobody can sign for this vault with a key they do not hold.
        /// </summary>
        public static string? KeyPossessionRefusal(Proof proof, IReadOnlyList<string> canonicalParticipants, string groupKeyHex, string contractUid, string owner)
        {
            if (proof.Round1Proofs == null || proof.Round1Proofs.Count != canonicalParticipants.Count)
                return "The key ceremony proof carries no proof that its participants hold the key (each participant's Round 1 constant term, signed for this vault).";
            var message = PossessionMessage(contractUid, owner, groupKeyHex);
            var terms = new List<NBitcoin.Secp256k1.ECPubKey>();
            foreach (var participant in canonicalParticipants)
            {
                if (!proof.Round1Proofs.TryGetValue(participant, out var round1) || round1 == null || !PossessionSignatureHolds(round1, message, out var term))
                    return $"The key ceremony proof has no valid possession signature from participant {ParticipantForMessage(participant)}.";
                terms.Add(term!);
            }
            if (!NBitcoin.Secp256k1.ECPubKey.TryCombine(NBitcoin.Secp256k1.Context.Instance, terms, out var sum) || sum == null)
                return "The participants' constant terms do not sum to a key.";
            var groupKey = Convert.FromHexString(groupKeyHex);
            var groupX = groupKey.Length == 33 ? groupKey.AsSpan(1).ToArray() : groupKey;
            // The library's group key is the sum taken as a Taproot internal key and tweaked (BIP341, no script tree);
            // knowing the sum's secret is knowing the tweaked key's, whose tweak is public. Either form is accepted.
            var internalX = sum.ToBytes(true).AsSpan(1).ToArray();
            var tweakedX = new TaprootInternalPubKey(internalX).GetTaprootFullPubKey().ToBytes();
            return internalX.AsSpan().SequenceEqual(groupX) || tweakedX.AsSpan().SequenceEqual(groupX)
                ? null : "The participants' constant terms do not sum to the vault's group key: they do not hold it.";
        }

        /// <summary>
        /// Whether one participant's possession proof stands for this vault: its constant term is a point and its signature
        /// is the term's over this vault's possession message (the per-participant part of <see cref="KeyPossessionRefusal"/>).
        /// </summary>
        public static bool PossessionProofHolds(Round1Proof? round1, string contractUid, string owner, string groupPublicKey) =>
            round1 != null && PossessionSignatureHolds(round1, PossessionMessage(contractUid, owner, groupPublicKey), out _);

        /// <summary>
        /// Whether a creation judged in the next block must show that its participants hold its key: an S3C vault's, from
        /// the rules' height (as <see cref="CeremonyResultError"/> and block validation ask it).
        /// </summary>
        public static bool PossessionRequiredAtTip(bool isS3C, string? rekeyOf) =>
            PossessionRequired(isS3C, rekeyOf, (Globals.LastBlock?.Height ?? -1) + 1);

        /// <summary>
        /// Whether a key ceremony judged at <paramref name="height"/> must show that its participants hold its key: an S3C
        /// vault's creation from the rules' height, and from the S3C move height an S3C vault's move too (its few new holders
        /// could otherwise name any Taproot address as theirs, as a creation's could). A public re-key needs none.
        /// </summary>
        public static bool PossessionRequired(bool isS3C, string? rekeyOf, long height) =>
            isS3C && (string.IsNullOrEmpty(rekeyOf) ? height >= Globals.PathAuditRulesHeight : VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MoveActive(height));

        private static bool PossessionSignatureHolds(Round1Proof round1, byte[] message, out NBitcoin.Secp256k1.ECPubKey? term)
        {
            term = null;
            try
            {
                var termBytes = Convert.FromHexString(round1.ConstantTerm ?? "");
                var signatureBytes = Convert.FromHexString(round1.PossessionSignature ?? "");
                if (termBytes.Length != 33 || signatureBytes.Length != 64) return false;
                if (!NBitcoin.Secp256k1.ECPubKey.TryCreate(termBytes, NBitcoin.Secp256k1.Context.Instance, out _, out var point) || point == null) return false;
                if (!NBitcoin.Secp256k1.SecpSchnorrSignature.TryCreate(signatureBytes, out var signature) || signature == null) return false;
                if (!point.ToXOnlyPubKey().SigVerifyBIP340(signature, message)) return false;
                term = point;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// The hash a participant signs of the public key package it finished a ceremony with. The ceremony's leader relays
        /// every Round 1 commitment and nobody compared what they were given: a leader could give some participants other
        /// commitments (and matching shares) than the rest, every check passed, every participant derived and attested the
        /// same group key, and no group of holders could ever sign with it; through a re-key, one validator froze a
        /// vault's Bitcoin for good (fourth review, round 3). Each holder's verifying share is derived from every
        /// commitment it saw, so participants given different commitments finish with different packages.
        /// </summary>
        public static string? KeyPackageHash(string? publicKeyPackage) =>
            string.IsNullOrEmpty(publicKeyPackage) ? null
                : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(publicKeyPackage))).ToLowerInvariant();

        private static bool IsKeyPackageHash(string? hash) =>
            hash != null && hash.Length == 64 && hash.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        /// <summary>Participants in the one canonical order every signer and verifier uses.</summary>
        public static List<string> Canonical(IEnumerable<string>? participants) =>
            (participants ?? Enumerable.Empty<string>()).Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();

        /// <summary>The message every participant signs.</summary>
        /// <param name="rekeyOf">
        /// For a re-key's ceremony, the vault it makes a new key for. Part of what each participant signs, so a
        /// creation's proof is never a re-key's and a re-key's names its vault.
        /// </param>
        /// <param name="keyPackageHash">The <see cref="KeyPackageHash"/> of the package this participant finished with.</param>
        public static string Message(string contractUid, string groupPublicKey, string taprootAddress, string owner, int threshold, IEnumerable<string> participants, string? rekeyOf = null, string? keyPackageHash = null) =>
            $"VFX_DKG_ATTEST_V2|{contractUid}|{groupPublicKey}|{taprootAddress}|{owner}|{threshold}|{string.Join(",", Canonical(participants))}"
            + (string.IsNullOrEmpty(rekeyOf) ? "" : $"|REKEY|{rekeyOf}")
            + (string.IsNullOrEmpty(keyPackageHash) ? "" : $"|PKP|{keyPackageHash}");

        /// <summary>The FROST signing threshold the validators use for n participants at a threshold percentage.</summary>
        public static int ThresholdFor(int participants, int thresholdPercent) => (int)Math.Ceiling(participants * (thresholdPercent / 100.0));

        /// <summary>
        /// How many of a new key's <paramref name="participants"/> sign together after a re-key: 67%, but never every one of
        /// them (and never fewer than a majority). At three participants 67% is all three: such a key has no holder to
        /// spare, is due for replacement at once, and was re-keyed and swept again and again (fourth review).
        /// </summary>
        public static int RekeyThreshold(int participants) =>
            Math.Max(Required(participants), Math.Min(ThresholdFor(participants, RekeyThresholdPercent), participants - 1));

        /// <summary>
        /// A ceremony's signing threshold: a re-key's by <see cref="RekeyThreshold"/>, and so a creation asked at the re-key
        /// percentage (the count a public vault's key must have from <see cref="Globals.BridgeVaultKeyFloorHeight"/>);
        /// any other creation by its percentage. The two differ only at three participants, where 67% is all three, which
        /// a public key may not need.
        /// </summary>
        public static int CeremonyThreshold(int participants, int thresholdPercent, string? rekeyOf) =>
            thresholdPercent == PairThresholdPercent ? PairThreshold(participants)
            : string.IsNullOrEmpty(rekeyOf) && thresholdPercent != RekeyThresholdPercent ? ThresholdFor(participants, thresholdPercent) : RekeyThreshold(participants);

        /// <summary>Whether a block at <paramref name="height"/> holds bridge-eligible vault keys to the re-key count (<see cref="Globals.BridgeVaultKeyFloorHeight"/>).</summary>
        public static bool KeyFloorActive(long height) => height >= Globals.BridgeVaultKeyFloorHeight;

        /// <summary>
        /// The share of the eligible validators a re-key of a public vault must include at <paramref name="height"/>: a
        /// creation's 90% once the key floor is active, so a key moved by re-key is not weaker than one made new (at 67% of
        /// 100 validators a re-keyed key signed with 45, a new one with 61); 67% before.
        /// </summary>
        public static double RekeyParticipation(long height, long dueSince = 0) =>
            RekeyStepsDown(height, dueSince) ? SteppedRekeyParticipationPercent / 100.0
            : KeyFloorActive(height) || PairActive(height) ? PublicParticipationShare : RekeyParticipationShare;

        /// <summary>The share of the eligible validators a re-key needs once its key has been due long enough (<see cref="RekeyStepsDown"/>).</summary>
        public const int SteppedRekeyParticipationPercent = 80;

        /// <summary>How long a key is due before its re-key needs only <see cref="SteppedRekeyParticipationPercent"/>: three days.</summary>
        public const long RekeyStepAfterBlocks = 21_600;

        /// <summary>
        /// Whether a re-key judged at <paramref name="height"/>, of a key due since <paramref name="dueSince"/>, needs only
        /// <see cref="SteppedRekeyParticipationPercent"/> of the eligible validators (from Globals.RekeyFloorStepHeight, once the key has
        /// been due for <see cref="RekeyStepAfterBlocks"/>). A creation's 90% let a tenth of the validators that stay out of every
        /// ceremony stop every re-key for good; after the step it takes more than a fifth. The new key still signs with 55% of
        /// its holders.
        /// </summary>
        public static bool RekeyStepsDown(long height, long dueSince) =>
            height >= Globals.RekeyFloorStepHeight && dueSince > 0 && height - dueSince >= RekeyStepAfterBlocks;

        /// <summary>Participants a re-key needs after the step: 80% of the eligible validators rounded up, in integers, and at least three.</summary>
        public static int SteppedRekeyParticipants(int eligible) => Math.Max(MinParticipants, (eligible * SteppedRekeyParticipationPercent + 99) / 100);

        /// <summary>
        /// The percentage a wallet asks a new vault's key ceremony for when its contract would enter the block at
        /// <paramref name="nextHeight"/>: the re-key's for a public vault once the key floor is active (consensus refuses a
        /// weaker one), the majority it always used before, and for an S3C vault, which cannot lock for the bridge.
        /// </summary>
        public static int CreationThresholdPercent(long nextHeight, bool isS3C) =>
            isS3C ? 51 : PairActive(nextHeight) ? PairThresholdPercent : KeyFloorActive(nextHeight) ? RekeyThresholdPercent : 51;

        /// <summary>A new vBTC V2 contract UID. The DKG runs under this id so the attestations name the contract.</summary>
        public static string NewContractUid() => Guid.NewGuid().ToString("N") + ":" + VerifiedXCore.Utilities.TimeUtil.GetTime().ToString();

        // A vault UID made for its owner has 48 hex digits before its time: 32 of hash and 16 of salt. A GUID has 32, and no
        // wallet generator makes 48, so such a UID is told apart from every other contract's (IsBoundUidForm).
        private const int BoundUidHashDigits = 32;
        private const int BoundUidSaltDigits = 16;
        private const int BoundUidDigits = BoundUidHashDigits + BoundUidSaltDigits;

        /// <summary>
        /// A new vBTC V2 vault UID bound to <paramref name="owner"/>: the first 32 hex digits of SHA-256 over the owner, the
        /// time and a random salt, then the salt (16 hex digits), then ":" and the time. Only the owner can create a contract
        /// under it (<see cref="UidBoundTo"/>, from Globals.VaultUidBoundHeight), and the salt keeps two UIDs made in one
        /// second, on one node or on two, apart. It has the contract UID format (lowercase hex, ":", digits).
        /// </summary>
        public static string NewContractUid(string owner)
        {
            var time = VerifiedXCore.Utilities.TimeUtil.GetTime();
            var salt = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(BoundUidSaltDigits / 2)).ToLowerInvariant();
            return BoundUidHash(owner, time, salt) + salt + ":" + time.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string BoundUidHash(string owner, long time, string salt) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"VFX-VAULT-UID|{owner}|{time.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{salt}"))).ToLowerInvariant()[..BoundUidHashDigits];

        /// <summary>
        /// Whether <paramref name="uid"/> has the form of a vault UID made for an owner: 48 lowercase hex digits, ":" and the
        /// time. Whoever it was made for, only that address may create a contract under it.
        /// </summary>
        public static bool IsBoundUidForm(string? uid)
        {
            if (uid == null || uid.Length <= BoundUidDigits + 1 || uid.Length > BoundUidDigits + 21 || uid[BoundUidDigits] != ':') return false;
            for (var i = 0; i < BoundUidDigits; i++)
                if (uid[i] is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
            for (var i = BoundUidDigits + 1; i < uid.Length; i++)
                if (uid[i] is < '0' or > '9') return false;
            return true;
        }

        /// <summary>
        /// Whether <paramref name="uid"/> was made for <paramref name="owner"/> by <see cref="NewContractUid(string)"/>: its hash
        /// part is the hash of the owner, its time and its salt. A front-runner that saw the owner's ceremony cannot create a
        /// contract under its UID (it would need a hash of its own address to equal the owner's), so the owner's creation is
        /// not refused and no node hands out the front-runner's deposit address under that UID.
        /// </summary>
        public static bool UidBoundTo(string? uid, string? owner)
        {
            if (string.IsNullOrEmpty(owner) || !IsBoundUidForm(uid)) return false;
            if (!long.TryParse(uid!.AsSpan(BoundUidDigits + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var time)) return false;
            var salt = uid.Substring(BoundUidHashDigits, BoundUidSaltDigits);
            return string.Equals(BoundUidHash(owner, time, salt), uid[..BoundUidHashDigits], StringComparison.Ordinal);
        }

        /// <summary>
        /// Why no key ceremony of a new vault runs under <paramref name="uid"/> now, or null: it is dated further ahead than the chain
        /// allows a creation's (<see cref="LedgerIntegrityRules.VaultUidAheadSeconds"/>). The chain takes a vault for hours after the time
        /// its UID ends in (<see cref="LedgerIntegrityRules.VaultUidIsNew"/>) and knows of the ceremony's own time only that every participant
        /// signed the UID: dated weeks ahead, it let a vault be created long after its ceremony, when no share of its key was left.
        /// </summary>
        public static string? UidDatedAheadRefusal(string? uid, long now) =>
            LedgerIntegrityRules.VaultUidMadeAt(uid) > now + LedgerIntegrityRules.VaultUidAheadSeconds
                ? "This UID is dated ahead: a vault's key ceremony runs under a UID made for it now." : null;

        /// <summary>The Bitcoin network consensus uses: fixed by the chain, not by configuration.</summary>
        public static Network ConsensusNetwork => Globals.IsTestNet ? Network.VfxSignet : Network.Main;

        /// <summary>
        /// Taproot address of a FROST group key (32-byte x-only or 33-byte compressed hex). The FROST signer signs with the
        /// raw group key (no BIP341 tweak), so the address encodes the raw key. Null when the key is malformed.
        /// </summary>
        public static string? DeriveTaprootAddress(string? groupPublicKeyHex, Network network)
        {
            try
            {
                if (string.IsNullOrEmpty(groupPublicKeyHex)) return null;
                var bytes = Convert.FromHexString(groupPublicKeyHex);
                byte[] xOnly;
                if (bytes.Length == 32) xOnly = bytes;
                else if (bytes.Length == 33 && (bytes[0] == 0x02 || bytes[0] == 0x03)) xOnly = bytes[1..];
                else return null;
                return new TaprootPubKey(xOnly).GetAddress(network).ToString();
            }
            catch { return null; }
        }

        public static string BuildProof(string contractUid, string groupPublicKey, string taprootAddress, string owner, int threshold,
            IEnumerable<string> participants, IEnumerable<Attestation> attestations, string? keyPackageHash = null, Dictionary<string, Round1Proof>? round1Proofs = null) =>
            Encode(new Proof
            {
                ProofType = ProofType,
                ContractUID = contractUid,
                GroupPublicKey = groupPublicKey,
                TaprootAddress = taprootAddress,
                Owner = owner,
                Threshold = threshold,
                Participants = Canonical(participants),
                // Each signature in the one spelling the chain takes (low s, the full key): the same signature by the same key
                // over the same text. Written as received, one participant's re-spelled answer made every re-key it joined
                // fail at the block with nobody named.
                Attestations = InParticipantOrder(attestations.Select(a => a == null ? a! : new Attestation { ValidatorAddress = a.ValidatorAddress, Signature = VerifiedXCore.Services.SignatureSpelling.NodeForm(a.Signature) }),
                    Canonical(participants)),
                PublicKeyPackageHash = string.IsNullOrEmpty(keyPackageHash) ? null : keyPackageHash,
                Round1Proofs = round1Proofs,
            });

        /// <summary>
        /// Why a re-key's ceremony proof is not in its one text, or null: the text the proof parses to, no key-possession terms
        /// (a re-key's ceremony writes none, and nothing reads them), the attestations in the participants' order, each
        /// signature as the node writes it. One rule for block validation (BtcVaultKeys, from CanonicalReadsHeight) and the
        /// ceremony's leader (<see cref="CeremonyResultError"/>), so the leader refuses what the chain would.
        /// </summary>
        public static string? RekeyProofSpellingRefusal(Proof proof, string? text, bool carriesPossession = false) =>
            proof.Attestations == null || proof.Participants == null || proof.Attestations.Any(a => a == null)
                || !string.Equals(Encode(proof), text, StringComparison.Ordinal)
                // Possession terms only where the re-key must show them (an S3C vault's move), and then always.
                || (proof.Round1Proofs != null) != carriesPossession
                || !proof.Attestations.Select(a => a.ValidatorAddress).SequenceEqual(proof.Participants, StringComparer.Ordinal)
                || proof.Attestations.Any(a => !string.Equals(VerifiedXCore.Services.SignatureSpelling.NodeForm(a.Signature), a.Signature, StringComparison.Ordinal))
                ? "the re-key's key ceremony proof is not in its canonical form" : null;

        /// <summary>
        /// Why the proof or the validator list of a vault created at <paramref name="height"/> is not as its ceremony writes
        /// it, or null: from Globals.ContractTextBoundHeight the proof is its one text (each signature in its one spelling, a
        /// possession proof from every participant or none), and the list names each participant once, in any order. Every
        /// node keeps both for as long as the vault stands. Asked after <see cref="Validate"/>, which has checked what they
        /// say; a vault created before the height is never asked.
        /// </summary>
        public static string? CreationTextRefusal(string? dkgProof, List<string>? validators, long height)
        {
            if (height < Globals.ContractTextBoundHeight) return null;
            var proof = ParseProof(dkgProof);
            if (proof == null || RekeyProofSpellingRefusal(proof, dkgProof, carriesPossession: proof.Round1Proofs != null) != null
                || !proof.Attestations.All(a => a.Signature?.Split('.', 2) is { Length: 2 } halves && VerifiedXCore.Services.SignatureSpelling.IsCanonical(halves[0], halves[1]))
                || (proof.Round1Proofs is { } possession && (possession.Count != proof.Participants.Count
                    || !proof.Participants.All(p => possession.TryGetValue(p, out var held) && held is { ConstantTerm.Length: 66, PossessionSignature.Length: 128 }))))
                return "A vBTC V2 vault's DKG proof is exactly the text its key ceremony writes.";
            return validators?.Count == proof.Participants.Count ? null : "A vBTC V2 vault's validator list names each participant of its key ceremony once.";
        }

        /// <summary>The attestations in the order of their participants (any other after them, as given).</summary>
        private static List<Attestation> InParticipantOrder(IEnumerable<Attestation> attestations, List<string> participants)
        {
            var position = participants.Select((p, i) => (p, i)).ToDictionary(x => x.p, x => x.i, StringComparer.Ordinal);
            return attestations.OrderBy(a => a?.ValidatorAddress != null && position.TryGetValue(a.ValidatorAddress, out var i) ? i : int.MaxValue).ToList();
        }

        /// <summary>
        /// A proof's one text: Base64 of its JSON as <see cref="BuildProof"/> writes it. From Globals.CanonicalReadsHeight a
        /// re-key's proof is exactly the text of what it parses to (BtcVaultKeys.Refusal): <see cref="ParseProof"/> also
        /// takes Base64 with line breaks, numbers written as text and members it does not know.
        /// </summary>
        public static string Encode(Proof proof) => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(proof)));

        public static Proof? ParseProof(string? base64)
        {
            try { return VerifiedXCore.Utilities.TextReads.Parsed(base64, Read); }
            catch { return null; }
        }

        private static Proof? Read(string? base64) =>
            string.IsNullOrEmpty(base64) ? null : JsonConvert.DeserializeObject<Proof>(Encoding.UTF8.GetString(Convert.FromBase64String(base64)));

        /// <summary>The most names a node keeps in memory of a vault's: one more than a ceremony has is still too many to who counts them.</summary>
        internal const int MostNamesKept = MaxParticipants + 1;
        /// <summary>The most characters a node keeps of such a name. An address has fewer, so a longer one is nobody's, cut or not.</summary>
        internal const int MaxNameChars = 64;
        /// <summary>The most characters a node keeps in memory of an address or a key of a vault's.</summary>
        internal const int MaxValueChars = 256;

        /// <summary>The most characters a proof of so many participants takes as a ceremony writes it (about 900 for each, less without the possession proofs).</summary>
        internal static int MostProofChars(int participants) => 4_096 + 1_500 * Math.Min(participants, MaxParticipants);

        /// <summary>
        /// A vault's proof as a node keeps it in memory: the contract's own text when it is no longer than its ceremony writes, else the
        /// text of what it parses to, without what no ceremony writes. Its readers parse it, and read the same from either. A longer text
        /// that is no proof is none to any of them, and "" here. A lack of memory is passed on, never taken for the text's fault.
        /// </summary>
        internal static string? ProofToKeep(string? text)
        {
            if (text == null || text.Length <= MostProofChars(0)) return text;
            Proof? proof;
            try { proof = Read(text); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { proof = null; }
            if (proof == null) return "";
            if (text.Length <= MostProofChars(proof.Participants?.Count ?? 0)) return text;

            // A name or a value cut is still none that a ceremony has. Nor is one with a character that takes more than one in the text, up to
            // six for a control character: each is a '?' here, which nothing a ceremony writes has, so the text stays as short as one of its.
            const int most = MostNamesKept, name = MaxNameChars, value = MaxValueChars, signature = 512;
            static bool Plain(char c) => c is >= ' ' and <= '~' and not '"' and not '\\';
            static string Cut(string? s, int length)
            {
                var cut = VerifiedXCore.Models.TokenAccount.Cut(s!, length);
                return cut == null || cut.All(Plain) ? cut! : string.Concat(cut.Select(c => Plain(c) ? c : '?'));
            }
            var participants = (proof.Participants ?? new()).Take(most).Where(p => p?.Length <= name && p.All(Plain)).ToHashSet(StringComparer.Ordinal);
            return Encode(new Proof
            {
                ProofType = Cut(proof.ProofType, name), ContractUID = Cut(proof.ContractUID, value), GroupPublicKey = Cut(proof.GroupPublicKey, value),
                TaprootAddress = Cut(proof.TaprootAddress, value), Owner = Cut(proof.Owner, value), Threshold = proof.Threshold,
                Participants = proof.Participants?.Take(most).Select(p => Cut(p, name)).ToList()!,
                // (Base64 skips white space, so a signature that verifies can be written with any amount of it.)
                Attestations = proof.Attestations?.Take(most).Select(a => a == null ? a! : new Attestation
                {
                    ValidatorAddress = Cut(a.ValidatorAddress, name),
                    Signature = a.Signature == null ? null! : Cut(string.Concat(a.Signature.Where(c => !char.IsWhiteSpace(c))), signature),
                }).ToList()!,
                PublicKeyPackageHash = Cut(proof.PublicKeyPackageHash, value),
                // A ceremony writes one for each participant, in hex: any other entry is left out.
                Round1Proofs = proof.Round1Proofs?.Where(r => participants.Contains(r.Key) && r.Value is { ConstantTerm.Length: 66, PossessionSignature.Length: 128 }
                    && r.Value.ConstantTerm.All(Uri.IsHexDigit) && r.Value.PossessionSignature.All(Uri.IsHexDigit)).ToDictionary(r => r.Key, r => r.Value),
            });
        }

        public static bool Verify(Attestation? a, string contractUid, string groupPublicKey, string taprootAddress, string owner, int threshold, IEnumerable<string> participants, string? rekeyOf = null, string? keyPackageHash = null) =>
            a != null && !string.IsNullOrEmpty(a.ValidatorAddress) && !string.IsNullOrEmpty(a.Signature)
            && SignatureService.VerifySignature(a.ValidatorAddress, Message(contractUid, groupPublicKey, taprootAddress, owner, threshold, participants, rekeyOf, keyPackageHash), a.Signature);

        /// <summary>A majority (51%) of n, and never fewer than two.</summary>
        public static int Required(int n) => Math.Max(2, (int)Math.Ceiling(n * 0.51));

        /// <summary>Participants a public ceremony needs out of <paramref name="eligible"/> validators: at least 90%, and at least three.</summary>
        public static int RequiredParticipants(int eligible, double share = PublicParticipationShare) => Math.Max(MinParticipants, (int)Math.Ceiling(eligible * share));

        /// <summary>
        /// This validator's attestation for a ceremony it completed, or null. It signs only when it is a participant, its key
        /// store holds the key package for this contract UID with this group key (and, when recorded, the same participant
        /// list), and the address is the group key's Taproot address. Owner, threshold and participants come from its own
        /// session: the leader is authenticated at the ceremony start.
        /// </summary>
        public static Attestation? SignLocal(string? contractUid, string? groupPublicKey, string? taprootAddress, string? owner, int threshold, List<string>? participants, string? rekeyOf = null, string? keyPackageHash = null)
        {
            try
            {
                var me = Globals.ValidatorAddress;
                var list = Canonical(participants);
                if (string.IsNullOrEmpty(me) || string.IsNullOrEmpty(contractUid) || string.IsNullOrEmpty(groupPublicKey) || string.IsNullOrEmpty(taprootAddress)
                    || string.IsNullOrEmpty(owner) || threshold < 1 || threshold > list.Count || !list.Contains(me))
                    return null;
                if (DeriveTaprootAddress(groupPublicKey, ConsensusNetwork) != taprootAddress) return null;
                var stored = FrostValidatorKeyStore.GetKeyPackage(contractUid, me);
                if (stored == null || string.IsNullOrEmpty(stored.KeyPackage)
                    || !string.Equals(stored.GroupPublicKey, groupPublicKey, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!string.IsNullOrWhiteSpace(stored.ParticipantOrderJson))
                {
                    var recorded = Canonical(JsonConvert.DeserializeObject<List<string>>(stored.ParticipantOrderJson));
                    if (!recorded.SequenceEqual(list, StringComparer.Ordinal)) return null;
                }
                var signature = SignatureService.ValidatorSignature(Message(contractUid, groupPublicKey, taprootAddress, owner, threshold, list, rekeyOf, keyPackageHash));
                return string.IsNullOrEmpty(signature) || signature == "ERROR" || signature == "F" ? null
                    : new Attestation { ValidatorAddress = me, Signature = signature };
            }
            catch { return null; }
        }

        // ── Wallet side (NEW-26 follow-up): never run or finish a ceremony whose contract consensus would refuse ──

        /// <summary>Why a public key ceremony is refused while the seats have fallen below 90% of their reference.</summary>
        public const string CeremoniesStoppedReason =
            "Key ceremonies are stopped: the validator seats have fallen below 90% of their reference count (an outage, heartbeats left out of blocks, or seats that asked to leave). They start again when enough seats are back.";

        /// <summary>Whether a contract created now (at the next block) must carry validator attestations.</summary>
        public static bool RequiredForNextBlock => (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.VbtcV2DkgAttestationHeight;

        /// <summary>
        /// The validators consensus counts for a key ceremony judged in the next block: active at the tip, holding the
        /// validator balance and, from the bond height, with a stake locked for two days (ValidatorBond.CeremonyEligible). From
        /// Globals.KeyHoldersBySeatHeight a seat that no recent block carries a heartbeat of, and that the seats hear from, is one of them (<see cref="UnlistedSeats"/>).
        /// </summary>
        public static List<VBTCValidator> EligibleAtTip() => EligibleAt(Globals.LastBlock?.Height ?? -1);

        /// <summary><see cref="EligibleAtTip"/> for the block after <paramref name="tip"/>.</summary>
        public static List<VBTCValidator> EligibleAt(long tip) =>
            VerifiedXCore.Services.ValidatorBond.CeremonyEligible(Services.VBTCValidatorRegistry.GetActiveValidatorsAt(tip), tip + 1).Concat(UnlistedSeats.At(tip).Values).ToList();

        /// <summary>
        /// The public validators the leader of a key ceremony asks to take part: those of <see cref="EligibleAtTip"/>, each with the
        /// address it is asked at. S3C validators are in no public vault's ceremony. Nobody while the node is not synced.
        /// </summary>
        public static List<VBTCValidator> PublicAtTip()
        {
            if (!Globals.IsChainSynced) return new List<VBTCValidator>();
            var tip = Globals.LastBlock?.Height ?? 0;
            return VerifiedXCore.Services.ValidatorBond.CeremonyEligible(Services.VBTCValidatorRegistry.GetPublicValidators(), tip + 1)
                .Concat(UnlistedSeats.At(tip).Values.Select(UnlistedSeats.WithAddress)).DistinctBy(v => v.ValidatorAddress, StringComparer.Ordinal).ToList();
        }

        /// <summary>What a validator says of a participant that is neither in its registry nor one of <see cref="UnlistedSeats"/>, when it refuses a ceremony's start.</summary>
        public const string NotActiveRefusal = "is not a registered active vBTC validator";
        /// <summary>What it says of one that is, and that the chain does not count (<see cref="EligibleAtTip"/>).</summary>
        public const string NotCountedRefusal = "is not a vBTC validator that counts for a key ceremony";
        /// <summary>What it says of one of the other class (<see cref="ParticipantClassRefusal"/>), in each of its forms.</summary>
        private const string OtherClassRefusal = "validators only.";

        /// <summary>
        /// Whether a validator refused a start for who takes part in it, by its own chain: somebody named there counts no more, or its tip is
        /// a block apart from the coordinator's. Every validator refuses that start, and none of them fails anything.
        /// </summary>
        public static bool RefusesWhoTakesPart(string answer) =>
            new[] { NotActiveRefusal, NotCountedRefusal, OtherClassRefusal }.Any(says => answer.Contains(says, StringComparison.Ordinal));

        /// <summary>
        /// The participants of a finished ceremony that the chain counts for it no more, judged for the next block as <see cref="CeremonyResultError"/>
        /// judges it: with one of them, its key is refused. None where this node sees none of them counted: its own chain is not ready then.
        /// </summary>
        public static List<string> CountedNoMore(IReadOnlyCollection<string> participants, bool isS3C, string? rekeyOf)
        {
            if (!RequiredForNextBlock && rekeyOf == null) return new List<string>();
            var counted = EligibleSet(isS3C, (Globals.LastBlock?.Height ?? -1) + 1, EligibleAtTip);
            return participants.Any(counted.Contains) ? participants.Where(p => !counted.Contains(p)).ToList() : new List<string>();
        }

        /// <summary>The validators a signing node's holders' room is for, by the class of key they hold (node-local).</summary>
        /// <param name="PublicHolders">Who may lead there for a public key (and a re-key's key) it holds.</param>
        /// <param name="S3CHolders">Who may lead there for an S3C vault's key it holds.</param>
        /// <param name="Count">How many leaders the room is sized for, beside the casters.</param>
        public sealed record SigningLeaders(HashSet<string> PublicHolders, HashSet<string> S3CHolders, int Count);

        /// <summary>
        /// The leaders of this node's holders' room (FrostSessions), read at the tip: the room is sized by them and a key's
        /// holder leads there only if it is one of them for its key's class, so the room is full only when every one of them
        /// holds its places. Below SeatRolesHeight, or before a seat set is in force, the active validators as the registry
        /// reads them, as before. From it the holders a key's class has: the seats in force for public keys (a seat that
        /// asked to leave included, as it holds its keys until they move) and the active S3C validators for S3C keys. The
        /// registry's active set alone is neither: it pushed a key-holding seat it had aged out into its vault's requester
        /// places, and sized the room by validators that hold no key.
        /// </summary>
        public static SigningLeaders SigningLeadersAtTip()
        {
            var tip = Globals.LastBlock?.Height ?? -1;
            var active = Services.VBTCValidatorRegistry.GetActiveValidatorsAt(tip);
            var seats = tip + 1 >= Globals.SeatRolesHeight ? VerifiedXCore.Services.ValidatorSeats.SetInForceAt(tip + 1)?.Members : null;
            if (seats == null)
            {
                var all = new HashSet<string>(active.Where(v => v != null && !string.IsNullOrEmpty(v.ValidatorAddress)).Select(v => v.ValidatorAddress), StringComparer.Ordinal);
                return new SigningLeaders(all, all, Services.VBTCValidatorRegistry.GetActiveValidatorCount());
            }
            var s3c = new HashSet<string>(active.Where(v => v != null && v.IsActive && v.IsS3C && !string.IsNullOrEmpty(v.ValidatorAddress)).Select(v => v.ValidatorAddress), StringComparer.Ordinal);
            var seatSet = new HashSet<string>(seats, StringComparer.Ordinal);
            return new SigningLeaders(seatSet, s3c, seatSet.Count + s3c.Count);
        }

        /// <summary>
        /// Why a ceremony with these participants is not joined for their class, or null. The contract check
        /// (<see cref="Validate"/>) counts a participant only if it is of the vault's class, public or S3C, and a re-key's
        /// key is judged as a public vault's: a ceremony naming validators of both classes, or a re-key's naming an S3C
        /// validator, can only end in a key the chain refuses. <paramref name="eligible"/> is the list the participants
        /// were found in (<see cref="EligibleAtTip"/>). Judged where the contract check is: for a re-key, and for a
        /// creation once its contract must carry attestations.
        /// </summary>
        public static string? ParticipantClassRefusal(IEnumerable<VBTCValidator> eligible, IReadOnlyCollection<string> participants, bool rekey, bool s3cVault = false)
        {
            if (!rekey && !RequiredForNextBlock) return null;
            var s3c = new HashSet<string>(eligible.Where(v => v.IsS3C).Select(v => v.ValidatorAddress), StringComparer.Ordinal);
            // An S3C vault's move (BtcVaultKeys.S3CMove): of S3C validators only, as the chain judges it.
            if (rekey && s3cVault)
                return participants.FirstOrDefault(p => !s3c.Contains(p)) is { } publicOne
                    ? $"Participant {publicOne} is not an S3C validator: an S3C vault's key is moved to S3C validators only." : null;
            var named = participants.Where(s3c.Contains).ToList();
            if (named.Count == 0) return null;
            if (rekey) return $"Participant {named[0]} is an S3C validator: a re-key's ceremony is of public validators only.";
            return named.Count == participants.Count ? null
                : $"The participants are of both classes ({named.Count} S3C of {participants.Count}): a vault's key ceremony is of public validators only or of S3C validators only.";
        }

        /// public ceremony needs at least 90% of the funded active public validators; an S3C ceremony its whole pool. A
        /// ceremony with fewer could complete and produce a real key whose contract is refused.
        /// </summary>
        public static string? PreCeremonyShortfall(int reachable, bool isS3C, int s3cPoolSize, double share = PublicParticipationShare, bool rekey = false)
        {
            if (!RequiredForNextBlock) return null;
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            var bySeats = !isS3C && next >= Globals.SeatRolesHeight;
            if (bySeats && VerifiedXCore.Services.ValidatorSeats.CeremoniesStoppedAt(next, countLeaving: !rekey)) return CeremoniesStoppedReason;
            // The seats as the contract check counts them: from SlashBurnHeight without those slashed before the block, which
            // stay in the set until the next change point but take no part.
            var basis = isS3C ? s3cPoolSize
                : bySeats ? (VerifiedXCore.Services.ValidatorSeats.SetInForceAt(next)?.Members is { } seats
                    ? seats.Except(VerifiedXCore.Services.ValidatorBond.SlashedAmong(seats, next))
                        .Except(VerifiedXCore.Services.ValidatorSeats.Leaving(next)).Count() : 0)
                : EligibleAtTip().Count(v => v.IsActive && !v.IsS3C);
            var need = isS3C ? Math.Max(MinParticipants, s3cPoolSize) : RequiredParticipants(basis, share);
            // A key may have at most MaxParticipants holders. A ceremony that would need more is refused before it runs,
            // never run with fewer: a leader free to pick which of more than that take part could pick a set a third of the
            // validators sign alone. From SeatRolesHeight the seats' ceiling (MaxParticipants seats) keeps every public
            // ceremony within it, all of P reachable included.
            if (need > MaxParticipants)
                return $"A key ceremony here would need {need} of the {basis} eligible validators, and a key may have at most {MaxParticipants} holders: no vBTC V2 contract can be created or re-keyed at this size.";
            return reachable >= need ? null
                : $"Only {reachable} validator(s) are reachable; a vBTC V2 contract needs a key ceremony with at least {need} of the {basis} eligible validators, so its creation would be refused. Try again when more validators are online.";
        }

        /// <summary>
        /// After a ceremony, before its deposit address is recorded or shown: null when the contract it produced would pass
        /// the consensus check at the tip (same rule, same validator set), else the reason.
        /// </summary>
        public static string? CeremonyResultError(string contractUid, string? groupPublicKey, string? taprootAddress, string? dkgProof, List<string>? participants, bool isS3C, string owner, string? rekeyOf = null,
            bool rekeySteppedDown = false)
        {
            if (!RequiredForNextBlock && rekeyOf == null) return null;
            // A re-key's proof in the one text the chain takes, as block validation asks it.
            if (rekeyOf != null && (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.CanonicalReadsHeight
                && ParseProof(dkgProof) is { } rekeyProof
                && RekeyProofSpellingRefusal(rekeyProof, dkgProof, PossessionRequired(isS3C, rekeyOf, (Globals.LastBlock?.Height ?? -1) + 1)) is { } spelling)
                return spelling;
            var feature = new TokenizationV2Feature
            {
                DepositAddress = taprootAddress ?? "", FrostGroupPublicKey = groupPublicKey ?? "", DKGProof = dkgProof ?? "",
                ValidatorAddressesSnapshot = participants ?? new List<string>(), IsS3C = isS3C,
            };
            return Validate(feature, contractUid, owner, EligibleAtTip, rekeyOf,
                requireKeyPackageHash: rekeyOf != null || (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.PathAuditRulesHeight,
                requireKeyPossession: PossessionRequired(isS3C, rekeyOf, (Globals.LastBlock?.Height ?? -1) + 1),
                pair: PairActive((Globals.LastBlock?.Height ?? -1) + 1), judgedAt: (Globals.LastBlock?.Height ?? -1) + 1, rekeySteppedDown: rekeySteppedDown)
                ?? (rekeyOf == null ? CreationTextRefusal(dkgProof, participants, (Globals.LastBlock?.Height ?? -1) + 1) : null);
        }

        /// <summary>
        /// Who may take part in a key ceremony judged for <paramref name="judgedAt"/>: every active validator of the class
        /// that holds the validator balance; from the seats' roles height a public ceremony's are the seats instead (bonded,
        /// aged 30 days, public). Less, from the burn height, an address slashed before it, and from Globals.MigrateFirstHeight
        /// a seat that asked to leave: its keys move without it (ValidatorSeats.Leaving; empty below the height). What
        /// <see cref="Validate"/> judges participants against, and what a key falling due saves for later (BtcVaultKeys.CheckHealth).
        /// </summary>
        public static HashSet<string> EligibleSet(bool isS3C, long? judgedAt, Func<List<VerifiedXCore.Bitcoin.Models.VBTCValidator>> activeAtPreviousBlock)
        {
            var bySeats = !isS3C && judgedAt.HasValue && judgedAt.Value >= Globals.SeatRolesHeight;
            var eligible = bySeats
                ? new HashSet<string>(VerifiedXCore.Services.ValidatorSeats.SetInForceAt(judgedAt!.Value)?.Members ?? new List<string>(), StringComparer.Ordinal)
                : new HashSet<string>(activeAtPreviousBlock().Where(v => v != null && v.IsActive && v.IsS3C == isS3C && !string.IsNullOrEmpty(v.ValidatorAddress))
                    .Select(v => v.ValidatorAddress), StringComparer.Ordinal);
            if (judgedAt.HasValue) eligible.ExceptWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(eligible, judgedAt.Value));
            if (bySeats) eligible.ExceptWith(VerifiedXCore.Services.ValidatorSeats.Leaving(judgedAt!.Value));
            return eligible;
        }

        /// <summary>
        /// Consensus check for a TokenizationV2 contract created at some height by <paramref name="owner"/> (the transaction
        /// sender); null when it passes. <paramref name="activeAtPreviousBlock"/> returns the funded vBTC validator set
        /// derived from committed state up to height - 1 (deterministic on every node); it is read only after the cheap
        /// checks pass.
        /// </summary>
        /// <param name="rekeyOf">For a re-key (plan 8.8): the vault the new key is for. The attestations must name it, the
        /// threshold is <see cref="RekeyThresholdPercent"/> of the participants exactly, and the ceremony includes at
        /// least <see cref="RekeyParticipationShare"/> of the eligible validators.</param>
        /// <param name="requireKeyPackageHash">
        /// The proof must carry the hash of the public key package every participant attested (<see cref="KeyPackageHash"/>):
        /// always for a re-key, from Globals.PathAuditRulesHeight for a creation.
        /// </param>
        /// <param name="judgedAt">The block the ceremony is judged for. From Globals.SeatRolesHeight a public ceremony's
        /// participants are the seats in force there, its participation is counted against their number, and none is taken
        /// while key ceremonies are stopped (ValidatorSeats.CeremoniesStoppedAt).</param>
        public static string? Validate(TokenizationV2Feature? feature, string contractUid, string owner, Func<List<VBTCValidator>> activeAtPreviousBlock, string? rekeyOf = null, bool requireKeyPackageHash = false,
            bool requireKeyPossession = false, double? rekeyParticipationShare = null, bool pair = false, long? judgedAt = null,
            IReadOnlyCollection<string>? eligibleAsSaved = null, bool rekeySteppedDown = false)
        {
            if (feature == null) return "vBTC V2 contract has no TokenizationV2 data.";
            var groupKey = feature.FrostGroupPublicKey ?? "";
            var address = feature.DepositAddress ?? "";

            var derived = DeriveTaprootAddress(groupKey, ConsensusNetwork);
            if (derived == null)
                return "vBTC V2 contract FROST group public key is malformed.";
            if (!string.Equals(derived, address, StringComparison.Ordinal))
                return "vBTC V2 contract deposit address is not the Taproot address of its FROST group public key.";

            var proof = ParseProof(feature.DKGProof);
            if (proof == null || proof.ProofType != ProofType)
                return "vBTC V2 contract DKG proof is not a validator attestation proof.";
            if (requireKeyPackageHash && !IsKeyPackageHash(proof.PublicKeyPackageHash))
                return "vBTC V2 contract DKG proof does not name the public key package its participants finished with.";
            if (!string.Equals(proof.ContractUID, contractUid, StringComparison.Ordinal)
                || !string.Equals(proof.GroupPublicKey, groupKey, StringComparison.Ordinal)
                || !string.Equals(proof.TaprootAddress, address, StringComparison.Ordinal))
                return "vBTC V2 contract DKG proof does not match the contract.";
            if (string.IsNullOrEmpty(owner) || !string.Equals(proof.Owner, owner, StringComparison.Ordinal))
                return "vBTC V2 contract DKG proof was not made for this contract's creator.";

            // Participants: canonical, within bounds, and exactly the contract's validator list.
            var participants = proof.Participants ?? new List<string>();
            var canonical = Canonical(participants);
            if (participants.Count < MinParticipants || participants.Count > MaxParticipants || !canonical.SequenceEqual(participants, StringComparer.Ordinal))
                return $"vBTC V2 contract DKG proof must list {MinParticipants} to {MaxParticipants} distinct participants in canonical order.";
            var snapshot = Canonical(feature.ValidatorAddressesSnapshot);
            if (!snapshot.SequenceEqual(canonical, StringComparer.Ordinal))
                return "vBTC V2 contract validator list does not match the key ceremony's participants.";

            var n = canonical.Count;
            if (proof.Threshold < Required(n) || proof.Threshold > n)
                return $"vBTC V2 contract signing threshold {proof.Threshold} is not a majority of its {n} participants.";
            // From the pair's height a public key, new or a re-key's, signs at exactly 55% of its holders.
            if (pair && !feature.IsS3C)
            {
                if (proof.Threshold != PairThreshold(n))
                    return $"A public vault's key signs with {PairThreshold(n)} of its {n} holders ({PairThresholdPercent}%); this one names {proof.Threshold}.";
            }
            else if (rekeyOf != null && proof.Threshold != RekeyThreshold(n))
                return $"A vault's new key signs with {RekeyThreshold(n)} of its {n} holders ({RekeyThresholdPercent}%, never all); this one names {proof.Threshold}.";

            // Every participant: an active validator of the contract's class that holds the validator balance. From the seats'
            // roles height a public ceremony's participants are the seats instead: bonded, aged 30 days, public, and not
            // decided by whose heartbeats were mined.
            var bySeats = !feature.IsS3C && judgedAt.HasValue && judgedAt.Value >= Globals.SeatRolesHeight;
            if (eligibleAsSaved == null && bySeats && VerifiedXCore.Services.ValidatorSeats.CeremoniesStoppedAt(judgedAt!.Value, countLeaving: rekeyOf == null))
                return CeremoniesStoppedReason;
            // A set saved when the key fell due (VaultDepositScriptRow.EligibleWhenDue) is the one the ceremony was made for.
            var eligible = eligibleAsSaved != null ? new HashSet<string>(eligibleAsSaved, StringComparer.Ordinal)
                : EligibleSet(feature.IsS3C, judgedAt, activeAtPreviousBlock);
            var notEligible = canonical.FirstOrDefault(p => !eligible.Contains(p));
            if (notEligible != null)
                return $"vBTC V2 contract key ceremony participant {ParticipantForMessage(notEligible)} is not an eligible validator.";

            // Participation: a public ceremony includes nearly every eligible validator; an S3C ceremony is its own pool.
            var share = rekeyOf != null ? rekeyParticipationShare ?? RekeyParticipationShare : PublicParticipationShare;
            var needed = rekeyOf != null && rekeySteppedDown ? SteppedRekeyParticipants(eligible.Count)
                : pair ? PairParticipants(eligible.Count) : RequiredParticipants(eligible.Count, share);
            if (!feature.IsS3C && n < needed)
                return $"vBTC V2 contract key ceremony had {n} participants; at least {needed} of the {eligible.Count} eligible validators are required.";

            // Exactly one valid attestation from every participant.
            if (proof.Attestations == null || proof.Attestations.Count != n)
                return $"vBTC V2 contract DKG proof must carry one attestation from each of its {n} participants.";
            var byAddress = new Dictionary<string, Attestation>(StringComparer.Ordinal);
            foreach (var a in proof.Attestations)
                if (a?.ValidatorAddress == null || !byAddress.TryAdd(a.ValidatorAddress, a))
                    return "vBTC V2 contract DKG proof carries a duplicate or unnamed attestation.";
            foreach (var p in canonical)
            {
                if (!byAddress.TryGetValue(p, out var a) || !Verify(a, contractUid, groupKey, address, owner, proof.Threshold, canonical, rekeyOf, proof.PublicKeyPackageHash))
                    return $"vBTC V2 contract DKG proof has no valid attestation from participant {ParticipantForMessage(p)}.";
            }
            return requireKeyPossession ? KeyPossessionRefusal(proof, canonical, groupKey, contractUid, owner) : null;
        }
    }
}
