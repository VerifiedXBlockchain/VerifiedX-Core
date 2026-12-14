using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// The mint as the contract version reads it (TM-B2). From V6 a mint names the VFX block its lock was mined in, height
    /// and hash: a signature over a lock that a reorganisation replaced is then worthless, and every validator checks the
    /// block against its own chain before it signs. The signatures go to the contract in ascending signer order, the only
    /// order V6 counts.
    /// </summary>
    public static class BaseMintV6
    {
        /// <summary>The block a lock was mined in, as this node's chain holds it; null when the lock or its block is not known here.</summary>
        public static (long Height, string Hash)? LockBlock(string? lockId)
        {
            var chainLock = string.IsNullOrEmpty(lockId) ? null : VBTCBridgeLockState.GetByLockId(lockId);
            if (chainLock == null || chainLock.LockBlockHeight <= 0) return null;
            var hash = BlockchainData.GetBlockByHeight(chainLock.LockBlockHeight)?.Hash;
            return string.IsNullOrEmpty(hash) ? null : (chainLock.LockBlockHeight, hash);
        }

        /// <summary>
        /// The digest a validator signs for a mint on a contract of <paramref name="version"/>: V6 with the lock's block, V4 the
        /// EIP-712 mint, V3 the packed hash. Null for a V6 mint whose lock block is not known.
        /// </summary>
        public static byte[]? Digest(int version, string to, long amountSats, string lockId, long nonce, long chainId, string contract, (long Height, string Hash)? lockBlock) =>
            version == VbtcbTypedData.MessageVersionV6
                ? lockBlock is { } b ? VbtcbTypedData.MintDigestV6(to, amountSats, lockId, nonce, b.Height, b.Hash, chainId, contract) : null
                : version == VbtcbTypedData.MessageVersion
                    ? VbtcbTypedData.MintDigest(to, amountSats, lockId, nonce, chainId, contract)
                    : BaseBridgeAttestationService.ConstructMintMessageHash(to, amountSats, lockId, nonce, chainId, contract);

        /// <summary>V6's mintWithProof: the V4 arguments with the lock's VFX block (height, hash) before the signatures.</summary>
        public const string MintWithProofAbiV6 = @"[{""inputs"":[{""internalType"":""address"",""name"":""to"",""type"":""address""},{""internalType"":""uint256"",""name"":""amount"",""type"":""uint256""},{""internalType"":""string"",""name"":""lockId"",""type"":""string""},{""internalType"":""uint256"",""name"":""nonce"",""type"":""uint256""},{""internalType"":""uint256"",""name"":""vfxHeight"",""type"":""uint256""},{""internalType"":""bytes32"",""name"":""vfxBlockHash"",""type"":""bytes32""},{""internalType"":""bytes[]"",""name"":""signatures"",""type"":""bytes[]""}],""name"":""mintWithProof"",""outputs"":[],""stateMutability"":""nonpayable"",""type"":""function""}]";

        /// <summary>The contract version a mint is sent to now (Globals.BaseBridgeV6Height).</summary>
        public static int VersionNow => VbtcbTypedData.ExpectedVersion((Globals.LastBlock?.Height ?? 0) + 1);

        /// <summary>The mintWithProof ABI for the version.</summary>
        public static string Abi(int version, string v4Abi) => version == VbtcbTypedData.MessageVersionV6 ? MintWithProofAbiV6 : v4Abi;

        /// <summary>
        /// mintWithProof's arguments for the version, its signatures in the order that version counts them; null for a V6 mint
        /// whose lock block is not known here.
        /// </summary>
        public static object[]? Args(int version, BridgeLockRecord record)
        {
            var ordered = version == VbtcbTypedData.MessageVersionV6
                ? InSignerOrder(record.ValidatorSignatures ?? new Dictionary<string, string>())
                : (record.ValidatorSignatures ?? new Dictionary<string, string>()).Values.ToList();
            var sigs = ordered.Select(s => VerifiedXCore.Extensions.GenericExtensions.HexToByteArray(s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s)).ToList();
            if (version != VbtcbTypedData.MessageVersionV6)
                return new object[] { record.EvmDestination, new System.Numerics.BigInteger(record.AmountSats), record.LockId, new System.Numerics.BigInteger(record.MintNonce), sigs };
            if (LockBlock(record.LockId) is not { } block) return null;
            return new object[] { record.EvmDestination, new System.Numerics.BigInteger(record.AmountSats), record.LockId, new System.Numerics.BigInteger(record.MintNonce),
                new System.Numerics.BigInteger(block.Height), VbtcbTypedData.Bytes32(block.Hash), sigs };
        }

        /// <summary>Signatures keyed by their signers' Base addresses, in ascending signer order (V6 counts only that order).</summary>
        public static List<string> InSignerOrder(IReadOnlyDictionary<string, string> bySigner) =>
            bySigner.OrderBy(kv => kv.Key.ToLowerInvariant(), StringComparer.Ordinal).Select(kv => kv.Value).ToList();
    }
}
