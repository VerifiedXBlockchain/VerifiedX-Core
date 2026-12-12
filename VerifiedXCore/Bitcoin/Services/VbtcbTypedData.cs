using System.Numerics;
using System.Text;
using Nethereum.Util;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// The EIP-712 messages the vBTCb contract (deploy/contracts/vBTCb.sol, V4 and V5) checks: domain ("vBTCb", "4", chainId,
    /// contract) and one type hash per action, so a signature over one action can never be read as another. V5 adds
    /// CancelPendingKinds and Refund and keeps the rest.
    /// </summary>
    public static class VbtcbTypedData
    {
        /// <summary>The contract's MESSAGE_VERSION() for these messages. The deployed V3 has no such function (version 3).</summary>
        public const int MessageVersion = 4;

        /// <summary>
        /// V6 (TM-B2): domain version "6", a mint that names the VFX block of its lock, validator-list changes proposed and
        /// run after the delay, no casters. Read from Globals.BaseBridgeV6Height.
        /// </summary>
        public const int MessageVersionV6 = 6;

        /// <summary>The contract version a block at <paramref name="nextHeight"/> works with: V6 from Globals.BaseBridgeV6Height, V4/V5 before.</summary>
        public static int ExpectedVersion(long nextHeight) => nextHeight >= Globals.BaseBridgeV6Height ? MessageVersionV6 : MessageVersion;

        /// <summary>Whether a contract reporting <paramref name="version"/> is the one a block at <paramref name="nextHeight"/> works with.</summary>
        public static bool IsExpected(int version, long nextHeight) => version == ExpectedVersion(nextHeight);

        private static readonly byte[] DomainTypeHash = Keccak("EIP712Domain(string name,string version,uint256 chainId,address verifyingContract)");
        private static readonly byte[] DomainNameHash = Keccak("vBTCb");
        private static readonly byte[] DomainVersionHash = Keccak("4");
        private static readonly byte[] DomainVersionHashV6 = Keccak("6");
        private static readonly byte[] MintTypeHash = Keccak("Mint(address to,uint256 amount,string lockId,uint256 nonce)");
        private static readonly byte[] MintTypeHashV6 = Keccak("Mint(address to,uint256 amount,string lockId,uint256 nonce,uint256 vfxHeight,bytes32 vfxBlockHash)");
        private static readonly byte[] ProposeValidatorChangeTypeHash = Keccak("ProposeValidatorChange(address[] add,address[] remove,uint256 vfxBlockHeight,uint256 adminNonce)");
        private static readonly byte[] ProposeRemovalTypeHashV6 = Keccak("ProposeRemoval(address[] validators,uint256 vfxBlockHeight,uint256 adminNonce)");
        private static readonly byte[] AcceptSeatTypeHash = Keccak("AcceptSeat(address validator,uint256 vfxBlockHeight,uint256 adminNonce)");

        public static byte[] DomainSeparator(long chainId, string contractAddress, int version = MessageVersion) =>
            Keccak(Concat(DomainTypeHash, DomainNameHash, version == MessageVersionV6 ? DomainVersionHashV6 : DomainVersionHash, Uint(chainId), Address(contractAddress)));

        /// <summary>keccak256("\x19\x01" || domainSeparator || structHash), the digest the contract recovers signers from.</summary>
        public static byte[] Digest(long chainId, string contractAddress, byte[] structHash, int version = MessageVersion) =>
            Keccak(Concat(new byte[] { 0x19, 0x01 }, DomainSeparator(chainId, contractAddress, version), structHash));

        /// <summary>
        /// V6's mint: also the VFX block its lock was mined in (height and hash), so a signature over a lock a reorganisation
        /// replaced is worthless. The hash is the block's own (64 hex digits, with or without "0x").
        /// </summary>
        public static byte[] MintDigestV6(string to, long amountSats, string lockId, long nonce, long vfxHeight, string vfxBlockHash, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress,
                Keccak(Concat(MintTypeHashV6, Address(to), Uint(amountSats), Keccak(lockId ?? ""), Uint(nonce), Uint(vfxHeight), Bytes32(vfxBlockHash))), MessageVersionV6);

        /// <summary>V6's proposeValidatorChange: the validators added and removed (each list ascending), the VFX height they are judged at, the admin nonce.</summary>
        public static byte[] ProposeValidatorChangeDigest(IEnumerable<string> add, IEnumerable<string> remove, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(ProposeValidatorChangeTypeHash, AddressList(add), AddressList(remove), Uint(vfxBlockHeight), Uint(adminNonce))), MessageVersionV6);

        /// <summary>
        /// A new validator's own signature in a V6 proposeValidatorChange, on a contract that reports SEAT_SIGNATURES: its seat
        /// alone at the VFX height and admin nonce, so it holds whichever of the others the change adds.
        /// </summary>
        public static byte[] AcceptSeatDigest(string validator, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(AcceptSeatTypeHash, Address(validator), Uint(vfxBlockHeight), Uint(adminNonce))), MessageVersionV6);

        /// <summary>V6's proposeRemoval: validators only (V6 has no casters).</summary>
        public static byte[] ProposeRemovalDigestV6(IEnumerable<string> validators, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(ProposeRemovalTypeHashV6, AddressList(validators), Uint(vfxBlockHeight), Uint(adminNonce))), MessageVersionV6);

        /// <summary>A 32-byte value from hex (64 digits, "0x" optional); anything else is refused.</summary>
        internal static byte[] Bytes32(string? hex)
        {
            var h = (hex ?? "").StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex![2..] : hex ?? "";
            if (h.Length != 64 || !h.All(Uri.IsHexDigit)) throw new ArgumentException("A bytes32 is 64 hex digits.", nameof(hex));
            return VerifiedXCore.Utilities.BoundedDecode.Hex(h, 32);
        }

        public static byte[] MintDigest(string to, long amountSats, string lockId, long nonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress,
                Keccak(Concat(MintTypeHash, Address(to), Uint(amountSats), Keccak(lockId ?? ""), Uint(nonce))));

        private static readonly byte[] ProposeUpgradeTypeHash = Keccak("ProposeUpgrade(address implementation,uint256 adminNonce)");
        private static readonly byte[] ProposeUpgradeDelayTypeHash = Keccak("ProposeUpgradeDelay(uint256 delay,uint256 adminNonce)");
        private static readonly byte[] ProposeRemovalTypeHash = Keccak("ProposeRemoval(address[] validators,address[] casters,uint256 vfxBlockHeight,uint256 adminNonce)");
        private static readonly byte[] UpdateCastersTypeHash = Keccak("UpdateCasters(address[] add,address[] remove,uint256 vfxBlockHeight,uint256 adminNonce)");
        private static readonly byte[] CancelPendingTypeHash = Keccak("CancelPending(uint256 adminNonce)");
        private static readonly byte[] AddValidatorsTypeHash = Keccak("AddValidators(address[] validators,uint256 vfxBlockHeight,uint256 adminNonce)");
        private static readonly byte[] RemoveValidatorsTypeHash = Keccak("RemoveValidators(address[] validators,uint256 vfxBlockHeight,uint256 adminNonce)");
        private static readonly byte[] CancelPendingKindsTypeHash = Keccak("CancelPendingKinds(uint256 kinds,uint256 adminNonce)");
        private static readonly byte[] RefundTypeHash = Keccak("Refund(address to,uint256 amount,string burnId)");
        private static readonly byte[] ReplaceCastersTypeHash = Keccak("ReplaceCasters(address[] remove,address[] add,uint256 vfxBlockHeight,uint256 adminNonce)");

        /// <summary>The V5 contract's cancelPendingKinds bits: PENDING_UPGRADE, PENDING_UPGRADE_DELAY, PENDING_REMOVAL.</summary>
        public const int PendingUpgrade = 1, PendingUpgradeDelay = 2, PendingRemoval = 4;

        public static byte[] AddValidatorsDigest(IEnumerable<string> validators, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(AddValidatorsTypeHash, AddressList(validators), Uint(vfxBlockHeight), Uint(adminNonce))));

        public static byte[] RemoveValidatorsDigest(IEnumerable<string> validators, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(RemoveValidatorsTypeHash, AddressList(validators), Uint(vfxBlockHeight), Uint(adminNonce))));

        public static byte[] ProposeUpgradeDigest(string implementation, BigInteger adminNonce, long chainId, string contractAddress, int version = MessageVersion) =>
            Digest(chainId, contractAddress, Keccak(Concat(ProposeUpgradeTypeHash, Address(implementation), Uint(adminNonce))), version);

        public static byte[] ProposeUpgradeDelayDigest(BigInteger delaySeconds, BigInteger adminNonce, long chainId, string contractAddress, int version = MessageVersion) =>
            Digest(chainId, contractAddress, Keccak(Concat(ProposeUpgradeDelayTypeHash, Uint(delaySeconds), Uint(adminNonce))), version);

        public static byte[] ProposeRemovalDigest(IEnumerable<string> validators, IEnumerable<string> casters, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(ProposeRemovalTypeHash, AddressList(validators), AddressList(casters), Uint(vfxBlockHeight), Uint(adminNonce))));

        public static byte[] UpdateCastersDigest(IEnumerable<string> add, IEnumerable<string> remove, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(UpdateCastersTypeHash, AddressList(add), AddressList(remove), Uint(vfxBlockHeight), Uint(adminNonce))));

        public static byte[] CancelPendingDigest(BigInteger adminNonce, long chainId, string contractAddress, int version = MessageVersion) =>
            Digest(chainId, contractAddress, Keccak(Concat(CancelPendingTypeHash, Uint(adminNonce))), version);

        /// <summary>V5's cancelPendingKinds: drops only the pending kinds named (PendingUpgrade | PendingUpgradeDelay | PendingRemoval).</summary>
        public static byte[] CancelPendingKindsDigest(int kinds, BigInteger adminNonce, long chainId, string contractAddress, int version = MessageVersion) =>
            Digest(chainId, contractAddress, Keccak(Concat(CancelPendingKindsTypeHash, Uint(kinds), Uint(adminNonce))), version);

        /// <summary>
        /// V5's refundBurn: mints `amountSats` back to `to` for one burn, named as Core names it (BaseBridgeService.BurnId:
        /// the Base transaction hash, with ":n" for the n-th burn of a transaction that holds several).
        /// </summary>
        public static byte[] RefundDigest(string to, long amountSats, string burnId, long chainId, string contractAddress, int version = MessageVersion) =>
            Digest(chainId, contractAddress, Keccak(Concat(RefundTypeHash, Address(to), Uint(amountSats), Keccak(burnId ?? ""))), version);

        /// <summary>
        /// V5's proposeCasterReplacement: 2/3 of the validators (and each added caster, for its own seat) replace casters that
        /// went dark. Note the field order: remove, then add (UpdateCasters is add, then remove).
        /// </summary>
        public static byte[] ReplaceCastersDigest(IEnumerable<string> remove, IEnumerable<string> add, long vfxBlockHeight, BigInteger adminNonce, long chainId, string contractAddress) =>
            Digest(chainId, contractAddress, Keccak(Concat(ReplaceCastersTypeHash, AddressList(remove), AddressList(add), Uint(vfxBlockHeight), Uint(adminNonce))));

        /// <summary>An address[] field: keccak256 of the 32-byte words in order (the contract's keccak256(abi.encodePacked(list))).</summary>
        internal static byte[] AddressList(IEnumerable<string> addresses) => Keccak(Concat(addresses.Select(Address).ToArray()));

        internal static byte[] Keccak(string s) => Sha3Keccack.Current.CalculateHash(Encoding.UTF8.GetBytes(s));
        internal static byte[] Keccak(byte[] b) => Sha3Keccack.Current.CalculateHash(b);

        internal static byte[] Concat(params byte[][] parts)
        {
            var all = new byte[parts.Sum(p => p.Length)];
            var at = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, all, at, p.Length); at += p.Length; }
            return all;
        }

        /// <summary>A 20-byte address left-padded to one 32-byte word.</summary>
        internal static byte[] Address(string? address)
        {
            var hex = (address ?? "").Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            var b = Convert.FromHexString(hex);
            if (b.Length != 20) throw new ArgumentException("Invalid EVM address length");
            var word = new byte[32];
            Buffer.BlockCopy(b, 0, word, 12, 20);
            return word;
        }

        /// <summary>A non-negative integer as one big-endian 32-byte word.</summary>
        internal static byte[] Uint(BigInteger v)
        {
            if (v.Sign < 0) throw new ArgumentOutOfRangeException(nameof(v));
            var be = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (be.Length > 32) throw new ArgumentOutOfRangeException(nameof(v));
            var word = new byte[32];
            Buffer.BlockCopy(be, 0, word, 32 - be.Length, be.Length);
            return word;
        }
    }
}
