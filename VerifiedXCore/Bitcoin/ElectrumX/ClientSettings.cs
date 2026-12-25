using NBitcoin;

namespace VerifiedXCore.Bitcoin.ElectrumX
{
    public class ClientSettings
    {
        public string Host { get; set; }
        public int Port { get; set; }
        public bool UseSsl { get; set; }

        /// <summary>
        /// SHA-256 fingerprint (hex) of the one certificate this server is trusted to present when the system trust
        /// store does not vouch for it, as with a self-signed certificate. Null: normal validation only.
        /// </summary>
        public string? CertSha256 { get; set; }
        public ulong Count { get; set; }

        /// <summary>Consecutive failed attempts; reset by the next success. Drives the cooldown (see ElectrumServerPool).</summary>
        public ulong FailCount { get; set; }

        /// <summary>Not offered to callers before this time (UTC) after a failure. The health probe may still try it.</summary>
        public DateTime CooldownUntilUtc { get; set; }

        public DateTime? LastSuccessUtc { get; set; }

        /// <summary>When a failure was last counted in <see cref="FailCount"/>.</summary>
        public DateTime LastFailureUtc { get; set; }

        /// <summary>Round trip of the last successful attempt; the pool prefers the fastest healthy server.</summary>
        public long? LastLatencyMs { get; set; }

        /// <summary>Server's block height at the last health probe.</summary>
        public int? TipHeight { get; set; }

        /// <summary>More than ElectrumServerPool.MaxTipLagBlocks behind the best tip at the last probe; used only as a last resort.</summary>
        public bool IsLagging { get; set; }

        public string Label => $"{Host}:{Port}";
    }
}
