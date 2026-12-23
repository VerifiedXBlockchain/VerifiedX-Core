using System;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A producer's key for tests that serve a block to a fetch: a fetched block is taken only when it states the number of
    /// transactions it carries and its producer's signature over its hash holds.
    /// </summary>
    internal static class ServedBlockSigner
    {
        private static readonly PrivateKey Key = new("secp256k1");
        private static readonly string Pub = "04" + Convert.ToHexString(Key.publicKey().toString()).ToLowerInvariant();

        /// <summary>The producer's address on the network the test runs as.</summary>
        public static string Address => AccountData.GetHumanAddress(Pub);

        /// <summary>Names the producer on <paramref name="block"/>, states its transaction count and signs the hash it carries.</summary>
        public static Block Sign(Block block)
        {
            block.Validator = Address;
            block.NumOfTx = block.Transactions?.Count ?? 0;
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Key, Pub);
            return block;
        }
    }
}
