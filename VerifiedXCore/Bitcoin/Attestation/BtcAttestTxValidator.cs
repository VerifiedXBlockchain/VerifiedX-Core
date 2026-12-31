using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Admission and block-validation rules for the attestation transactions (plan sections 3.1 and 6). These
    /// transactions have no sender: their authority is the validator signatures inside the data. Everything here reads
    /// chain state only, so the mempool, the block builder and block validation always agree.
    /// </summary>
    public static class BtcAttestTxValidator
    {
        /// <summary>Builds the transaction that carries <paramref name="canonicalData"/> (a report's canonical text).</summary>
        public static Transaction Create(TransactionType type, string canonicalData, long? timestamp = null)
        {
            var tx = new Transaction
            {
                Timestamp = timestamp ?? TimeUtil.GetTime(),
                FromAddress = BtcAttestRules.SystemAddress,
                ToAddress = BtcAttestRules.SystemAddress,
                Amount = 0.0M, // one decimal place, like every transaction: the hash text survives a JSON round trip
                Fee = 0.0M,
                Nonce = 0,
                TransactionType = type,
                Data = canonicalData,
                Signature = BtcAttestRules.SignatureSentinel,
            };
            tx.Build();
            return tx;
        }

        /// <param name="height">The block's height in block validation; the height it would be mined at (tip + 1) at admission.</param>
        /// <param name="admission">True when the transaction is being judged for the mempool or for a block proposal,
        /// false in block validation. Only admission reads the mempool.</param>

        /// <summary>
        /// The most characters of Data a mempool and a proposal take for an attestation transaction in its canonical form
        /// (<see cref="FormRefusal"/>); null for a Bitcoin report, a rewind and a stalled report, which are up to
        /// BtcAttestRules.MaxReportTxBytes and take their room from the whole block (MempoolSizeUtility.TakenBeforeTheParts).
        /// Every other kind is taken within the priority lane's part:
        /// <list type="bullet">
        /// <item>finality votes: <see cref="MostCharsPerVote"/> for each vote it carries (a vote's text is at most 512
        /// characters, its signature about 140), and never more than Globals.FinalityTxMaxChars;</item>
        /// <item>a burn attestation: <see cref="MostCharsOfABurnClaim"/> for the claim and <see cref="MostCharsPerSeatSignature"/>
        /// for each seat's signature it carries;</item>
        /// <item>an exit control: 512 characters (a burn's hash, an action, a fee rate and one EVM signature);</item>
        /// <item>a payment booking: <see cref="MostBookingChars"/>;</item>
        /// <item>a vault re-key: <see cref="MostRekeyChars"/>, taken, as a report is, before the lanes' parts.</item>
        /// </list>
        /// Node-local: a block is judged as before.
        /// </summary>
        public static int? MostDataChars(Transaction tx)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            return tx.TransactionType switch
            {
                TransactionType.FINALITY_VOTES => MostDataCharsCarrying(tx.TransactionType, VerifiedXCore.Services.Finality.Parse(tx.Data, next)?.Count),
                TransactionType.VBTC_V2_BURN_ATTESTATION => MostDataCharsCarrying(tx.TransactionType, VerifiedXCore.Bitcoin.Services.BurnAttestations.Parse(tx.Data, next)?.Signatures.Count),
                _ => MostDataChars(tx.TransactionType),
            };
        }

        /// <summary>
        /// <see cref="MostDataChars(Transaction)"/> of a transaction of <paramref name="type"/> that carries <paramref name="carried"/>
        /// votes or seats' signatures as its Data reads (null: it does not read), for a caller that has read them already.
        /// </summary>
        private static int? MostDataCharsCarrying(TransactionType type, int? carried) => type switch
        {
            TransactionType.FINALITY_VOTES => Math.Min(Globals.FinalityTxMaxChars, 16 + (carried ?? 1) * MostCharsPerVote),
            TransactionType.VBTC_V2_BURN_ATTESTATION => MostCharsOfABurnClaim + (carried ?? 0) * MostCharsPerSeatSignature,
            _ => MostDataChars(type),
        };

        /// <summary>The most characters of Data for a kind whose most size does not depend on what it carries; see <see cref="MostDataChars(Transaction)"/>.</summary>
        public static int? MostDataChars(TransactionType type) => type switch
        {
            TransactionType.VBTC_V2_BTC_REPORT or TransactionType.VBTC_V2_BTC_REORG or TransactionType.VBTC_V2_BTC_STALLED_REPORT => null,
            TransactionType.VBTC_V2_VAULT_REKEY => MostRekeyChars,
            TransactionType.VBTC_V2_PAYMENT_BOOKED => MostBookingChars,
            TransactionType.VBTC_V2_BURN_ATTESTATION => MostCharsOfABurnClaim + 512 * MostCharsPerSeatSignature,
            TransactionType.FINALITY_VOTES => Globals.FinalityTxMaxChars,
            TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL => 512,
            _ => null,
        };

        /// <summary>
        /// A vault re-key: its key ceremony's proof for FrostDkgAttestation.MaxParticipants (512), each with its attestation
        /// (about 260 characters) and, for an S3C vault's move, its possession terms (about 230): 390,357 characters measured
        /// with the writers at 512, and room above it. Blocks hold every attestation transaction to BtcAttestRules.MaxReportTxBytes
        /// (512 KB); Globals.MaxVbtcVaultTxSizeBytes is a vault creation's and a vault transfer's, not a re-key's.
        /// </summary>
        public const int MostRekeyChars = 448 * 1024;
        /// <summary>
        /// A payment booking: the attestations of up to 512 holders of the vault's key (258 characters each measured; 344 of a
        /// 512-holder key were 89,887 characters with a small request) and the booked request, a transaction of up to 30 KB
        /// written inside the booking's text with its quotes escaped (about 36 KB): 168 KB, and room above it.
        /// </summary>
        public const int MostBookingChars = 192 * 1024;
        /// <summary>A finality vote in a votes transaction: its text (at most 512 characters), its signature and their field names.</summary>
        public const int MostCharsPerVote = 768;
        /// <summary>A burn attestation's claim, epoch and field names.</summary>
        public const int MostCharsOfABurnClaim = 768;
        /// <summary>A seat's address and signature in a burn attestation, with their field names.</summary>
        public const int MostCharsPerSeatSignature = 320;

        /// <summary>
        /// Why a mempool or a proposal does not take an attestation transaction in the form it has, or null: its Data is not
        /// exactly the text the kind's own writer gives for what it reads to, a signature it carries is not in its one spelling
        /// (SignatureSpelling.IsCanonical; in finality votes, one that reads as a signature, SignatureSpelling.IsMisspelt), or it
        /// is over its kind's size (<see cref="MostDataChars(Transaction)"/>). The writers:
        /// BurnAttestations.ToData, Finality.ToData, BtcWithdrawals.ExitControlData, BtcPaymentBooking.ToCanonicalJson with its
        /// request as BtcPaymentBooking.RequestText writes it, and a re-key's proof as FrostDkgAttestation.Encode writes it
        /// (FrostDkgAttestation.RekeyProofSpellingRefusal). Each is held here whatever the height; blocks hold some of them only
        /// from Globals.CanonicalReadsHeight or Globals.CanonicalSignatureHeight, and a block is judged as before.
        /// </summary>
        public static string? FormRefusal(Transaction tx, long height) =>
            FormRefusal(tx, height, tx?.Data != null && tx.TransactionType == TransactionType.FINALITY_VOTES ? VerifiedXCore.Services.Finality.Parse(tx.Data, height) : null);

        /// <summary>
        /// <see cref="FormRefusal(Transaction, long)"/>, with the votes of a votes transaction as Finality.Parse reads them at
        /// <paramref name="height"/> (null for any other kind), so that their one parse serves the form, the size and the kind's own rules.
        /// </summary>
        internal static string? FormRefusal(Transaction tx, long height, List<VerifiedXCore.Services.Finality.Carried>? votes)
        {
            if (tx?.Data == null || !BtcAttestTx.IsAttestationType(tx.TransactionType)) return null;
            static bool Spelled(string? signature) =>
                signature?.Split('.', 2) is { Length: 2 } halves && VerifiedXCore.Services.SignatureSpelling.IsCanonical(halves[0], halves[1]);
            int? carried = null;
            string? NotCanonical() => $"A {tx.TransactionType} transaction is taken only in the text its writer gives.";
            string? Unspelled() => $"A {tx.TransactionType} transaction is taken only with each signature in its one spelling.";
            switch (tx.TransactionType)
            {
                case TransactionType.VBTC_V2_BURN_ATTESTATION:
                    if (VerifiedXCore.Bitcoin.Services.BurnAttestations.Parse(tx.Data, height) is { } a)
                    {
                        if (!string.Equals(VerifiedXCore.Bitcoin.Services.BurnAttestations.ToData(a.Claim, a.Epoch, a.Signatures), tx.Data, StringComparison.Ordinal)) return NotCanonical();
                        // Every signature, whatever its seat: the attestation's own rule passes over a slashed seat's signature unchecked.
                        if (a.Signatures.Any(x => !Spelled(x.Signature))) return Unspelled();
                        carried = a.Signatures.Count;
                    }
                    break;
                case TransactionType.FINALITY_VOTES:
                    carried = votes?.Count;
                    // One carrying a signature too long to be one is refused by its kind's own rule, as a vote posted alone is.
                    if (votes?.Any(v => v.Signature.Length > VerifiedXCore.Services.BlockStaging.MaxAttestationSignatureChars) == true) return null;
                    if (votes != null)
                    {
                        var written = Newtonsoft.Json.JsonConvert.SerializeObject(new
                        {
                            Votes = votes.OrderBy(v => v.Vote.TargetEpoch).ThenBy(v => v.Vote.Voter, StringComparer.Ordinal).Select(v => new { v.Vote.Text, v.Signature }).ToList(),
                        });
                        if (!string.Equals(written, tx.Data, StringComparison.Ordinal)) return NotCanonical();
                        // Every vote's signature is checked by the votes' own rule, so only one that reads as a signature but is
                        // written otherwise is refused here; one that does not read is refused there as not the voter's.
                        if (votes.Any(v => VerifiedXCore.Services.SignatureSpelling.IsMisspelt(v.Signature))) return Unspelled();
                    }
                    break;
                case TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL:
                    if (BtcWithdrawals.ParseExitControl(tx.Data, height) is { } control && !string.Equals(BtcWithdrawals.ExitControlData(control), tx.Data, StringComparison.Ordinal))
                        return NotCanonical();
                    break;
                case TransactionType.VBTC_V2_PAYMENT_BOOKED:
                    if (BtcPaymentBooking.TryParse(tx.Data, out var booking, out _) && booking != null)
                    {
                        if (ConsensusData.TryRead(booking.Request, out var token, out _) && token is Newtonsoft.Json.Linq.JObject)
                        {
                            Transaction? request = null;
                            try { request = ConsensusData.ToObject<Transaction>(token); }
                            catch (Exception) { }
                            if (request != null && !string.Equals(BtcPaymentBooking.RequestText(request), booking.Request, StringComparison.Ordinal))
                                return "Payment booking refused: the booked request is not in its canonical form"; // as a block says it from Globals.CanonicalReadsHeight
                        }
                        // Every attestation, whatever its address: the booking's own rule passes over one of an address that holds no key.
                        if (booking.Attestations.Any(x => !Spelled(x.Signature))) return Unspelled();
                    }
                    break;
                case TransactionType.VBTC_V2_VAULT_REKEY:
                    if (BtcRekey.TryParse(tx.Data, out var rekey, out _) && rekey != null
                        && VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.ParseProof(rekey.DKGProof) is { } proof
                        && VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.RekeyProofSpellingRefusal(proof, rekey.DKGProof, proof.Round1Proofs != null) is { } spelling)
                        return $"Re-key refused: {spelling}"; // as a block says it from Globals.CanonicalReadsHeight
                    break;
            }
            // One that does not read at all is refused by its kind's own rules.
            if (MostDataCharsCarrying(tx.TransactionType, carried) is int most && tx.Data.Length > most)
                return $"A {tx.TransactionType} transaction carries at most {most} characters of data.";
            return null;
        }

        /// <summary>The envelope every attestation transaction has: no sender, no value, no fee, the sentinel signature. Null when it has it.</summary>
        internal static string? EnvelopeError(Transaction tx)
        {
            if (tx.FromAddress != BtcAttestRules.SystemAddress || tx.ToAddress != BtcAttestRules.SystemAddress)
                return $"A Bitcoin attestation transaction is from and to {BtcAttestRules.SystemAddress}.";
            if (tx.Amount != 0M || tx.Fee != 0M || tx.Nonce != 0)
                return "A Bitcoin attestation transaction carries no amount, no fee and nonce 0.";
            if (tx.Signature != BtcAttestRules.SignatureSentinel)
                return "A Bitcoin attestation transaction carries the attestation sentinel as its signature.";
            if (tx.UnlockTime != null)
                return "A Bitcoin attestation transaction has no unlock time.";
            return null;
        }

        public static async Task<(bool, string)> Verify(Transaction tx, long height, bool blockDownloads, bool admission = false, long? blockTimestamp = null)
        {
            if (!BtcAttestRules.Recording(height))
                return (false, "Bitcoin attestation transactions are not accepted before the recording height.");

            // ── The envelope: no sender, no value, no fee ────────────────────────────────────────────────────
            var envelopeError = EnvelopeError(tx);
            if (envelopeError != null)
                return (false, envelopeError);
            if (string.IsNullOrEmpty(tx.Data))
                return (false, "A Bitcoin attestation transaction carries data.");
            // Measured as a block carries it (with its height), as every other transaction is at admission: a copy admitted
            // just under the cap was over it in the producer's block.
            if (!TransactionValidatorService.VerifyTXSize(admission ? TransactionValidatorService.AsCarriedInABlock(tx) : tx, BtcAttestRules.MaxReportTxBytes))
                return (false, $"This transaction is too large. Max size allowed is {BtcAttestRules.MaxReportTxBytes / 1024} kb.");
            if (!string.Equals(tx.Hash, tx.GetHash(), StringComparison.Ordinal))
                return (false, "This transaction's hash is not the hash of its content.");
            // The votes a votes transaction carries, parsed once for its form, its size and its own rules below.
            var carriedVotes = tx.TransactionType == TransactionType.FINALITY_VOTES ? VerifiedXCore.Services.Finality.Parse(tx.Data, height) : null;
            // Into a mempool or a proposal only in its kind's canonical form and size; a block is judged as before.
            if (admission && FormRefusal(tx, height, carriedVotes) is { } form)
                return (false, form);

            var blockTime = admission ? null : LedgerIntegrityRules.BlockTime(height, blockTimestamp);
            if (blockTime != null)
            {
                if (LedgerIntegrityRules.TimestampOutsideItsBlock(tx, blockTime.Value))
                    return (false, LedgerIntegrityRules.TimestampOutsideItsBlockMessage);
            }
            else if (!blockDownloads)
            {
                if (await TransactionData.IsTxTimestampStale(tx, allowHistorical: false))
                    return (false, "The timestamp of this transaction is too old or too far in the future.");
            }

            // A report's transaction has no sender and its timestamp is anybody's to choose, and the mempool keeps the
            // earliest copy of a report. A copy timed at the far edge of what is still accepted would be the earliest,
            // push the honest copies out, and itself be too old to mine a second later. So a copy enters a mempool only
            // while it is fresh; one already held is judged as before (it was fresh when it came).
            if (admission && TooOldForPeers(tx, TimeUtil.GetTime()) && !HeldInMempool(tx))
                return (false, $"A Bitcoin attestation transaction is admitted within {MaxAgeAtAdmissionSeconds} seconds of its timestamp.");

            switch (tx.TransactionType)
            {
                case TransactionType.VBTC_V2_BTC_REPORT:
                {
                    if (!BtcReport.TryParse(tx.Data, out var report, out var parseReason) || report == null)
                        return (false, parseReason ?? "The Bitcoin report does not parse.");
                    if (admission && AdmissionSignatureShapeError(report) is { } shape)
                        return (false, $"Bitcoin report refused: {shape}");
                    // Any other copy of a report the mempool holds is refused before it is verified, whatever its
                    // timestamp: anyone can wrap a report waiting to be mined anew, and each copy's signatures cost a check.
                    if (admission && CopyInMempool(tx, report.Hash(), height))
                        return (false, "This Bitcoin report is already in the mempool.");
                    var outcome = BtcReportVerifier.Verify(report, height, tx.Timestamp);
                    if (!outcome.Ok)
                        return (false, $"Bitcoin report refused: {outcome.Error}");
                    return (true, "Transaction has been verified.");
                }
                case TransactionType.VBTC_V2_BTC_REORG:
                {
                    if (!BtcReport.TryParse(tx.Data, out var rewind, out var parseReason) || rewind == null)
                        return (false, parseReason ?? "The Bitcoin rewind does not parse.");
                    if (admission && AdmissionSignatureShapeError(rewind) is { } shape)
                        return (false, $"Bitcoin rewind refused: {shape}");
                    // A copy of a rewind the mempool holds is refused before it is verified, as a report's is: each copy
                    // cost a full check of its signatures and up to 500 headers.
                    if (admission && CopyInMempool(tx, rewind.Hash(), height))
                        return (false, "This Bitcoin rewind is already in the mempool.");
                    var outcome = BtcReportVerifier.VerifyRewind(rewind, height, tx.Timestamp);
                    if (!outcome.Ok)
                        return (false, $"Bitcoin rewind refused: {outcome.Error}");
                    return (true, "Transaction has been verified.");
                }
                case TransactionType.VBTC_V2_BTC_STALLED_REPORT:
                {
                    if (!BtcReport.TryParse(tx.Data, out var stalled, out var parseReason) || stalled == null)
                        return (false, parseReason ?? "The stalled Bitcoin report does not parse.");
                    // One copy of a stalled report waits in the mempool, as one of a report does; under the evidence rule one
                    // report of a block, replaced only by one bringing more signers with no credit yet (checked before it is verified).
                    if (admission && (BtcReportOutage.EvidenceRule(height) ? !HeldInMempool(tx) && StalledCoverInMempool(tx, stalled, height) : CopyInMempool(tx, stalled.Hash(), height)))
                        return (false, "This stalled Bitcoin report is already in the mempool.");
                    var refusal = BtcReportOutage.Refusal(stalled, height, tx.Timestamp);
                    if (refusal != null)
                        return (false, $"Stalled Bitcoin report refused: {refusal}");
                    return (true, "Transaction has been verified.");
                }
                case TransactionType.VBTC_V2_VAULT_REKEY:
                {
                    if (!BtcRekey.TryParse(tx.Data, out var rekey, out var parseReason) || rekey == null)
                        return (false, parseReason ?? "The re-key does not parse.");
                    // Refused before its ceremony proof is checked when a valid re-key of the vault is held: anyone can wrap
                    // a pending re-key anew, and each copy's proof costs a full check.
                    if (admission && RekeyInMempool(rekey.ContractUID, height, tx.Hash))
                        return (false, "A re-key of this vault is already in the mempool.");
                    var refusal = BtcVaultKeys.RekeyRefusal(rekey, tx.Timestamp, height, out _);
                    if (refusal != null)
                        return (false, $"Re-key refused: {refusal}");
                    return (true, "Transaction has been verified.");
                }
                case TransactionType.VBTC_V2_PAYMENT_BOOKED:
                {
                    if (!BtcPaymentBooking.TryParse(tx.Data, out var booking, out var parseReason) || booking == null)
                        return (false, parseReason ?? "The payment booking does not parse.");
                    // A copy of a held booking is refused before its signatures are checked, as a re-key's is.
                    if (admission && BookingInMempool(booking.PaymentId, tx.Hash))
                        return (false, "A booking of this payment is already in the mempool.");
                    var refusal = BtcPaymentBooking.Refusal(booking, height, out _, admission: admission);
                    if (refusal != null)
                        return (false, $"Payment booking refused: {refusal}");
                    // At admission, the smallest-position rule every block applies to the booking's debit.
                    if (admission && SameBlockDebitGuard.MinimumPositionRefusal(tx) is { } position)
                        return (false, position);
                    return (true, "Transaction has been verified.");
                }
                case TransactionType.VBTC_V2_BURN_ATTESTATION:
                {
                    var attested = VerifiedXCore.Bitcoin.Services.BurnAttestations.Parse(tx.Data, height);
                    // A copy of a held attestation is refused before its signatures are checked, as a report's is: anyone
                    // can wrap one waiting to be mined anew, and each copy carried a signature check per seat.
                    if (admission && attested != null && BurnAttestationInMempool(attested.Claim.BurnHash, attested.Claim.BurnType, tx.Hash))
                        return (false, "An attestation of this burn is already in the mempool.");
                    if (VerifiedXCore.Bitcoin.Services.BurnAttestations.Refusal(attested, height) is { } refusal)
                        return (false, $"Burn attestation refused: {refusal}");
                    return (true, "Transaction has been verified.");
                }
                case TransactionType.FINALITY_VOTES:
                {
                    var votes = carriedVotes;
                    // As a vote posted alone (FinalityVotePool.Receive): no signature is this long, and checking one takes longer the longer it is.
                    if (admission && votes?.Any(v => v.Signature.Length > VerifiedXCore.Services.BlockStaging.MaxAttestationSignatureChars) == true)
                        return (false, "Finality votes refused: a vote's signature is too long.");
                    // A vote already held is refused before any vote is checked, as a report's copy is: a held
                    // transaction's votes wrapped anew, or some of them, carried a signature check each.
                    if (admission && votes != null && FinalityVotesInMempool(votes, tx.Hash))
                        return (false, "A vote this transaction carries is already in the mempool.");
                    if (VerifiedXCore.Services.Finality.Refusal(votes, height, admission: admission) is { } refusal)
                        return (false, $"Finality votes refused: {refusal}");
                    return (true, "Transaction has been verified.");
                }
                case TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL:
                {
                    var control = BtcWithdrawals.ParseExitControl(tx.Data, height);
                    // One control of a burn waits in the mempool, and a cancellation beside a rate; a copy is refused before its signature is checked.
                    if (admission && control != null && BtcWithdrawals.ExitControlWaitsFor(control, tx.Hash))
                        return (false, "A control of this burn's exit is already in the mempool.");
                    if (BtcWithdrawals.ExitControlRefusal(control, height) is { } refusal)
                        return (false, $"Exit control refused: {refusal}");
                    return (true, "Transaction has been verified.");
                }
                default:
                    return (false, "This Bitcoin attestation transaction type is not enabled yet.");
            }
        }

        /// <summary>
        /// Reads what the look-ups for copies ask of a transaction as it comes to wait in this node, so that the next one of its
        /// kind to arrive parses no other (<see cref="WaitingKeys"/>). What a re-key or a stalled report is judged by on the
        /// state is read when it is asked.
        /// </summary>
        internal static void ReadAhead(Transaction tx)
        {
            try
            {
                switch (tx.TransactionType)
                {
                    case TransactionType.FINALITY_VOTES: CarriedVotes.Of(tx); break;
                    case TransactionType.VBTC_V2_BURN_ATTESTATION: AttestedBurns.Of(tx); break;
                    case TransactionType.VBTC_V2_PAYMENT_BOOKED: Booked.Of(tx); break;
                    case TransactionType.VBTC_V2_VAULT_REKEY: RekeyedVaults.Of(tx); break;
                    case TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL: BtcWithdrawals.ControlledBurns.Of(tx); break;
                    case TransactionType.VBTC_V2_BTC_REPORT or TransactionType.VBTC_V2_BTC_REORG: HeldReport(tx); break;
                }
            }
            catch { } // it is in the pool already: read when it is first asked
        }

        /// <summary>
        /// The first-copy rule, asked under <see cref="MempoolEvictionUtility.AdmitLock"/> right before a report or rewind is
        /// inserted (by every path that inserts one): why it is refused, or null. Changes nothing. Admission checks for a
        /// held copy before verifying too, to spare the signature checks, but two copies arriving together can both pass
        /// that check; here only one can.
        /// </summary>
        internal static string? FirstCopyRefusal(Transaction tx)
        {
            // One copy of a finality vote waits in the mempool, in whichever transaction came first.
            if (tx.TransactionType == TransactionType.FINALITY_VOTES)
                return VerifiedXCore.Services.Finality.Parse(tx.Data, (Globals.LastBlock?.Height ?? 0) + 1) is { } votes && FinalityVotesInMempool(votes, tx.Hash)
                    ? "A vote this transaction carries is already in the mempool." : null;
            // One control of a burn's exit waits in the mempool, as one attestation of a burn does, and a cancellation beside a rate.
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL)
                return BtcWithdrawals.ParseExitControl(tx.Data, (Globals.LastBlock?.Height ?? 0) + 1) is { } control && BtcWithdrawals.ExitControlWaitsFor(control, tx.Hash)
                    ? "A control of this burn's exit is already in the mempool." : null;
            // One attestation of a burn waits in the mempool: two copies arriving together both passed the check before it.
            if (tx.TransactionType == TransactionType.VBTC_V2_BURN_ATTESTATION)
                return VerifiedXCore.Bitcoin.Services.BurnAttestations.Parse(tx.Data, (Globals.LastBlock?.Height ?? 0) + 1) is { } burn
                    && BurnAttestationInMempool(burn.Claim.BurnHash, burn.Claim.BurnType, tx.Hash)
                    ? "An attestation of this burn is already in the mempool." : null;
            if (ReportHashOf(tx) is not { } reportHash)
                return null;
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (tx.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT && BtcReportOutage.EvidenceRule(next))
                return BtcReport.TryParse(tx.Data, out var stalled, out _) && stalled != null && StalledCoverInMempool(tx, stalled, next)
                    ? "This stalled Bitcoin report is already in the mempool." : null;
            if (CopyInMempool(tx, reportHash, next))
                return tx.TransactionType switch
                {
                    TransactionType.VBTC_V2_BTC_REPORT => "This Bitcoin report is already in the mempool.",
                    TransactionType.VBTC_V2_BTC_STALLED_REPORT => "This stalled Bitcoin report is already in the mempool.",
                    _ => "This Bitcoin rewind is already in the mempool.",
                };
            return null;
        }

        /// <summary>
        /// Takes out the other copies of the report or rewind <paramref name="tx"/> carries, once it is in the mempool:
        /// called under <see cref="MempoolEvictionUtility.AdmitLock"/> right after the insert, so a copy refused or not
        /// inserted takes nothing out.
        /// </summary>
        internal static void DropCopiesReplacedBy(Transaction tx)
        {
            if (ReportHashOf(tx) is not { } reportHash) return;
            if (tx.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT && BtcReportOutage.EvidenceRule((Globals.LastBlock?.Height ?? 0) + 1))
            {
                DropOtherStalledOfTheBlock(tx);
                return;
            }
            DropOtherCopies(tx, reportHash);
        }

        /// <summary>The covering (BtcReportOutage.CoverageKey) of a pooled stalled report on the state as it stands, or null.</summary>
        private static string? CoverOf(Transaction tx, AttestationMetaRow meta) =>
            BtcReport.TryParse(tx.Data, out var report, out _) && report != null ? BtcReportOutage.CoverageKey(meta, report) : null;

        /// <summary>
        /// Under the evidence rule: whether the mempool holds another stalled report of the same block that brings at least as
        /// many signers with no credit yet. Without signature checks, so a flood of variants of one block costs a node one
        /// full check each only while each brings more; the honest record, with most honest seats, is taken at once.
        /// </summary>
        private static bool StalledCoverInMempool(Transaction tx, BtcReport report, long height)
        {
            try
            {
                var meta = BtcAttestStore.GetMeta();
                if (meta == null) return false;
                var cover = BtcReportOutage.CoverageKey(meta, report);
                var brings = BtcReportOutage.FreshSignerCount(report, height);
                var pool = TransactionData.GetPool();
                foreach (var other in TransactionData.WaitingRows(pool, x => x.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT))
                {
                    if (string.Equals(other.Hash, tx.Hash, StringComparison.Ordinal)) continue;
                    if (HeldStalledReport(other, pool, height) is { } held && held.Cover == cover && held.Brings >= brings) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>What a held stalled report covers and the signers it brings with no credit yet; no cover for one that does not read.</summary>
        internal sealed record HeldStalledInfo(string? Cover, int Brings);

        /// <summary>The held stalled reports as read against the tip: what they cover and bring depends on the state.</summary>
        private static readonly PerTipCache<HeldStalledInfo> HeldStalledReports = new();
        /// <summary>Tests only: how often a held stalled report was parsed for them.</summary>
        internal static long HeldStalledReadsForTests;

        private static HeldStalledInfo? HeldStalledReport(TransactionData.WaitingRow row, LiteDB.ILiteCollection<Transaction> pool, long height)
        {
            var key = $"{row.Hash}|{height}";
            if (HeldStalledReports.Get(key, out var readAt) is { } known) return known;
            if (BtcAttestStore.GetMeta() is not { } meta || pool.FindById(row.Id) is not { } held) return null;
            Interlocked.Increment(ref HeldStalledReadsForTests);
            var info = BtcReport.TryParse(held.Data, out var report, out _) && report != null
                ? new HeldStalledInfo(BtcReportOutage.CoverageKey(meta, report), BtcReportOutage.FreshSignerCount(report, height)) : new HeldStalledInfo(null, 0);
            HeldStalledReports.Put(key, info, readAt);
            return info;
        }

        /// <summary>Takes out the other stalled reports of the same block once one that brings more is in the mempool.</summary>
        private static void DropOtherStalledOfTheBlock(Transaction tx)
        {
            try
            {
                var meta = BtcAttestStore.GetMeta();
                if (meta == null || CoverOf(tx, meta) is not { } cover) return;
                var pool = TransactionData.GetPool();
                var next = (Globals.LastBlock?.Height ?? 0) + 1;
                foreach (var other in TransactionData.WaitingRows(pool, x => x.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT))
                    if (!string.Equals(other.Hash, tx.Hash, StringComparison.Ordinal) && HeldStalledReport(other, pool, next)?.Cover == cover)
                        pool.DeleteManySafe(x => x.Hash == other.Hash);
            }
            catch { }
        }

        /// <summary>The hash of the report or rewind <paramref name="tx"/> carries; null for any other transaction.</summary>
        private static string? ReportHashOf(Transaction tx)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_BTC_REPORT && tx.TransactionType != TransactionType.VBTC_V2_BTC_REORG
                && tx.TransactionType != TransactionType.VBTC_V2_BTC_STALLED_REPORT)
                return null;
            if (!BtcReport.TryParse(tx.Data, out var report, out _) || report == null)
                return null; // refused by its verification, which every path ran first
            return report.Hash();
        }

        /// <summary>
        /// A report carries no fee and no sender signature, and the same signed report can be wrapped in any number of
        /// transactions (another timestamp, another choice among the signatures). The mempool keeps one per report: the
        /// first it took. Any copy is as good as another (each was verified, and a block may carry any of them), so a
        /// later copy, however it is timed, is refused before its signatures are checked. When a copy is admitted the
        /// other copies of the same report still held (only ones that no longer carry enough signers of a current epoch
        /// can be there) are taken out. A mempool rule only: block validation never reads the mempool.
        /// </summary>
        private static void DropOtherCopies(Transaction tx, string reportHash)
        {
            try
            {
                var type = tx.TransactionType;
                var pool = TransactionData.GetPool();
                foreach (var other in TransactionData.WaitingRows(pool, x => x.TransactionType == type))
                {
                    if (string.Equals(other.Hash, tx.Hash, StringComparison.Ordinal)) continue;
                    if (HeldReport(other, pool)?.ReportHash == reportHash)
                        pool.DeleteManySafe(x => x.Hash == other.Hash);
                }
            }
            catch { }
        }

        /// <summary>
        /// At admission, a report or rewind carries its signatures as its builders write them
        /// (<see cref="BtcReportService.Assemble"/>): each in its one spelling, and no more of them than the quorum of its
        /// epoch. Other spellings verify too (before <see cref="Globals.CanonicalSignatureHeight"/>), so anyone could
        /// lengthen a pending report without changing its hash, and extra signatures cost every node a check each.
        /// A mempool rule only: what a block may carry is unchanged. Null when the shape is right, or when the epoch has
        /// no signer set (the verifier refuses that).
        /// </summary>
        internal static string? AdmissionSignatureShapeError(BtcReport report)
        {
            var signatures = report.Signatures ?? new List<BtcReportSignature>();
            var set = BtcAttestStore.SignerSet(report.SignerEpoch);
            if (set == null) return null;
            if (signatures.Count > BtcAttestRules.RequiredSignatures(set.Addresses.Count))
                return "it carries more signatures than its epoch's quorum";
            foreach (var s in signatures)
            {
                var halves = s?.Signature?.Split('.', 2);
                if (halves == null || halves.Length != 2 || !SignatureSpelling.IsCanonical(halves[0], halves[1]))
                    return "a signature is not in its one spelling";
            }
            return null;
        }

        /// <summary>What a held report transaction says, read once: its report hash, epoch and distinct signers.</summary>
        internal sealed record HeldReportInfo(string ReportHash, long SignerEpoch, string[] Signers);

        /// <summary>
        /// Held reports, by transaction hash. A held transaction's hash was checked against its content when it was
        /// admitted, so an entry never goes stale. Every incoming report used to parse and hash every held one (up to
        /// 512 KiB each) before anything else was checked.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HeldReportInfo?> HeldReports = new(StringComparer.Ordinal);
        private const int MaxHeldReportEntries = 256;

        /// <summary>What the held report of <paramref name="row"/> says: the report is read whole only the first time.</summary>
        internal static HeldReportInfo? HeldReport(TransactionData.WaitingRow row, LiteDB.ILiteCollection<Transaction> pool)
        {
            if (string.IsNullOrEmpty(row.Hash)) return null;
            if (HeldReports.TryGetValue(row.Hash, out var known)) return known;
            return pool.FindById(row.Id) is { } held ? HeldReport(held) : null;
        }

        internal static HeldReportInfo? HeldReport(Transaction held)
        {
            if (string.IsNullOrEmpty(held.Hash)) return null;
            if (HeldReports.TryGetValue(held.Hash, out var known)) return known;
            HeldReportInfo? info = null;
            if (BtcReport.TryParse(held.Data, out var report, out _) && report != null)
                info = new HeldReportInfo(report.Hash(), report.SignerEpoch,
                    (report.Signatures ?? new List<BtcReportSignature>()).Select(s => s.ValidatorAddress).Where(a => a != null).Distinct(StringComparer.Ordinal).ToArray());
            if (HeldReports.Count >= MaxHeldReportEntries) HeldReports.Clear();
            HeldReports[held.Hash] = info;
            return info;
        }

        /// <summary>
        /// Whether a re-key of this vault (any one: several leaders may have finished a ceremony) is already waiting in
        /// this node's mempool. The first kept is the one mined; a later one would be refused in its block anyway.
        /// A held one counts only while it is still valid at <paramref name="height"/> (the height it would be mined
        /// at): one that became invalid while it waited cannot be mined, and must not hold a good one out.
        /// </summary>
        public static bool RekeyInMempool(string vaultUid, long height, string? exceptHash = null)
        {
            try
            {
                // Those of this vault alone are read whole.
                var pool = TransactionData.GetPool();
                foreach (var held in TransactionData.WholeRows(pool, RekeyedVaults.Naming(TransactionType.VBTC_V2_VAULT_REKEY, vaultUid, exceptHash)))
                    if (BtcRekey.TryParse(held.Data, out var other, out _) && other != null && HeldRekeyStands(held, other, height))
                        return true;
            }
            catch { }
            return false;
        }

        /// <summary>The vault each waiting re-key is of.</summary>
        internal static readonly WaitingKeys RekeyedVaults = new(static (tx, _) =>
            BtcRekey.TryParse(tx.Data, out var held, out var _) && held?.ContractUID is { } vault ? new[] { vault } : null);

        /// <summary>
        /// Whether a held re-key is valid at <paramref name="height"/>, its ceremony proof checked once for each tip it is
        /// asked at, also by copies asking at the same moment: every re-key of the vault that arrives while it is held asks.
        /// The verdicts are dropped when the tip changes (a new block, or one taken back), as the state they were read from
        /// does; while the tip's state is not applied in full (the tip moves before its block's state is applied) the
        /// held re-key is judged afresh and nothing is kept. Nor is a verdict met with a fault of this node (a store that had no
        /// room, a read that failed): that one is asked again.
        /// </summary>
        private static bool HeldRekeyStands(Transaction held, BtcRekey rekey, long height)
        {
            // The ceremony time reads only the transaction and the height: judged every time. The rest (the proof) is kept.
            if (BtcVaultKeys.CeremonyTimeRefusal(rekey, held.Timestamp, height) != null) return false;
            bool Judge() => BtcVaultKeys.Refusal(rekey, height, out _) == null;
            var tip = Globals.LastBlock;
            if (tip == null || VerifiedXCore.Data.StateData.StateAppliedThrough != tip.Height)
                return Judge();
            HeldRekeyVerdicts verdicts;
            // Callers that arrive together after the tip moves renew the verdicts once and share them.
            lock (HeldRekeyVerdictsLock)
            {
                verdicts = _heldRekeyVerdicts;
                if (!ReferenceEquals(verdicts.Tip, tip) || verdicts.Stands.Count >= MaxHeldRekeyVerdicts)
                {
                    BeforeHeldRekeyVerdictsRenewedForTests?.Invoke();
                    _heldRekeyVerdicts = verdicts = new HeldRekeyVerdicts(tip);
                }
            }
            var key = $"{held.Hash}|{height}";
            return verdicts.Stands.GetOrAdd(key, _ => new Lazy<bool>(() =>
            {
                using var watch = NodeStateFaultException.Watching();
                var judged = false;
                try
                {
                    var stands = Judge();
                    judged = watch.Seen == null;
                    return stands;
                }
                finally { if (!judged) verdicts.Stands.TryRemove(key, out var _); }
            }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        }

        private sealed record HeldRekeyVerdicts(Block? Tip)
        {
            public System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<bool>> Stands { get; } = new(StringComparer.Ordinal);
        }

        private static HeldRekeyVerdicts _heldRekeyVerdicts = new(null);
        private static readonly object HeldRekeyVerdictsLock = new();
        internal static Action? BeforeHeldRekeyVerdictsRenewedForTests;
        private const int MaxHeldRekeyVerdicts = 256;

        /// <summary>Whether an attestation of this burn and kind is already waiting in this node's mempool: one is mined per burn.</summary>
        public static bool BurnAttestationInMempool(string burnHash, string burnType, string? exceptHash = null)
        {
            try
            {
                return AttestedBurns.Naming(TransactionType.VBTC_V2_BURN_ATTESTATION, AttestedBurnKey(burnHash, burnType), exceptHash).Any();
            }
            catch { }
            return false;
        }

        private static string AttestedBurnKey(string? burnHash, string? burnType) => $"{ConsensusMessageFormatter.NormalizeHash((burnHash ?? "").Trim())}|{burnType}";

        /// <summary>The burn and kind each waiting attestation is of.</summary>
        internal static readonly WaitingKeys AttestedBurns = new(static (tx, height) =>
            VerifiedXCore.Bitcoin.Services.BurnAttestations.Parse(tx.Data, height) is { } held ? new[] { AttestedBurnKey(held.Claim.BurnHash, held.Claim.BurnType) } : null);

        /// <summary>Every vote (target epoch and voter) waiting in this node's mempool.</summary>
        public static HashSet<string> FinalityVoteKeysInMempool()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var pool = TransactionData.GetPool();
                foreach (var held in TransactionData.WaitingRows(pool, x => x.TransactionType == TransactionType.FINALITY_VOTES))
                    keys.UnionWith(CarriedVotes.Of(held, pool));
            }
            catch { }
            return keys;
        }

        /// <summary>Whether a vote (voter and target) of <paramref name="votes"/> is already waiting in this node's mempool in another transaction.</summary>
        public static bool FinalityVotesInMempool(List<VerifiedXCore.Services.Finality.Carried> votes, string? exceptHash = null)
        {
            try
            {
                return CarriedVotes.Naming(TransactionType.FINALITY_VOTES, votes.Select(VoteKey).ToHashSet(StringComparer.Ordinal), exceptHash).Any();
            }
            catch { }
            return false;
        }

        private static string VoteKey(VerifiedXCore.Services.Finality.Carried vote) => $"{vote.Vote.TargetEpoch}|{vote.Vote.Voter}";

        /// <summary>The votes (target epoch and voter) each waiting votes transaction carries.</summary>
        internal static readonly WaitingKeys CarriedVotes = new(static (tx, height) => VerifiedXCore.Services.Finality.Parse(tx.Data, height)?.Select(VoteKey));

        /// <summary>Whether a booking of this payment is already waiting in this node's mempool: one payment books one request.</summary>
        public static bool BookingInMempool(string paymentId, string? exceptHash = null)
        {
            try
            {
                return Booked.Naming(TransactionType.VBTC_V2_PAYMENT_BOOKED, $"payment|{paymentId}", exceptHash).Any();
            }
            catch { }
            return false;
        }

        /// <summary>The payment each waiting booking books, and the request's part it books it to.</summary>
        internal static readonly WaitingKeys Booked = new(static (tx, _) => BtcPaymentBooking.TryParse(tx.Data, out var held, out var _) && held != null
            ? new[] { $"payment|{held.PaymentId}", $"request|{BtcPaymentBooking.RequestHashOf(held)}|{held.ContractUID}" } : null);

        /// <summary>Whether a booking of this request's part on the vault is already waiting in this node's mempool.</summary>
        public static bool BookingOfRequestInMempool(string requestHash, string scUID)
        {
            try
            {
                return Booked.Naming(TransactionType.VBTC_V2_PAYMENT_BOOKED, $"request|{requestHash}|{scUID}").Any();
            }
            catch { }
            return false;
        }

        /// <summary>How old a report's transaction may be when a mempool first takes it, in seconds.</summary>
        public const int MaxAgeAtAdmissionSeconds = 120;

        /// <summary>
        /// Whether a mempool that does not hold this transaction yet refuses it for its age at <paramref name="nowUnix"/>: an
        /// attestation transaction older than <see cref="MaxAgeAtAdmissionSeconds"/>. Admission and the mempool's re-sends
        /// read the same rule, so a node does not send its peers what they refuse.
        /// </summary>
        public static bool TooOldForPeers(Transaction tx, long nowUnix) =>
            BtcAttestTx.IsAttestationType(tx.TransactionType) && tx.Timestamp < nowUnix - MaxAgeAtAdmissionSeconds;

        private static bool HeldInMempool(Transaction tx)
        {
            try { return TransactionData.GetPool().Exists(x => x.Hash == tx.Hash); }
            catch { return false; }
        }

        /// <summary>Whether a copy of this report (or rewind) is waiting in this node's mempool.</summary>
        public static bool ReportInMempool(string reportHash)
        {
            try
            {
                var pool = TransactionData.GetPool();
                foreach (var held in TransactionData.WaitingRows(pool, x => x.TransactionType == TransactionType.VBTC_V2_BTC_REPORT || x.TransactionType == TransactionType.VBTC_V2_BTC_REORG))
                    if (HeldReport(held, pool)?.ReportHash == reportHash)
                        return true;
            }
            catch { }
            return false;
        }


        /// <summary>Without checking signatures: enough distinct signers of the report's epoch (which must still count) for the copy to stand.</summary>
        private static bool CarriesEnoughSigners(HeldReportInfo held, long height)
        {
            if (held.SignerEpoch < BtcAttestRules.EpochOf(height) - 1) return false;
            var set = BtcAttestStore.SignerSet(held.SignerEpoch);
            if (set == null) return false;
            var members = new HashSet<string>(set.Addresses, StringComparer.Ordinal);
            members.ExceptWith(VerifiedXCore.Services.ValidatorBond.SlashedAmong(set.Addresses, height)); // a slashed signer counts for nothing
            return held.Signers.Count(members.Contains) >= BtcAttestRules.RequiredSignatures(set.Addresses.Count);
        }

        /// <summary>
        /// Whether the mempool holds another copy of this report that still stands (its signatures were verified when it
        /// was taken in, and enough of its signers still count), whatever its timestamp.
        /// </summary>
        private static bool CopyInMempool(Transaction tx, string reportHash, long height)
        {
            try
            {
                var type = tx.TransactionType;
                var pool = TransactionData.GetPool();
                foreach (var other in TransactionData.WaitingRows(pool, x => x.TransactionType == type))
                {
                    if (string.Equals(other.Hash, tx.Hash, StringComparison.Ordinal)) continue;
                    var held = HeldReport(other, pool);
                    // A stalled report carries fewer signatures than its quorum by its nature: any held copy of it counts.
                    if (held != null && held.ReportHash == reportHash
                        && (type == TransactionType.VBTC_V2_BTC_STALLED_REPORT || CarriesEnoughSigners(held, height)))
                        return true;
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// What a block may carry of these transactions. A report is verified against the state before the block; two reports
    /// in one block would each be valid on their own and the second could find the first has moved the state under it.
    /// One report per block keeps "valid when validated" equal to "valid when applied" (a Bitcoin block arrives every
    /// ten minutes, a VFX block every twelve seconds).
    /// </summary>
    public static class BtcAttestBlockRules
    {
        public sealed class State
        {
            public string? ReportHash;
            /// <summary>The withdrawals a fee bump of this block has already raised.</summary>
            public readonly HashSet<string> BumpedWithdrawals = new(StringComparer.Ordinal);
            /// <summary>The vaults a re-key of this block has already moved.</summary>
            public readonly HashSet<string> RekeyedVaults = new(StringComparer.Ordinal);
            public readonly HashSet<string> BookedPayments = new(StringComparer.Ordinal);
            /// <summary>Each vault part of a withdrawal request the block mines or books ("request hash|vault").</summary>
            public readonly HashSet<string> RequestParts = new(StringComparer.Ordinal);
            /// <summary>The burns a burn attestation of this block attests ("hash|kind").</summary>
            public readonly HashSet<string> AttestedBurns = new(StringComparer.Ordinal);
            /// <summary>The finality votes this block carries ("target epoch|voter").</summary>
            public readonly HashSet<string> FinalityVotes = new(StringComparer.Ordinal);
            /// <summary>The S3C vaults a move request or re-key of this block names, each with its owner before the block.</summary>
            public readonly Dictionary<string, string> MovingVaults = new(StringComparer.Ordinal);
            /// <summary>The contracts a transaction of this block may give a new owner.</summary>
            public readonly HashSet<string> OwnerChangedContracts = new(StringComparer.Ordinal);
            /// <summary>The addresses a reserve callback or recovery of this block may move contracts away from.</summary>
            public readonly HashSet<string> OwnersMovingAway = new(StringComparer.Ordinal);
            /// <summary>The burns a holder's exit control of this block names.</summary>
            public readonly HashSet<string> ControlledBurns = new(StringComparer.Ordinal);
            /// <summary>The burns an exit to Bitcoin of this block redeems.</summary>
            public readonly HashSet<string> ExitedBurns = new(StringComparer.Ordinal);
        }

        public const string OneReportReason = "A block carries at most one Bitcoin report or rewind.";
        public const string OneBumpReason = "A block carries at most one fee bump for a withdrawal.";
        public const string OneMoveReason = "A block carries at most one move request or re-key for a vault.";
        public const string OneRekeyReason = "A block carries at most one re-key for a vault.";
        public const string OneBurnAttestationReason = "A block carries at most one attestation of a burn.";
        public const string OneFinalityVoteReason = "A block carries a voter's vote for a checkpoint at most once.";
        public const string OneBookingReason = "A block books a payment at most once.";
        public const string RequestOnceReason = "A block mines or books a withdrawal request's part on a vault at most once.";
        public const string MoveAndOwnerChangeReason = "A block does not carry an S3C vault's move request or re-key beside a change of its owner, or the start of one.";
        public const string ExitControlOnceReason = "A block carries at most one control of a burn's exit, and none beside the burn's exit itself.";

        /// <summary>
        /// What a transaction may change of who owns contracts within its block, as block apply runs it: one contract's owner (a
        /// Transfer() or TokenContractOwnerChange() call, or a sale's completion), or one contract's start of changing hands (a
        /// sale's start, which names its next owner and locks it: an S3C vault's move and re-key are refused from then), or every
        /// contract of an address (a reserve account's callback or recovery). Both null for any other transaction.
        /// </summary>
        internal static (string? Contract, string? AllOf) OwnerChangeOf(Transaction tx, long height)
        {
            try
            {
                if (tx.TransactionType == TransactionType.RESERVE)
                {
                    var function = (string?)ConsensusData.ParseObjectNoDates(tx.Data, height)["Function"];
                    return function is "CallBack()" or "Recover()" ? (null, tx.FromAddress) : (null, null);
                }
                if (tx.TransactionType == TransactionType.NFT_SALE)
                {
                    var data = ConsensusData.ParseObjectNoDates(tx.Data, height);
                    var function = (string?)data["Function"];
                    return function is "Sale_Complete()" or "M_Sale_Complete()" or "Sale_Start()" or "M_Sale_Start()"
                        ? (Vault(data["ContractUID"]?.ToObject<string?>()), null) : (null, null);
                }
                // From OwnerChangeTypesHeight only in a transaction whose functions block apply runs: the same text in a plain
                // payment's Data changes nothing.
                if (height >= Globals.OwnerChangeTypesHeight && !LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType)) return (null, null);
                var (called, contract) = LedgerIntegrityRules.DispatchedCall(tx.Data, height);
                return called is "Transfer()" or "TokenContractOwnerChange()" && !string.IsNullOrEmpty(contract) ? (Vault(contract), null) : (null, null);
            }
            // A transaction whose data does not read changes no owner when applied.
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { return (null, null); }
        }

        /// <summary>
        /// The same holds for fee bumps of one withdrawal: each is judged against the withdrawal's newest transaction
        /// before the block, and the second would find the first has replaced it.
        /// </summary>
        public static (bool Ok, string Reason) TryRegister(Transaction tx, State state)
        {
            // From the S3C vault move height, an S3C vault's move request or re-key is judged against its owner before the block
            // (the move's owner, the proof's), and a change of that owner applied first in the block made the re-key apply as
            // refused: accepted by validation, its key never recorded. The two do not share a block; the first in it stays.
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (BtcVaultKeys.MoveActive(next))
            {
                var moving = tx.TransactionType == TransactionType.VBTC_V2_S3C_VAULT_MOVE ? BtcVaultKeys.MoveVaultOf(tx)
                    : tx.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY && BtcRekey.TryParse(tx.Data, out var r, out _) && r != null ? r.ContractUID : null;
                VerifiedXCore.Bitcoin.Services.VBTCChainView.Vault? vault = null;
                if (!string.IsNullOrEmpty(moving))
                    using (VerifiedXCore.Services.ContractClock.ForBlock(null, next)) // read as the block's: who validates it has closed the transaction's own clock
                        vault = VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(moving);
                if (vault?.Feature.IsS3C == true)
                {
                    var uid = Vault(moving!);
                    if (state.OwnerChangedContracts.Contains(uid) || state.OwnersMovingAway.Contains(vault.OwnerAddress ?? ""))
                        return (false, MoveAndOwnerChangeReason);
                    state.MovingVaults[uid] = vault.OwnerAddress ?? "";
                }
                else
                {
                    var (contract, allOf) = OwnerChangeOf(tx, next);
                    if (contract != null)
                    {
                        if (state.MovingVaults.ContainsKey(contract)) return (false, MoveAndOwnerChangeReason);
                        state.OwnerChangedContracts.Add(contract);
                    }
                    if (!string.IsNullOrEmpty(allOf))
                    {
                        if (state.MovingVaults.ContainsValue(allOf)) return (false, MoveAndOwnerChangeReason);
                        state.OwnersMovingAway.Add(allOf);
                    }
                }
            }
            // Each control is judged against the burn's exit and controls before the block: a second, or the burn's exit beside it,
            // would find what the first changed (a cancelled burn's exit is refused; a rate below one just asked for).
            if (BtcWithdrawals.ExitControlActive(next))
            {
                string BurnOf(string id) => VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.NormalizeBurn(
                    next >= Globals.ExitFeeWorkHeight ? VerifiedXCore.Bitcoin.Services.BaseBridgeService.CanonicalBurnId(id) ?? id : id);
                if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL)
                {
                    var burn = BurnOf(BtcWithdrawals.ParseExitControl(tx.Data, next)?.BurnHash ?? tx.Hash);
                    return !state.ExitedBurns.Contains(burn) && state.ControlledBurns.Add(burn) ? (true, "") : (false, ExitControlOnceReason);
                }
                if (BtcWithdrawals.ExitBurnOf(tx) is { Length: > 0 } exited)
                {
                    if (next >= Globals.ExitFeeWorkHeight) exited = BurnOf(exited);
                    if (state.ControlledBurns.Contains(exited)) return (false, ExitControlOnceReason);
                    state.ExitedBurns.Add(exited);
                }
            }
            // Each votes transaction is judged against a state without this block's other votes: a voter and target once a block.
            if (tx.TransactionType == TransactionType.FINALITY_VOTES)
            {
                var votes = VerifiedXCore.Services.Finality.Parse(tx.Data, (Globals.LastBlock?.Height ?? 0) + 1);
                if (votes == null) return (true, "");
                var keys = votes.Select(v => $"{v.Vote.TargetEpoch}|{v.Vote.Voter}").ToList();
                if (keys.Any(state.FinalityVotes.Contains)) return (false, OneFinalityVoteReason);
                foreach (var k in keys) state.FinalityVotes.Add(k);
                return (true, "");
            }
            // Each attestation is judged against a state with no row for its burn; a second would record nothing.
            if (tx.TransactionType == TransactionType.VBTC_V2_BURN_ATTESTATION)
            {
                var attested = VerifiedXCore.Bitcoin.Services.BurnAttestations.Parse(tx.Data, (Globals.LastBlock?.Height ?? 0) + 1);
                var key = attested == null ? tx.Hash : $"{ConsensusMessageFormatter.NormalizeHash(attested.Claim.BurnHash.Trim())}|{attested.Claim.BurnType}";
                return state.AttestedBurns.Add(key ?? "") ? (true, "") : (false, OneBurnAttestationReason);
            }
            if (tx.TransactionType == TransactionType.VBTC_V2_COIN_PIN)
            {
                var bumped = BtcWithdrawals.FeeBumpRef(tx);
                return bumped == null || state.BumpedWithdrawals.Add(bumped) ? (true, "") : (false, OneBumpReason);
            }
            // A move request is judged against the vault's key before the block, as a re-key is: a second, or a re-key of
            // the same vault in the same block, would find the key the first one changed (a new set would refuse a re-key
            // made for the old one). One of either a vault a block.
            if (tx.TransactionType == TransactionType.VBTC_V2_S3C_VAULT_MOVE)
            {
                var moved = BtcVaultKeys.MoveVaultOf(tx) ?? tx.Hash;
                return state.RekeyedVaults.Add(moved) ? (true, "") : (false, OneMoveReason);
            }
            // Each re-key is judged against the vault's key before the block; a second would find it replaced.
            if (tx.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY)
            {
                var vault = BtcRekey.TryParse(tx.Data, out var rekey, out _) && rekey != null ? rekey.ContractUID : tx.Hash;
                return state.RekeyedVaults.Add(vault) ? (true, "") : (false, OneRekeyReason);
            }
            // Each booking is judged against the payment before the block; a second for one payment would find it taken. Nor
            // does a block book a request and mine it too: each is judged against a state with no row for it, and the two would
            // debit its requester twice for one payment.
            if (tx.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED)
            {
                if (!BtcPaymentBooking.TryParse(tx.Data, out var booking, out _) || booking == null)
                    return state.BookedPayments.Add(tx.Hash) ? (true, "") : (false, OneBookingReason);
                if (state.BookedPayments.Contains(booking.PaymentId)) return (false, OneBookingReason);
                var part = $"{BtcPaymentBooking.RequestHashOf(booking)}|{Vault(booking.ContractUID)}";
                if (state.RequestParts.Contains(part)) return (false, RequestOnceReason);
                state.BookedPayments.Add(booking.PaymentId);
                state.RequestParts.Add(part);
                return (true, "");
            }
            if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST)
            {
                var parts = VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx).Select(o => $"{tx.Hash}|{Vault(o.ScUid)}").Distinct(StringComparer.Ordinal).ToList();
                if (parts.Any(state.RequestParts.Contains)) return (false, RequestOnceReason);
                foreach (var part in parts) state.RequestParts.Add(part);
                return (true, "");
            }
            // A rewind takes the report's place in a block, and so does a stalled report: each is judged against the state before the block.
            if (tx.TransactionType != TransactionType.VBTC_V2_BTC_REPORT && tx.TransactionType != TransactionType.VBTC_V2_BTC_REORG
                && tx.TransactionType != TransactionType.VBTC_V2_BTC_STALLED_REPORT) return (true, "");
            if (state.ReportHash != null) return (false, OneReportReason);
            state.ReportHash = tx.Hash;
            return (true, "");
        }

        /// <summary>
        /// Block building: the first report and the first fee bump of each withdrawal stay; later ones wait in the mempool
        /// for the next block, and so do their sender's later transactions, so the proposal has no nonce gap (as the other
        /// builder filters do; reports and re-keys have no sender).
        /// </summary>
        /// <summary>A vault's UID as state holds it, however a transaction spells it.</summary>
        private static string Vault(string? uid) =>
            string.IsNullOrEmpty(uid) ? "" : SmartContractStateTrei.GetSmartContractHeader(uid)?.SmartContractUID ?? uid;

        public static List<Transaction> KeepOnePerBlock(List<Transaction> approved)
        {
            var state = new State();
            var blockedSenders = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<Transaction>();
            foreach (var tx in approved)
            {
                // Reports, rewinds and re-keys share one system name and carry no nonce: one held back says nothing of the others.
                // Nor do private transactions (Privacy.PrivateTransactionTypes.CutSender).
                var hasSender = !string.IsNullOrEmpty(Privacy.PrivateTransactionTypes.CutSender(tx)) && !BtcAttestTx.IsAttestationType(tx.TransactionType);
                if (hasSender && blockedSenders.Contains(tx.FromAddress)) continue;
                bool fits;
                try { fits = TryRegister(tx, state).Ok; }
                catch (Exception ex) when (VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { fits = false; } // this node cannot tell now: it waits, and does not cost the block
                if (fits) result.Add(tx);
                else if (hasSender) blockedSenders.Add(tx.FromAddress);
            }
            return result;
        }
    }
}
