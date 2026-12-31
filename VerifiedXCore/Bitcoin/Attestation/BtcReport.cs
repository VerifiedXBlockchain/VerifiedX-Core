using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>Fixed numbers of the attestation layer (docs/PLAN-vBTC-Bitcoin-Attestation.md, sections 3 and 10).</summary>
    public static class BtcAttestRules
    {
        /// <summary>From and To of the sender-less attestation transactions.</summary>
        public const string SystemAddress = "BTC_Attestation";
        /// <summary>Their Signature field: the authority is the validator signatures inside the data.</summary>
        public const string SignatureSentinel = "BTC_ATTESTED";

        /// <summary>The most headers one report may carry.</summary>
        public const int MaxHeaders = 500;
        /// <summary>
        /// A quiet report covers exactly this many Bitcoin blocks (about a day): when the next this-many blocks above
        /// the events-through height hold no vault event, the signers say so once, and the events-through height moves
        /// on. Without it a long stretch with no vault activity would leave that height, and everything measured from
        /// it (which blocks a new vault is watched from, what a validator must keep and rescan), arbitrarily far
        /// behind Bitcoin. The range is fixed by state, so there is nothing to choose.
        /// </summary>
        public const int QuietBlocks = 144;
        public const int MaxEventsPerReport = 2000;
        /// <summary>
        /// The most vault coins one spend-only event names (about 150,000 characters); more are frozen by later backfill
        /// reports of the same block.
        /// </summary>
        public const int MaxSpendsPerEvent = 2000;
        /// <summary>
        /// The size cap of a report or rewind transaction. One part must hold the most a single event can need: 500
        /// headers (80,000 characters), the coinbase proof (20,000), one transaction of
        /// <see cref="BtcTxInclusion.MaxTxBytes"/> with its branch (201,000), and the signatures of two thirds of the
        /// signer set. At about 265 characters a signature that leaves room for some 800 of them: a set of 1,200.
        /// </summary>
        public const int MaxReportTxBytes = 512 * 1024;
        /// <summary>
        /// The size, in characters of canonical text without signatures, that a builder keeps one part of a report
        /// under when it has more than one event to place (a single event is never split, whatever its size). The
        /// rest of <see cref="MaxReportTxBytes"/> is room for signatures.
        /// </summary>
        public const int PartTextBudget = 300_000;
        /// <summary>
        /// The vault coins (made, spent or frozen) a builder keeps one part of a report under when it has more than one event to place:
        /// a transaction can pay a vault in each of its outputs, so the text does not tell how much a part writes. A coin is two
        /// rows, its own and its vault's total, so this is the half of a block's writes the chain's own transactions may take
        /// (<see cref="VerifiedXCore.Services.BlockWriteLimit"/>). Where a part ends is the builder's choice, no rule of a block's.
        /// </summary>
        public const int PartCoinBudget = 1_500;
        /// <summary>
        /// The largest coinbase transaction a report carries whole as the anchor of a block's proofs. Coinbase
        /// transactions are a few hundred bytes. Above this the anchor is the constant-size form
        /// (<see cref="BtcTxInclusion.VerifyCoinbaseTail"/>), so a miner cannot make a block unreportable by paying
        /// out to thousands of addresses.
        /// </summary>
        public const int MaxCoinbaseProofBytes = 10_000;
        /// <summary>A coinbase output cannot be spent on Bitcoin for this many blocks.</summary>
        public const int CoinbaseMaturity = 100;
        /// <summary>
        /// VFX blocks (about 7.2 hours) after which a pinned withdrawal whose newest Bitcoin transaction has not
        /// confirmed no longer keeps its coins to itself: another withdrawal of the vault that pays a higher fee rate
        /// may be fixed on them (plan 5.5).
        /// </summary>
        public static int StuckPinBlocks => StuckPinBlocksOverride ?? 2160;

        /// <summary>
        /// How deep the spend that voided a bridge exit's part must be buried before the part is fixed again on other coins
        /// (about a day). Its earlier transaction stays signed: a Bitcoin reorganisation that drops that spend lets it
        /// confirm, and a transaction on other coins fixed meanwhile would pay the part a second time. Until then a rewind
        /// that drops the spend makes the earlier transaction the part's payment again.
        /// </summary>
        public static int ExitReopenBurialBlocks => ExitReopenBurialBlocksOverride ?? QuietBlocks;
        /// <summary>Tests only.</summary>
        internal static int? ExitReopenBurialBlocksOverride;
        /// <summary>
        /// Bitcoin blocks under which a settled payment still counts as one a rewind can undo: a rewind replaces the
        /// attested blocks above its point with at most <see cref="MaxHeaders"/> headers carrying more work
        /// (BtcReportVerifier.VerifyRewind), so at the same difficulty it reaches no deeper. Read only to choose where a
        /// bridge give-back goes (VBTCBridgeLockState.RestoreUnlocks); a deeper rewind is still taken back there.
        /// </summary>
        public static int RewindWindowBlocks => RewindWindowBlocksOverride ?? MaxHeaders;
        /// <summary>Tests only: a smaller window, so a rewind deeper than it fits in a rewind's headers.</summary>
        internal static int? RewindWindowBlocksOverride;
        /// <summary>
        /// Bitcoin blocks (about a day) a voided exit part may still wait, after its voiding spend is buried
        /// (<see cref="ExitReopenBurialBlocks"/>), for its vault to pay it before it is refunded by rule
        /// (Globals.ExitPartRefundHeight). Counted in Bitcoin blocks, as the burial is, so no state but the part's is read.
        /// </summary>
        public static int ExitPartRefundBlocks => ExitPartRefundBlocksOverride ?? QuietBlocks;
        /// <summary>
        /// Bitcoin blocks the transaction that settled a payment must be buried under before the part of the payment's
        /// shortfall share it did not pay may be paid back to who asked for it (Globals.VaultShortfallSharedFromStartHeight).
        /// A reorganisation can undo a settlement; what has been paid back, vBTC already spent or a refund minted on
        /// Base, cannot be taken back.
        /// </summary>
        public static int ShareReturnBlocks => ShareReturnBlocksOverride ?? QuietBlocks;
        /// <summary>Tests only.</summary>
        internal static int? ShareReturnBlocksOverride;
        /// <summary>Tests only.</summary>
        internal static int? ExitPartRefundBlocksOverride;
        /// <summary>Tests only: a shorter wait, so that a run of a few hundred blocks reaches it.</summary>
        internal static int? StuckPinBlocksOverride;
        /// <summary>How often the withdrawals still waiting for coins are tried against coins that have become takeable, in VFX blocks.</summary>
        public const int TakeRetryBlocks = 30;
        /// <summary>VFX blocks per signer-set epoch (about two hours).</summary>
        public const int EpochBlocks = 600;
        public const int MinSigners = 3;
        /// <summary>
        /// How many already-reported Bitcoin blocks before a vault's creation are still open to a backfill report for
        /// it (about a day): a deposit sent before the vault's creation transaction was mined.
        /// </summary>
        public const int WatchBackBlocks = 144;

        /// <summary>Tests only.</summary>
        internal static int? DepthOverride;

        /// <summary>
        /// Blocks of proof-of-work that must sit on top of a Bitcoin block before its events count: 3 on testnet, 6 on
        /// mainnet. Enforced by consensus: an event is accepted only when this many attested headers that count
        /// (<see cref="BtcChainRules.CountsTowardBurial"/>: on testnet4 a minimum-difficulty header does not) are
        /// above its block.
        /// </summary>
        public static int Depth => DepthOverride ?? (Globals.IsTestNet ? 3 : 6);

        public static string NetworkTag => Globals.IsTestNet ? "testnet" : "mainnet";

        /// <summary>H1 reached: the attestation transactions are accepted and applied.</summary>
        public static bool Recording(long vfxHeight) => vfxHeight >= Globals.BitcoinAttestationRecordHeight;
        /// <summary>H2 reached: balances and withdrawals follow the attested state.</summary>
        public static bool Enforced(long vfxHeight) => vfxHeight >= Globals.BitcoinAttestationHeight;

        /// <summary>
        /// From the VREE height: a vault's coins leaving in a transaction the chain did not fix pay the open withdrawal or exit
        /// part whose destination and amount they match, and a payment nothing was open for is kept to be matched by a request
        /// that comes later (<see cref="BtcWithdrawals"/>, payment attribution). Before it such a spend is a foreign spend.
        /// </summary>
        public static bool PaysByDestination(long vfxHeight) => vfxHeight >= Globals.VreeActivationHeight;
        /// <summary>VFX blocks a payment nothing was open for stays claimable by a later request or exit part: seven days.</summary>
        public const int RememberedPaymentBlocks = 50_400;
        /// <summary>
        /// From Globals.SignedPaymentSettlesHeight, VFX blocks (about a day) a withdrawal whose coins a payment took that was signed on a
        /// chain that was left waits for its own payment before it is refunded (<see cref="VaultWithdrawalState.Held"/>). From
        /// Globals.SignedExitPaymentSettlesHeight also a bridge exit's part never fixed on coins, where another was paid by such a payment.
        /// </summary>
        public const int HeldForBookingBlocks = 7_200;

        /// <summary>The signer-set epoch a VFX height is in; -1 before recording starts.</summary>
        public static long EpochOf(long vfxHeight) =>
            vfxHeight < Globals.BitcoinAttestationRecordHeight ? -1 : (vfxHeight - Globals.BitcoinAttestationRecordHeight) / EpochBlocks;

        /// <summary>Whether this VFX height is the first block of an epoch (where the signer set is stored).</summary>
        public static bool IsEpochStart(long vfxHeight) =>
            vfxHeight >= Globals.BitcoinAttestationRecordHeight && (vfxHeight - Globals.BitcoinAttestationRecordHeight) % EpochBlocks == 0;

        /// <summary>Signatures needed from a set of this size: two thirds, rounded up, and never fewer than <see cref="MinSigners"/>.</summary>
        public static int RequiredSignatures(int setSize) => Math.Max(MinSigners, (2 * setSize + 2) / 3);

        /// <summary>
        /// The most validators in one epoch's signer set (from <see cref="Globals.SignerSetCapHeight"/>). Every signature of
        /// a full set (about 270 characters each), with the largest part a report can carry, fits in
        /// <see cref="MaxReportTxBytes"/>: a report signed by the whole set can always be mined. Without a cap, above about
        /// 1,200 signers even the two thirds required no longer fit beside a full part, and reporting stopped for good.
        /// When more validators are eligible, the seats are drawn (<see cref="BtcAttestApply.DrawSeats"/>).
        /// </summary>
        public static int MaxSignerSet => MaxSignerSetOverride ?? 600;
        internal static int? MaxSignerSetOverride;
    }

    public sealed class BtcReportSignature
    {
        [JsonProperty(Order = 1)] public string ValidatorAddress { get; set; } = "";
        [JsonProperty(Order = 2)] public string Signature { get; set; } = "";
    }

    /// <summary>
    /// One Bitcoin transaction of the reported block, with proof that it is there. There is no other form: nothing a
    /// report says about a transaction is taken on the signers' word.
    /// </summary>
    public sealed class BtcReportEvent
    {
        /// <summary>The transaction's position in the block.</summary>
        [JsonProperty(Order = 1)] public long Position { get; set; }
        /// <summary>The transaction without witness data, hex.</summary>
        [JsonProperty(Order = 2)] public string? TxHex { get; set; }
        [JsonProperty(Order = 3)] public List<string>? Branch { get; set; }
        /// <summary>
        /// A spend-only event (a transaction larger than <see cref="BtcTxInclusion.MaxTxBytes"/>, too large to carry): its
        /// id, proven to be in the block by <see cref="Branch"/>. <see cref="TxHex"/> is then null.
        /// </summary>
        [JsonProperty(Order = 4)] public string? Txid { get; set; }
        /// <summary>
        /// A spend-only event: the recorded vault coins the transaction spends ("txid:vout", ordinal order, each once). Its
        /// bytes are not carried, so these are the signers' word: the coins are frozen, never spent (#171).
        /// </summary>
        [JsonProperty(Order = 5)] public List<string>? Spends { get; set; }
    }

    /// <summary>
    /// The content of a Bitcoin report transaction (plan section 3.1). A report is about one Bitcoin block: the headers
    /// that bury it, and the transactions in it that touch a vault. What those transactions do is derived by the verifier
    /// from the transactions themselves.
    /// </summary>
    public sealed class BtcReport
    {
        public const string ScopeAll = "all";

        [JsonProperty(Order = 1)] public int V { get; set; } = 1;
        /// <summary>"all" for a forward report; a vault's contract UID for a backfill report.</summary>
        [JsonProperty(Order = 2)] public string Scope { get; set; } = ScopeAll;
        /// <summary>The Bitcoin block the events are in; 0 for a quiet report or a header replacement, which carry no events.</summary>
        [JsonProperty(Order = 3)] public long BlockHeight { get; set; }
        /// <summary>
        /// Usually 0. When set, the headers do not extend the attested tip: they replace every attested header above
        /// this height (a Bitcoin reorganisation of blocks whose events have not been reported yet).
        /// </summary>
        [JsonProperty(Order = 4)] public long ReplaceAbove { get; set; }
        /// <summary>Headers, 80 bytes each in hex, oldest first.</summary>
        [JsonProperty(Order = 5)] public List<string> Headers { get; set; } = new();
        /// <summary>The block's coinbase transaction without witness data, when it is small enough to carry (<see cref="BtcAttestRules.MaxCoinbaseProofBytes"/>).</summary>
        [JsonProperty(Order = 6)] public string? CoinbaseTxHex { get; set; }
        /// <summary>The coinbase's Merkle branch: its length is the depth of the block's tree, which every event's branch must match.</summary>
        [JsonProperty(Order = 7)] public List<string>? CoinbaseBranch { get; set; }
        /// <summary>
        /// For a coinbase too large to carry, in place of <see cref="CoinbaseTxHex"/>: the SHA-256 state after all of
        /// the coinbase but its last block (hex), those last bytes (<see cref="CoinbaseTailHex"/>) and its length
        /// (<see cref="CoinbaseBytes"/>). They show that the first leaf of the block's tree is the hash of something
        /// longer than 64 bytes, so a transaction and not an inner node, which is all the depth needs.
        /// </summary>
        [JsonProperty(Order = 8)] public string? CoinbaseState { get; set; }
        [JsonProperty(Order = 9)] public string? CoinbaseTailHex { get; set; }
        [JsonProperty(Order = 10)] public long? CoinbaseBytes { get; set; }
        [JsonProperty(Order = 11)] public List<BtcReportEvent> Events { get; set; } = new();
        /// <summary>A block with more events than one transaction holds is reported in parts, applied in order from 1.</summary>
        [JsonProperty(Order = 12)] public int Part { get; set; } = 1;
        /// <summary>
        /// True on the last part of a block's report (and on every report that has only one). The parts that follow a
        /// mined part are built from the state it left, so the number of parts is not fixed in advance.
        /// </summary>
        [JsonProperty(Order = 13)] public bool Final { get; set; } = true;
        /// <summary>The stored signer set the signatures are checked against.</summary>
        [JsonProperty(Order = 14)] public long SignerEpoch { get; set; }
        [JsonProperty(Order = 15)] public List<BtcReportSignature>? Signatures { get; set; }
        /// <summary>
        /// Absent on a report. True on a rewind (transaction type VBTC_V2_BTC_REORG): the headers replace everything
        /// above <see cref="ReplaceAbove"/> although events of those blocks were already applied, and those events are
        /// taken back. Part of what is signed, so a signature for one can never serve as a signature for the other.
        /// </summary>
        [JsonProperty(Order = 16)] public bool? Rewind { get; set; }
        /// <summary>
        /// The hash of the Bitcoin block the report is about; on a quiet report, of the last block of its range.
        /// Absent on a header replacement and on a rewind, which are about headers they carry. Part of what is signed.
        ///
        /// Without it two kinds of report said nothing that tied them to one block: a last part that only closes a
        /// block (no events, no headers), and a quiet report whose range the attested headers already bury (no
        /// headers). Their signed text was the same for any block at that height, or for any range, so a signed one
        /// could be sent again while its epoch lasted: to close another block of the same height before its events
        /// were reported, or to pass over the next day of blocks unread (third pass, 14 October 2026).
        /// </summary>
        [JsonProperty(Order = 17)] public string? BlockHash { get; set; }

        /// <summary>Whether any field of a coinbase proof is present, in either form.</summary>
        [JsonIgnore] public bool CarriesCoinbaseProof =>
            CoinbaseTxHex != null || CoinbaseBranch != null || CoinbaseState != null || CoinbaseTailHex != null || CoinbaseBytes != null;

        internal static readonly JsonSerializerSettings Canonical = new()
        {
            NullValueHandling = NullValueHandling.Ignore,
            Formatting = Formatting.None,
            MissingMemberHandling = MissingMemberHandling.Error,
        };

        /// <summary>The length of an event's text inside a report's canonical text.</summary>
        internal static int CanonicalLength(BtcReportEvent ev) => JsonConvert.SerializeObject(ev, Canonical).Length;

        /// <summary>
        /// The one text form of this report: fields in a fixed order, absent fields omitted, signatures in address order.
        /// A report transaction's Data must be exactly this text, so one report has one transaction hash.
        /// </summary>
        public string ToCanonicalJson()
        {
            if (Signatures != null)
                Signatures = Signatures.OrderBy(s => s.ValidatorAddress, StringComparer.Ordinal).ToList();
            return JsonConvert.SerializeObject(this, Canonical);
        }

        /// <summary>
        /// The text encoding a report is hashed in: UTF-8 that refuses a lone UTF-16 surrogate instead of writing a
        /// replacement character for it, so that two texts never share one hash. For any other text the bytes are the
        /// same as <see cref="Encoding.UTF8"/>'s (neither writes a byte-order mark here).
        /// </summary>
        internal static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>
        /// What the validators sign: the SHA-256 of the canonical text without the signatures, lowercase hex. Throws
        /// when the text holds a lone surrogate; <see cref="TryParse"/> refuses such a text, so a parsed report never does.
        /// </summary>
        /// <summary>A copy sharing every field's value: <see cref="Hash"/> of it leaves the original as it is (a report held for many readers).</summary>
        internal BtcReport Copy() => (BtcReport)MemberwiseClone();

        public string Hash()
        {
            var held = Signatures;
            Signatures = null;
            try { return Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(JsonConvert.SerializeObject(this, Canonical)))).ToLowerInvariant(); }
            finally { Signatures = held; }
        }

        /// <summary>The message a validator signs for a report hash. It names the network, so a signature cannot be replayed on the other one.</summary>
        public static string SigningMessage(string reportHash) => $"VFX-BTC-REPORT-1|{BtcAttestRules.NetworkTag}|{reportHash}";

        /// <summary>Parses a report transaction's Data. False unless the text is exactly the canonical form of what it parses to.</summary>
        public static bool TryParse(string? data, out BtcReport? report, out string? reason)
        {
            report = null;
            reason = null;
            if (string.IsNullOrWhiteSpace(data)) { reason = "a Bitcoin report carries no data"; return false; }
            try { report = JsonConvert.DeserializeObject<BtcReport>(data, Canonical); }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { reason = $"the Bitcoin report does not parse: {ex.Message}"; return false; } // that one is this node's own, and the answer is kept
            if (report == null) { reason = "the Bitcoin report does not parse"; return false; }
            report.Headers ??= new List<string>();
            report.Events ??= new List<BtcReportEvent>();
            // An empty signature or header entry is refused here, not left to throw in the canonical form's sort.
            if (report.Signatures != null && report.Signatures.Any(s => s == null) || report.Headers.Any(h => h == null) || report.Events.Any(e => e == null))
            {
                report = null;
                reason = "the Bitcoin report has an empty entry";
                return false;
            }
            if (!string.Equals(report.ToCanonicalJson(), data, StringComparison.Ordinal))
            {
                report = null;
                reason = "the Bitcoin report is not in its canonical form";
                return false;
            }
            // Text that UTF-8 cannot carry (a lone surrogate) has no hash of its own. No field of a valid report holds one.
            try { StrictUtf8.GetByteCount(data); }
            catch (EncoderFallbackException)
            {
                report = null;
                reason = "the Bitcoin report is not valid text";
                return false;
            }
            return true;
        }
    }
}
