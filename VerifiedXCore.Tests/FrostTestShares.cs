using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace VerifiedXCore.Tests
{
    /// <summary>Round 2 signature shares in the form the FROST library writes one, for holders a test stands in for.</summary>
    internal static class FrostTestShares
    {
        /// <summary>A share for <paramref name="holder"/>: its header and a scalar below the curve's order (a first byte under 0x80).</summary>
        public static string Of(string holder)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("share|" + holder));
            bytes[0] &= 0x7f;
            return JsonConvert.SerializeObject(new
            {
                header = new { version = 0, ciphersuite = "FROST-secp256k1-SHA256-TR-v1" },
                share = Convert.ToHexString(bytes).ToLowerInvariant(),
            });
        }
    }
}
