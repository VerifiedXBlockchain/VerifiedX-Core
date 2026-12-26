using System;

namespace VerifiedXCore.Tests
{
    /// <summary>Ways an attestation transaction's text could be grown without its meaning changing, for the form tests.</summary>
    internal static class AttestationFormTestText
    {
        /// <summary>Spaces inside the Base64 half of a signature.</summary>
        public static string SpacedSignature(string signature, int n) => signature.Insert(signature.IndexOf('.'), new string(' ', n));
        /// <summary>An extra field at the end of a JSON object.</summary>
        public static string WithField(string json, int n) => json[..json.LastIndexOf('}')] + ",\"Pad\":\"" + new string('p', n) + "\"}";
        /// <summary>Spaces after the opening brace.</summary>
        public static string WithSpaces(string json, int n) => json.Insert(1, new string(' ', n));
    }
}
