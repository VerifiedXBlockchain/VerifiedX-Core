using System.Globalization;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The texts a wallet key may not sign through the local API's free-text signing route (V1Controller.CreateSignature):
    /// those two of which, signed by one validator, are slashing evidence. A V2 attestation (<see cref="AttestationV2"/>),
    /// a V2 election text (<see cref="ElectionTextV2"/>) and a finality vote (<see cref="FinalityVote"/>) are signed only
    /// through the node's own consensus path (AttestationGuard.SignFor, the election signer, FinalityVoteRecord), which
    /// keeps the signing record that stops a second, conflicting signature. The API route keeps none, so a caller holding
    /// the API token could otherwise have the validator sign two such texts and burn its bond.
    ///
    /// Refused for every key, not only the validator's: ordinary messages keep signing with any key, the validator's
    /// included, and a key that becomes a seat later cannot have been made to sign one beforehand. Node-local: no block
    /// or evidence rule reads this.
    /// </summary>
    public static class ApiSigningGuard
    {
        /// <summary>
        /// Why <paramref name="message"/> is not signed on request, or null when it may be. <paramref name="nextHeight"/> is
        /// the height of the block after this node's tip. A text is refused once the next block or the height the text
        /// itself names is at or above its gate (<see cref="Globals.SlashableMessageV2Height"/> for attestations and
        /// elections, <see cref="Globals.FinalityVoteHeight"/> for finality votes), so a text for a height past the gate
        /// cannot be signed early and carried as evidence once the chain gets there.
        /// </summary>
        public static string? Refusal(string? message, long nextHeight)
        {
            if (string.IsNullOrEmpty(message)) return null;

            if (AttestationV2.TryParse(message, out var attestation)
                && AtOrAbove(Math.Max(nextHeight, attestation!.Height), Globals.SlashableMessageV2Height))
                return "This text is a V2 block attestation. The node signs those only as a caster, through its own consensus path.";

            if (message.StartsWith(ElectionTextV2.Tag + "|", StringComparison.Ordinal)
                && AtOrAbove(Math.Max(nextHeight, ElectionEffectiveHeight(message)), Globals.SlashableMessageV2Height))
                return "This text is a V2 election text. The node signs those only as an elector, through its own consensus path.";

            if (FinalityVote.TryParse(message, out var vote, out _)
                && AtOrAbove(Math.Max(nextHeight, CheckpointHeight(vote!.TargetEpoch)), Globals.FinalityVoteHeight))
                return "This text is a finality vote. The node signs those only as a seat, through its own consensus path.";

            return null;
        }

        /// <summary>Whether <paramref name="height"/> is at or above <paramref name="gate"/>; never for a gate left unset (long.MaxValue).</summary>
        private static bool AtOrAbove(long height, long gate) => gate != long.MaxValue && height >= gate;

        /// <summary>The effective height an election text names (its fourth field), or 0 when that field is not a height.</summary>
        private static long ElectionEffectiveHeight(string text)
        {
            var fields = text.Split('|');
            return fields.Length > 3 && long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var height) ? height : 0;
        }

        /// <summary>The height of <paramref name="epoch"/>'s checkpoint, held at long.MaxValue where the product would overflow.</summary>
        private static long CheckpointHeight(long epoch)
        {
            var blocks = Globals.FinalityEpochBlocks;
            if (blocks <= 0 || epoch <= 0) return 0;
            return epoch > long.MaxValue / blocks ? long.MaxValue : epoch * blocks;
        }
    }
}
