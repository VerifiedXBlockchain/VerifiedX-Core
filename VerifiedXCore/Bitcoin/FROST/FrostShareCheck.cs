using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using NBitcoin.Secp256k1;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using KeystoreCrypto = VerifiedXCore.Services.KeystoreCrypto;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// Whether a key package that comes from outside this node is this validator's share of a key the chain records. That a
    /// backup opens, and names the right group key, does not say so. What says so is the key's public key package, once it is known to be
    /// the key's own (the chain has its hash, or most of the key's other holders have the same one): it lists the public
    /// share of each holder, by the holder's place among them.
    /// </summary>
    internal static class FrostShareCheck
    {
        /// <summary>
        /// A key as the chain records it. <paramref name="Uid"/>: what its holders file its shares under. <paramref name="Holders"/>:
        /// in the order that gives each its place. <paramref name="PackageHash"/>: the SHA-256 of its public key package, null when the
        /// chain has none. <paramref name="HashAttested"/>: every holder signed that hash and the chain checked it; an older vault's
        /// proof is the word of whoever made the vault. <paramref name="OtherUid"/>: the other id its holders may still
        /// have their shares under, for the key of an older ceremony: its vault's, or the ceremony's.
        /// </summary>
        internal sealed record ChainKey(string Uid, string GroupKey, List<string> Holders, string? PackageHash, bool HashAttested, string? OtherUid = null)
        {
            public bool IsTheHashOf(string? pubkeyPackage) =>
                PackageHash != null && !string.IsNullOrEmpty(pubkeyPackage) && string.Equals(FrostDkgAttestation.KeyPackageHash(pubkeyPackage), PackageHash, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The key whose shares are filed under an id: a later key of a vault, the key a vault was created with or, for the id of a
        /// ceremony from before vaults named theirs, that of the vault that carries <paramref name="groupKey"/>. Null when the
        /// chain records none (yet), or not who holds it. Throws while that cannot be told.
        /// </summary>
        internal static ChainKey? KeyFiledUnder(string id, string? groupKey)
        {
            var row = BtcVaultKeys.KeyRow(id);
            if (row is { Generation: > 0 } && string.Equals(row.KeyUID, id, StringComparison.Ordinal))
                return Known(id, row.GroupKeyHex, BtcVaultKeys.Holders(row), row.PublicKeyPackageHash, hashAttested: true);
            var vault = VBTCChainView.GetVault(id);
            // A vault whose code cannot be read now: its first key's row has the key and its holders, though not the proof.
            if (vault == null && row is { Generation: 0 } && string.Equals(row.SmartContractUID, id, StringComparison.Ordinal))
                return Known(id, row.GroupKeyHex, row.Holders, packageHash: null, hashAttested: false);
            return vault == null ? KeyOfAnOlderCeremony(id, groupKey) : KeyOf(vault);
        }

        private static ChainKey? KeyOf(VBTCChainView.Vault vault)
        {
            var proof = vault.Feature.DKGProof;
            return FrostDkgAttestation.ParseProof(proof)?.PublicKeyPackageHash is { Length: > 0 } attested
                ? Known(vault.State.SmartContractUID, vault.Feature.FrostGroupPublicKey, vault.Feature.ValidatorAddressesSnapshot, attested, FrostDkgGuard.IsAttestedDkgProof(proof))
                : Known(vault.State.SmartContractUID, vault.Feature.FrostGroupPublicKey, vault.Feature.ValidatorAddressesSnapshot, HashInACompletionProof(proof), hashAttested: false);
        }

        private static ChainKey? Known(string uid, string? groupKey, IEnumerable<string>? holders, string? packageHash, bool hashAttested)
        {
            var places = FrostDkgAttestation.Canonical(holders);
            return places.Count == 0 || string.IsNullOrWhiteSpace(groupKey) ? null
                : string.IsNullOrEmpty(packageHash) ? new ChainKey(uid, groupKey.Trim(), places, null, HashAttested: false)
                : new ChainKey(uid, groupKey.Trim(), places, packageHash, hashAttested);
        }

        /// <summary>
        /// A ceremony once ran under an id of its own, and its shares were filed under it until its vault was known
        /// (<see cref="FrostKeyShareBinding"/>). The id of a ceremony that runs now is its vault's to be, or a later key's: that one is
        /// waited for, whatever group key a copy names. By the same rule as there, a share is its vault's where that is the only
        /// contract with the key; where more than one has it, the share stays under its ceremony's id, used for none of them,
        /// until an operator binds it. It is checked by the one it may be bound to.
        /// </summary>
        private static ChainKey? KeyOfAnOlderCeremony(string id, string? groupKey)
        {
            if (IsAKeysOwn(id)) return null;
            var vaults = FrostKeyShareBinding.OnChainVaultKeys();
            var carrying = vaults.Carrying(groupKey);
            var uid = carrying.Count > 1 ? FrostKeyShareBinding.BindableCarrier(FrostKeyShareBinding.CarriersOf(groupKey, vaults), out _)?.SmartContractUID : carrying.FirstOrDefault();
            if (uid == null || FrostDkgGuard.ContractHasAttestedDkgProof(uid) || VBTCChainView.GetVault(uid) is not { } vault || KeyOf(vault) is not { } key) return null;
            return carrying.Count > 1 ? key with { Uid = id, OtherUid = uid } : key with { OtherUid = id };
        }

        /// <summary>Whether an id has the form of a vault's or a later key's. Only one key is ever filed under such an id, by its own holders.</summary>
        internal static bool IsAKeysOwn(string id) => FrostDkgGuard.IsContractUid(id) || BtcVaultKeys.IsRekeyUidForm(id);

        /// <summary>The proof a ceremony's leader wrote before the holders attested theirs: six short fields.</summary>
        private const int MaxCompletionProofBytes = 4 * 1024;
        private static readonly JsonShape CompletionProof = new(MaxDepth: 2, MaxItems: 16, MaxContainers: 4, MaxStringBytes: 1024, ObjectRoot: true);

        /// <summary>The hash of the public key package in such a proof.</summary>
        private static string? HashInACompletionProof(string? proof)
        {
            try
            {
                return string.IsNullOrEmpty(proof) ? null
                    : (string?)BoundedJson.Parse(Encoding.UTF8.GetString(BoundedDecode.Base64(proof, MaxCompletionProofBytes)), CompletionProof)["PubkeyPackageHash"];
            }
            catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException) { return null; }
        }

        /// <summary>A key package is a few hundred characters, however many holders the key has.</summary>
        internal const int MaxKeyPackageChars = 2_048;

        /// <summary>
        /// Why a key package is not <paramref name="validator"/>'s share of <paramref name="key"/>, or null.
        /// <paramref name="pubkeyPackage"/> is the key's own public key package. Without it, null says only that the share fits
        /// the place and the group key it names, as a made-up one can.
        /// </summary>
        internal static string? Refusal(ChainKey key, string validator, string? keyPackage, string? pubkeyPackage)
        {
            try
            {
                var place = key.Holders.IndexOf(validator) + 1;
                if (place == 0) return "this validator is not one of the key's holders";
                if (string.IsNullOrEmpty(keyPackage) || keyPackage.Length > MaxKeyPackageChars) return "it is no key package";
                var share = BoundedJson.Parse(keyPackage, FrostRequestBodyLimits.PackageShape);
                if (!SameHex((string?)share["identifier"], Identifier(place))) return "it is not the share of this validator's place among the key's holders";
                if (!SameKey((string?)share["verifying_key"], key.GroupKey)) return "it is a share of another key";
                var publicShare = (string?)share["verifying_share"];
                if (!ECPrivKey.TryCreate(BoundedDecode.Hex((string?)share["signing_share"] ?? "", 32), out var secret) || secret == null) return "it holds no secret share";
                using (secret)
                    if (!SameHex(publicShare, Convert.ToHexString(secret.CreatePubKey().ToBytes(true)))) return "its secret share is not that of its public share";

                // As the signing uses it: a package the library does not take whole signs nothing.
                var (_, nonce, error) = FrostNative.SignRound1Nonces(keyPackage);
                CryptographicOperations.ZeroMemory(nonce);
                if (error != FrostNative.SUCCESS) return "the FROST library does not take it";
                if (pubkeyPackage == null) return null;

                var package = BoundedJson.Parse(pubkeyPackage, FrostRequestBodyLimits.PackageShape);
                if (!SameKey((string?)package["verifying_key"], key.GroupKey) || package["verifying_shares"] is not JObject shares || shares.Count != key.Holders.Count)
                    return "the public key package is not one of this key and its holders";
                if (!SameHex((string?)shares[Identifier(place)], publicShare)) return "the key's public key package lists another public share for this validator";
                // To the last bit: the group key's first byte says which of two opposite points it is, and the library signs by it.
                if (!SameHex((string?)share["verifying_key"], (string?)package["verifying_key"])) return "it names the group key's opposite";
                return SignsWith((int?)share["min_signers"] ?? 0, shares, key.GroupKey) ? null : "it names another number of signers than the key signs with";
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException or InvalidCastException or InvalidOperationException) { return "it cannot be read"; }
        }

        /// <summary>
        /// Of one validator's records under an id, the first that holds its share of the id's key together with that key's own public
        /// key package. Null when none does, or that cannot be told now: the chain has no hash of the package, or cannot be read,
        /// or the shares are sealed.
        /// </summary>
        internal static FrostValidatorKeyStore? TheHoldersOwn(string id, IEnumerable<FrostValidatorKeyStore> records)
        {
            try
            {
                return records.FirstOrDefault(r => !KeystoreCrypto.IsSealed(r.KeyPackage) && KeyFiledUnder(id, r.GroupPublicKey) is { } key && key.IsTheHashOf(r.PubkeyPackage)
                    && Refusal(key, r.ValidatorAddress, r.KeyPackage, r.PubkeyPackage) == null);
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[FROST KeyStore] The key shares held for {id} cannot be checked now: {ex.Message}", "FrostShareCheck.TheHoldersOwn");
                return null;
            }
        }

        /// <summary>Why the chain shows that a held record is not its validator's share of the key of <paramref name="id"/>; null when it is, or that cannot be told now.</summary>
        internal static string? ShownWrong(string id, FrostValidatorKeyStore record)
        {
            if (!FrostLibraryGate.Ready || KeystoreCrypto.IsSealed(record.KeyPackage)) return null; // without the library every share would seem wrong
            try
            {
                if (KeyFiledUnder(id, record.GroupPublicKey) is not { } key) return null;
                if (!key.IsTheHashOf(record.PubkeyPackage)) return key.HashAttested ? "its public key package is not the one the key's holders attested" : null;
                // A vault that names another number of holders than its key has does not say which place is whose.
                var places = (BoundedJson.Parse(record.PubkeyPackage, FrostRequestBodyLimits.PackageShape)["verifying_shares"] as JObject)?.Count;
                return places == key.Holders.Count ? Refusal(key, record.ValidatorAddress, record.KeyPackage, record.PubkeyPackage) : null;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[FROST KeyStore] A key share for {id} cannot be checked now: {ex.Message}", "FrostShareCheck.ShownWrong");
                return null;
            }
        }

        private static readonly BigInteger Order = BigInteger.Parse("0FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141", System.Globalization.NumberStyles.HexNumber);

        private static string Identifier(int place) => place.ToString("x").PadLeft(64, '0');

        private static bool SameHex(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool SameKey(string? a, string b) => a != null && FrostKeyShareBinding.NormalizeKey(a) == FrostKeyShareBinding.NormalizeKey(b);

        /// <summary>Whether <paramref name="signers"/> is how many of the key's holders sign together: that many shares make the group key, and one fewer do not.</summary>
        private static bool SignsWith(int signers, JObject publicShares, string groupKey) =>
            signers >= 2 && signers <= publicShares.Count && SameKey(MadeByTheFirst(signers, publicShares), groupKey) && !SameKey(MadeByTheFirst(signers - 1, publicShares), groupKey);

        /// <summary>The group key that the first <paramref name="count"/> holders' public shares make (Lagrange interpolation at zero).</summary>
        private static string? MadeByTheFirst(int count, JObject publicShares)
        {
            var terms = new ECPubKey[count];
            for (var i = 1; i <= count; i++)
            {
                BigInteger over = 1, under = 1;
                for (var j = 1; j <= count; j++)
                {
                    if (j == i) continue;
                    over = over * j % Order;
                    under = under * (j - i + Order) % Order;
                }
                if (!ECPubKey.TryCreate(BoundedDecode.Hex((string?)publicShares[Identifier(i)] ?? "", 33), Context.Instance, out _, out var share) || share == null) return null;
                terms[i - 1] = share.TweakMul(FrostDkgBlame.Scalar32(over * BigInteger.ModPow(under, Order - 2, Order) % Order));
            }
            return ECPubKey.TryCombine(Context.Instance, terms, out var made) && made != null ? Convert.ToHexString(made.ToBytes(true)) : null;
        }
    }
}
