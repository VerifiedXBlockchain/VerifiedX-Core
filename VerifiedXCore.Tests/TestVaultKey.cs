using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using NBitcoin.Secp256k1;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Models;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's key as a key ceremony leaves it, dealt here from one polynomial: every holder's share, the public key
    /// package in the text the library writes, and the vault's contract on chain. Quicker than a ceremony, for any number
    /// of holders and with any addresses.
    /// </summary>
    internal sealed class TestVaultKey
    {
        /// <summary>What the chain holds of the public key package.</summary>
        public enum ProofOf
        {
            /// <summary>The hash every holder attested (a vault's proof now).</summary>
            AttestedHash,
            /// <summary>The completion proof the ceremony's leader wrote before proofs were attested; it names the hash too.</summary>
            CompletionHash,
            /// <summary>An attested proof from before it named the package.</summary>
            AttestedWithoutHash,
        }

        private static readonly BigInteger Order = BigInteger.Parse("0FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141", System.Globalization.NumberStyles.HexNumber);

        public string Uid { get; private init; } = "";
        /// <summary>The holders in the order that gives each its place.</summary>
        public List<string> Holders { get; private init; } = new();
        public int Threshold { get; private init; }
        public string GroupKey { get; private init; } = "";
        public string PubkeyPackage { get; private init; } = "";
        private readonly Dictionary<string, string> _keyPackages = new();

        /// <summary>A new key held by <paramref name="holders"/>; any <paramref name="threshold"/> of them sign together (more than half when 0).</summary>
        public static TestVaultKey Deal(string uid, IEnumerable<string> holders, int threshold = 0)
        {
            var sorted = holders.OrderBy(a => a, StringComparer.Ordinal).ToList();
            if (threshold == 0) threshold = Math.Max(2, sorted.Count / 2 + 1);
            var terms = Enumerable.Range(0, threshold).Select(_ => RandomScalar()).ToArray();
            if (Point(terms[0])[1] == '3') terms = terms.Select(t => Order - t).ToArray(); // a key with an even y, as the library gives it
            var groupKey = Point(terms[0]);
            var shares = Enumerable.Range(1, sorted.Count).Select(x => terms.Reverse().Aggregate(BigInteger.Zero, (sum, term) => (sum * x + term) % Order)).ToList();
            var key = new TestVaultKey
            {
                Uid = uid, Holders = sorted, Threshold = threshold, GroupKey = groupKey,
                PubkeyPackage = Package(groupKey, threshold, shares.Select(Point)),
            };
            for (var i = 0; i < sorted.Count; i++) key._keyPackages[sorted[i]] = KeyPackage(i + 1, shares[i], groupKey, threshold);
            return key;
        }

        /// <summary>
        /// <paramref name="holder"/>'s record of a key of its own under <paramref name="uid"/>, whose vault is on chain: one key an id
        /// in <paramref name="made"/>. xPeerA and xPeerB are the other holders.
        /// </summary>
        public static FrostValidatorKeyStore ShareOnChain(Dictionary<string, TestVaultKey> made, string uid, string holder)
        {
            if (!made.TryGetValue(uid, out var key)) made[uid] = key = Deal(uid, new[] { holder, "xPeerA", "xPeerB" }).OnChain();
            return key.Share(holder);
        }

        public static BigInteger RandomScalar() => new BigInteger(RandomNumberGenerator.GetBytes(32), isUnsigned: true, isBigEndian: true) % (Order - 1) + 1;

        private static string Hex(BigInteger scalar) => Convert.ToHexString(scalar.ToByteArray(isUnsigned: true, isBigEndian: true)).ToLowerInvariant().PadLeft(64, '0');

        /// <summary>The point of a secret, compressed, as hex.</summary>
        public static string Point(BigInteger secret) =>
            Convert.ToHexString(ECPrivKey.Create(Convert.FromHexString(Hex(secret))).CreatePubKey().ToBytes(true)).ToLowerInvariant();

        private static object Header => new { version = 0, ciphersuite = "FROST-secp256k1-SHA256-TR-v1" };

        public static string KeyPackage(int place, BigInteger share, string groupKey, int threshold) => JsonConvert.SerializeObject(new
        {
            header = Header, identifier = place.ToString("x").PadLeft(64, '0'), signing_share = Hex(share), verifying_share = Point(share), verifying_key = groupKey, min_signers = threshold,
        });

        public static string Package(string groupKey, int threshold, IEnumerable<string> publicShares) => JsonConvert.SerializeObject(new
        {
            header = Header, verifying_shares = publicShares.Select((s, i) => (Id: (i + 1).ToString("x").PadLeft(64, '0'), Share: s)).ToDictionary(x => x.Id, x => x.Share),
            verifying_key = groupKey, min_signers = threshold,
        });

        /// <summary>A holder's record as its node keeps it after the ceremony, filed under the vault or under <paramref name="filedUnder"/>.</summary>
        public FrostValidatorKeyStore Share(string holder, string? filedUnder = null) => new()
        {
            SmartContractUID = filedUnder ?? Uid, ValidatorAddress = holder, KeyPackage = _keyPackages[holder], PubkeyPackage = PubkeyPackage, GroupPublicKey = GroupKey,
            ParticipantOrderJson = JsonConvert.SerializeObject(Holders), CreatedTimestamp = 1,
        };

        /// <summary>
        /// The most a fellow holder can make of this validator's record from what it knows: a share of its own making, in a
        /// public package that lists it, under the vault's real group key.
        /// </summary>
        public FrostValidatorKeyStore ForgedFor(string holder)
        {
            var place = Holders.IndexOf(holder) + 1;
            var made = RandomScalar();
            var package = JObject.Parse(PubkeyPackage);
            package["verifying_shares"]![place.ToString("x").PadLeft(64, '0')] = Point(made);
            var forged = Share(holder);
            forged.KeyPackage = KeyPackage(place, made, GroupKey, Threshold);
            forged.PubkeyPackage = package.ToString(Formatting.None);
            return forged;
        }

        public static string HashOf(string package) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(package)));

        private static string Base64Json(object value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value)));

        /// <summary>Puts the vault's contract in chain state. <paramref name="packageHash"/>: the hash its proof names, when not the key's own.</summary>
        /// <param name="snapshot">The holders its body names, when not the key's own.</param>
        public TestVaultKey OnChain(ProofOf proof = ProofOf.AttestedHash, string? packageHash = null, IEnumerable<string>? snapshot = null)
        {
            packageHash ??= HashOf(PubkeyPackage);
            var text = proof switch
            {
                ProofOf.CompletionHash => Base64Json(new { SessionId = Guid.NewGuid().ToString(), GroupPublicKey = GroupKey, PubkeyPackageHash = packageHash, Timestamp = 1, FrostVersion = "0.3.0", ProofType = "DKG_COMPLETION_FROST_NATIVE" }),
                _ => FrostDkgAttestation.Encode(new FrostDkgAttestation.Proof
                {
                    ProofType = FrostDkgAttestation.ProofType, ContractUID = Uid, GroupPublicKey = GroupKey, TaprootAddress = "tb1p" + Uid, Owner = "xOwner", Threshold = Threshold,
                    Participants = Holders, PublicKeyPackageHash = proof == ProofOf.AttestedHash ? packageHash.ToLowerInvariant() : null,
                }),
            };
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Uid, MinterAddress = "xOwner", OwnerAddress = "xOwner", Nonce = 0,
                ContractData = VbtcTestContracts.VaultContractData(Uid, "xOwner", "tb1p" + Uid, GroupKey, snapshot: snapshot?.ToList() ?? Holders, dkgProof: text),
            });
            return this;
        }

        /// <summary>This key in the contract of <paramref name="uid"/>, whose code is a copy of the vault's.</summary>
        public TestVaultKey CopiedBy(string uid) => new()
        {
            Uid = uid, Holders = Holders, Threshold = Threshold, GroupKey = GroupKey, PubkeyPackage = PubkeyPackage,
        };

        /// <summary>Records this key as a later key of <paramref name="vault"/>, filed under this key's own id.</summary>
        public TestVaultKey AsLaterKeyOf(TestVaultKey vault, bool withHash)
        {
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Upsert(new VaultDepositScriptRow
            {
                ScriptHex = "5120" + GroupKey.Substring(2), SmartContractUID = vault.Uid, DepositAddress = "tb1p" + Uid, Generation = 1, KeyUID = Uid, Holders = Holders,
                MinSigners = Threshold, GroupKeyHex = GroupKey, PublicKeyPackageHash = withHash ? HashOf(PubkeyPackage).ToLowerInvariant() : null,
            });
            return this;
        }
    }
}
