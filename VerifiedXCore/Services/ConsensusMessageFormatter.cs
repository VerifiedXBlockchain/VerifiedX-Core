using System.Text;

namespace VerifiedXCore.Services
{
    /// <summary>Canonical UTF-8 signing strings (CONSENSUS_DECENTRALIZATION_PLAN §12).</summary>
    public static class ConsensusMessageFormatter
    {
        public static string NormalizeHash(string? hash)
        {
            if (string.IsNullOrEmpty(hash))
                return hash ?? "";
            return hash.ToLowerInvariant();
        }

        /// <summary>§12.1 — no timestamp in signed payload.</summary>
        public static string FormatAttestationV1(long blockHeight, string blockHash, string winnerAddress, string prevHash)
        {
            return $"VFX_ATTEST_V1|{blockHeight}|{NormalizeHash(blockHash)}|{winnerAddress}|{NormalizeHash(prevHash)}";
        }

        /// <summary>
        /// A caster's attestation of the block at <paramref name="blockHeight"/> below Globals.SlashableMessageV2Height: the V1
        /// form, which every signer and verifier below that height reads from here. From that height there is no such string:
        /// a caster signs the text AttestationGuard.SignFor keeps, and a verifier reads the text its signer carried
        /// (<see cref="AttestationV2"/>); none is rebuilt from these four values, so asking for one there is a fault.
        /// </summary>
        public static string FormatAttestation(long blockHeight, string blockHash, string winnerAddress, string prevHash) =>
            NamesTheChainAt(blockHeight)
                ? throw new InvalidOperationException($"an attestation at height {blockHeight} is the V2 text its signer carried, never one rebuilt here")
                : FormatAttestationV1(blockHeight, blockHash, winnerAddress, prevHash);

        /// <summary>
        /// The six-field form that names its chain (<see cref="ChainId"/>). Nothing signs it and no certificate counts it: from
        /// Globals.SlashableMessageV2Height an attestation is the ten-field text of <see cref="AttestationV2"/>. Read only by
        /// the attestation evidence check, which the text predicate replaces.
        /// </summary>
        public static string FormatAttestationV2(long blockHeight, string blockHash, string winnerAddress, string prevHash) =>
            $"VFX_ATTEST_V2|{ChainId}|{blockHeight}|{NormalizeHash(blockHash)}|{winnerAddress}|{NormalizeHash(prevHash)}";

        /// <summary>Whether a message for <paramref name="height"/> is signed in the form that names its chain.</summary>
        public static bool NamesTheChainAt(long height) => height >= Globals.SlashableMessageV2Height;

        /// <summary>
        /// The network this binary was started for: "mainnet", "testnet", or "testnet-" and the custom testnet's name. Two
        /// chains that share a genesis (a drill started from a copy of mainnet) are told apart only by this, and only when
        /// the drill runs under its own name.
        /// </summary>
        public static string NetworkName =>
            Globals.IsCustomTestNet ? "testnet-" + (Globals.CustomTestNetName ?? "").ToLowerInvariant()
            : Globals.IsTestNet ? "testnet" : "mainnet";

        /// <summary>The chain a signed message names: the network and the hash of its genesis block.</summary>
        public static string ChainId => $"{NetworkName}:{NormalizeHash(GenesisHash())}";

        /// <summary>
        /// The chain a V2 message for <paramref name="height"/> names: the network, its genesis and the chain epoch at that
        /// height (<see cref="ChainEpochs"/>), so a signature made before a rollback is never evidence against one made after.
        /// </summary>
        public static string ChainIdAt(long height) => $"{ChainId}:{ChainEpochs.EpochAt(Globals.ChainEpochList, height)}";

        private static volatile string? _genesisHash;

        /// <summary>
        /// The hash of this chain's block 0, from the node's own blocks. A node without it cannot name its chain, and signs
        /// and verifies nothing in the form that does: it is a fault of the node, not of what it was asked to judge.
        /// </summary>
        public static string GenesisHash()
        {
            var cached = _genesisHash;
            if (cached != null) return cached;
            var hash = VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0)?.Hash;
            if (string.IsNullOrEmpty(hash))
                throw new VerifiedXCore.Data.NodeStateFaultException("this node holds no genesis block, so it cannot name its chain in a signed message");
            return _genesisHash = hash;
        }

        /// <summary>Tests that open another chain's database forget the genesis read from the previous one.</summary>
        internal static void ForgetGenesisForTests() => _genesisHash = null;

        /// <summary>Tests that name a chain without a database.</summary>
        internal static void UseGenesisForTests(string hash) => _genesisHash = hash;

        /// <summary>§12.2</summary>
        public static string FormatRequestBlockV1(long blockHeight, string casterAddress, string winnerAddress, long timestampUnix)
        {
            return $"VFX_REQBLK_V1|{blockHeight}|{casterAddress}|{winnerAddress}|{timestampUnix}";
        }

        // ── Security audit Sep 2026 (BB-1): signed payloads for routes that were unauthenticated ──
        // Height-bound consensus messages (proof, winner vote, proof-set commitment) carry no timestamp:
        // the signed height makes a replay useless once the round has passed, and first-write-wins storage
        // makes an in-round replay a no-op. Registry messages (status, validator list) are not height-bound,
        // so they carry a timestamp and are checked for freshness and replay.

        /// <summary>VX-05: a block-producer proof, bound to the signer, height, parent hash and VRF value.</summary>
        public static string FormatProofV1(long blockHeight, string prevHash, string address, uint vrfNumber)
            => $"VFX_PROOF_V1|{blockHeight}|{NormalizeHash(prevHash)}|{address}|{vrfNumber}";

        /// <summary>
        /// VX-08: one caster's winner vote for a height. Excluded addresses sorted ordinal. <paramref name="sequence"/>
        /// is the voter's increasing vote counter (casters re-vote on retries within a height; only a newer
        /// signed vote from the same voter replaces an older one).
        /// </summary>
        public static string FormatWinnerVoteV1(long blockHeight, string voterAddress, string winnerAddress, IEnumerable<string>? excludedAddresses, long sequence)
        {
            var excluded = excludedAddresses == null ? "" : string.Join(",", excludedAddresses.Where(a => !string.IsNullOrEmpty(a)).OrderBy(a => a, StringComparer.Ordinal));
            return $"VFX_WINVOTE_V1|{blockHeight}|{voterAddress}|{winnerAddress}|{excluded}|{sequence}";
        }

        /// <summary>
        /// VX-16: one caster's proof-set commitment for a height. <paramref name="sequence"/> is the caster's increasing
        /// counter: a caster re-commits when a height is retried, and only a newer signed commitment replaces an older one.
        /// </summary>
        public static string FormatProofSetV1(long blockHeight, string casterAddress, string commitmentHash, long sequence)
            => $"VFX_PROOFSET_V1|{blockHeight}|{casterAddress}|{NormalizeHash(commitmentHash)}|{sequence}";

        /// <summary>VX-07: a validator's own registry advertisement (address, key and IP it claims).</summary>
        public static string FormatValidatorStatusV1(string address, long timestampUnix, string publicKey, string ipAddress)
            => $"VFX_VALSTATUS_V1|{address}|{timestampUnix}|{publicKey}|{ipAddress}";

        /// <summary>
        /// VX-07 (follow-up): a validator's direct Status to one caster, bound to that caster's address. The IP cannot be
        /// signed (a validator behind NAT does not know the address peers see), so the signature names its recipient
        /// instead: a fresh Status that caster A relays in its registry gossip cannot be replayed to caster B to move the
        /// entry to the replayer's IP.
        /// </summary>
        public const string ValidatorStatusV2Prefix = "VFX_VALSTATUS_V2";

        public static string FormatValidatorStatusV2(string address, long timestampUnix, string publicKey, string recipientAddress)
            => $"{ValidatorStatusV2Prefix}|{address}|{timestampUnix}|{publicKey}|{recipientAddress}";

        /// <summary>VX-15: a caster's validator-list exchange; <paramref name="entriesHash"/> covers the entries.</summary>
        public static string FormatValidatorListV1(string casterAddress, long timestampUnix, string entriesHash)
            => $"VFX_VALLIST_V1|{casterAddress}|{timestampUnix}|{NormalizeHash(entriesHash)}";

        /// <summary>
        /// Wave 3 (membership record): canonical payload for a CasterMembershipRecord.
        /// Casters MUST be sorted by Address ordinal ascending before calling. The record's
        /// RecordHash is SHA256 of this string; rotation signatures sign this string.
        /// </summary>
        public static string FormatCasterMembershipV1(long recordSeq, long effectiveFromHeight, string prevRecordHash,
            string changeType, string changedAddress, IEnumerable<(string Address, string PeerIP, string PublicKey)> castersSortedByAddress)
        {
            var sb = new StringBuilder();
            sb.Append("VFX_MEMBERSHIP_V1|");
            sb.Append(recordSeq);
            sb.Append('|');
            sb.Append(effectiveFromHeight);
            sb.Append('|');
            sb.Append(NormalizeHash(prevRecordHash));
            sb.Append('|');
            sb.Append(changeType ?? "");
            sb.Append('|');
            sb.Append(changedAddress ?? "");
            foreach (var (address, peerIp, pubKey) in castersSortedByAddress)
            {
                sb.Append('|');
                sb.Append(address);
                sb.Append('|');
                sb.Append(peerIp ?? "");
                sb.Append('|');
                sb.Append(pubKey ?? "");
            }
            return sb.ToString();
        }

        /// <summary>§12.3 — casters sorted by Address ascending before calling.</summary>
        public static string FormatSignedCasterListV1(int asOfBlockHeight, IEnumerable<(string Address, string PeerIP, string PublicKey)> castersSortedByAddress)
        {
            var sb = new StringBuilder();
            sb.Append("VFX_CASTERS_V1|");
            foreach (var (address, peerIp, pubKey) in castersSortedByAddress)
            {
                sb.Append(address);
                sb.Append('|');
                sb.Append(peerIp ?? "");
                sb.Append('|');
                sb.Append(pubKey ?? "");
                sb.Append('|');
            }
            sb.Append(asOfBlockHeight);
            return sb.ToString();
        }
    }
}
