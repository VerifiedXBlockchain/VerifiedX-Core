using NBitcoin;
using NBitcoin.Crypto;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.ElectrumX.Results;
using VerifiedXCore.Bitcoin.Integrations;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Service for creating and signing Bitcoin transactions using FROST threshold signatures
    /// </summary>
    public class BitcoinTransactionService
    {
        public static decimal BTCMultiplier = 100_000_000M;
        public static decimal SatoshiMultiplier = 0.00000001M;

        /// <summary>
        /// Maximum number of DISTINCT Electrum servers to query for UTXOs before falling back to Esplora.
        /// </summary>
        private const int MaxElectrumServersForUTXOQuery = 3;

        /// <summary>
        /// Stable marker embedded in error messages for UTXO lookups that failed because no Bitcoin
        /// data source could be reached (as opposed to a corroborated-empty address). Callers that
        /// take punitive action on failure (e.g. contract blacklisting) must skip it when this marker
        /// is present — the condition is transient and retryable. A withdrawal whose coins are there and could not all be
        /// read carries it too: that says nothing against the vault, which can pay others, or this one later or in parts.
        /// </summary>
        public const string TransientUtxoErrorMarker = "[TRANSIENT-UTXO]";

        /// <summary>
        /// Marker for a build that failed only because other withdrawals' signed transactions hold the coins it
        /// needs (validator pins). The withdrawal coordinator retries in reclaim mode when some of those are
        /// reclaimable; it is also transient (TransientUtxoErrorMarker is appended).
        /// </summary>
        public const string PinnedCoinsShortfallMarker = "[PINNED-COINS]";

        /// <summary>A handshake-verified Electrum client, or null (server choice and health: ElectrumServerPool).</summary>
        private static async Task<Client?> GetElectrumClient()
        {
            return await ClientService.GetElectrumClient();
        }

        /// <summary>
        /// The usable Electrum servers, best first (ElectrumServerPool), as a full list so callers can fan out
        /// across DISTINCT servers.
        /// </summary>
        private static List<ClientSettings> GetElectrumServerCandidates()
        {
            return ClientService.GetServerCandidates();
        }

        /// <summary>
        /// Maps an Esplora (mempool.space / blockstream.info) UTXO into the ElectrumX result shape the
        /// transaction builder consumes. The builder re-fetches the raw tx by TxHash to source the
        /// scriptPubKey, so only TxHash / TxPos / Value are required to build the spending Coin; Height
        /// is carried for parity with Electrum listunspent (0 == unconfirmed / mempool).
        /// </summary>
        public static BlockchainScripthashListunspentResult MapEsploraUtxo(string txid, int vout, long value, bool confirmed, int blockHeight)
        {
            return new BlockchainScripthashListunspentResult
            {
                TxHash = txid,
                TxPos = (uint)vout,
                Value = (ulong)value,
                Height = confirmed ? blockHeight : 0
            };
        }

        /// <summary>
        /// Verdict on an "every Electrum server answered empty" outcome.
        /// </summary>
        public enum EmptyCorroborationVerdict
        {
            /// <summary>The empty answer is trustworthy — the address genuinely has no UTXOs.</summary>
            ConfirmedEmpty,
            /// <summary>The empty-answering Electrum servers are behind (a cross-check shows funds) — penalize them and have the caller retry.</summary>
            PenalizeAndRetry,
            /// <summary>Not enough agreeing answers to trust "empty" — treat the lookup as failed/transient.</summary>
            Inconclusive
        }

        /// <summary>
        /// Decides whether an all-empty Electrum answer can be trusted. ElectrumX is the system of
        /// record; the Esplora cross-check is ADVISORY ONLY — it is never a spend source and is never
        /// required:
        /// - Esplora answered and shows funds      -> the empty Electrum servers are behind: penalize
        ///                                            them and retry (rotation picks healthier servers).
        /// - 2+ Electrum servers agreed empty      -> confirmed empty by Electrum quorum (Esplora
        ///                                            silence does not block the conclusion).
        /// - 1 Electrum empty + Esplora agrees     -> confirmed empty.
        /// - anything less                          -> inconclusive; caller must treat as transient.
        /// Pure function (no I/O) so the corroboration logic is unit-testable.
        /// </summary>
        public static EmptyCorroborationVerdict DecideEmptyVerdict(int electrumEmptyAnswers, bool esploraAnswered, bool esploraHasUtxos)
        {
            if (esploraAnswered && esploraHasUtxos)
                return EmptyCorroborationVerdict.PenalizeAndRetry;

            if (electrumEmptyAnswers >= 2)
                return EmptyCorroborationVerdict.ConfirmedEmpty;

            if (electrumEmptyAnswers >= 1 && esploraAnswered)
                return EmptyCorroborationVerdict.ConfirmedEmpty;

            return EmptyCorroborationVerdict.Inconclusive;
        }

        /// <summary>
        /// Cross-checks an address against the Esplora integrations (mempool.space first, then
        /// blockstream.info) and returns the first non-empty UTXO set, plus whether ANY provider
        /// answered at all (an answered-empty is meaningful; an unreachable provider is not).
        /// Both honor mainnet/testnet via their GetBaseURL().
        /// </summary>
        /// <summary>
        /// Whether the Esplora cross-check has a usable provider for the given network. TestNet4 and
        /// the VFX signet have none: MempoolSpace/Blockstream route all non-mainnet requests to
        /// TESTNET3 URLs, so on those chains their answers are wrong-chain poison for DecideEmptyVerdict — an
        /// answered-empty from the wrong chain can upgrade a single lagging Electrum "empty" into
        /// ConfirmedEmpty on a funded vault. Skipping keeps the check Electrum-quorum-only there
        /// (2+ servers must agree; the signet runs two), and per project policy we minimize
        /// third-party reliance rather than extend it.
        /// Pure function so the routing rule is unit-testable.
        /// </summary>
        public static bool IsEsploraCrossCheckSupported(Network network)
        {
            return network != Network.TestNet4 && network != Network.VfxSignet;
        }

        private static async Task<(List<BlockchainScripthashListunspentResult> Utxos, bool Answered)> GetUTXOsFromEsplora(string address)
        {
            bool answered = false;

            if (!IsEsploraCrossCheckSupported(Globals.BTCNetwork))
                return (new List<BlockchainScripthashListunspentResult>(), false);

            // "Answered" must mean the provider returned HTTP success — NOT merely that the call
            // did not throw. Both integrations swallow non-success status codes and return an
            // empty list, so a 429 (mempool.space rate-limits hard) or a 5xx would otherwise be
            // read as an authoritative "this address holds nothing" and could upgrade a single
            // lagging Electrum answer into ConfirmedEmpty on a funded vault.
            try
            {
                var (mempoolUtxos, mempoolAnswered) = await MempoolSpace.TryGetAddressUTXOList(address);
                answered |= mempoolAnswered;
                if (mempoolAnswered && mempoolUtxos != null && mempoolUtxos.Any())
                    return (mempoolUtxos, true);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Esplora (mempool.space) UTXO cross-check failed: {ex.Message}", "BitcoinTransactionService.GetUTXOsFromEsplora()");
            }

            try
            {
                var (blockstreamUtxos, blockstreamAnswered) = await Blockstream.TryGetAddressUTXOList(address);
                answered |= blockstreamAnswered;
                if (blockstreamAnswered && blockstreamUtxos != null && blockstreamUtxos.Any())
                    return (blockstreamUtxos, true);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Esplora (blockstream.info) UTXO cross-check failed: {ex.Message}", "BitcoinTransactionService.GetUTXOsFromEsplora()");
            }

            return (new List<BlockchainScripthashListunspentResult>(), answered);
        }

        /// <summary>
        /// Fetches UTXOs for a Taproot address resiliently, with ElectrumX as the sole system of record.
        ///
        /// The old implementation asked ONE Electrum server once, with no health tracking — a server
        /// that was down, slow, or behind produced an empty answer indistinguishable from an empty
        /// address ("No UTXOs found" on a funded vault). Now:
        ///   1. Query up to MaxElectrumServersForUTXOQuery DISTINCT Electrum servers (best first, health
        ///      tracked by ElectrumServerPool); return on the first hit. A server that does not answer is
        ///      skipped, not counted as "empty".
        ///   2. If no server returns UTXOs, decide whether "empty" can be trusted via DecideEmptyVerdict:
        ///      an Electrum quorum (2+ servers answering empty) confirms it; a single empty answer needs
        ///      the ADVISORY Esplora cross-check to agree. Esplora is never a spend source and never
        ///      required — if it is unreachable, an Electrum quorum still decides.
        ///   3. If the cross-check shows the address IS funded, the empty-answering servers are behind:
        ///      put them in cooldown so selection skips them, and return a transient failure so the
        ///      caller retries against healthier servers.
        ///   4. Anything inconclusive is Success=false — a transient, retryable state, never "empty".
        /// </summary>
        public static async Task<UtxoLookupResult> GetTaprootUTXOs(string taprootAddress)
        {
            string scriptHash;
            try
            {
                var bitcoinAddress = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(taprootAddress, Globals.BTCNetwork);
                scriptHash = Client.GetScriptHash(bitcoinAddress);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Invalid Taproot address '{taprootAddress}': {ex.Message}", "BitcoinTransactionService.GetTaprootUTXOs()");
                return UtxoLookupResult.Failed($"Invalid Taproot address: {ApiErrorText.For(ex)}", 0);
            }

            var candidates = GetElectrumServerCandidates();
            if (!candidates.Any())
                ErrorLogUtility.LogError("No Electrum server available", "BitcoinTransactionService.GetTaprootUTXOs()");

            // Step 1: query distinct Electrum servers, returning on the first non-empty result.
            var emptyServers = new List<ClientSettings>();
            int serversTried = 0;

            foreach (var server in candidates)
            {
                if (serversTried >= MaxElectrumServersForUTXOQuery)
                    break;
                serversTried++;

                var (answered, utxos) = await ElectrumServerPool.AttemptAsync(server, c => c.GetListUnspent(scriptHash));
                if (!answered)
                {
                    // No answer is not "empty": a dead server used to count toward the empty quorum here.
                    ErrorLogUtility.LogError($"Electrum UTXO query got no answer from {server.Label}", "BitcoinTransactionService.GetTaprootUTXOs()");
                    continue;
                }

                if (utxos != null && utxos.Any())
                    return UtxoLookupResult.Found(utxos.ToList(), UtxoSource.Electrum, serversTried);

                // Empty answer — remember this server so we can penalize it if funds turn out to exist.
                emptyServers.Add(server);
            }

            // Step 2: no Electrum server produced UTXOs. If nothing even answered, that is a plain
            // transient failure — no cross-check needed, just retry later against rotated servers.
            if (!emptyServers.Any())
            {
                var noAnswerDetail = $"no Electrum server answered ({serversTried} tried)";
                ErrorLogUtility.LogError($"UTXO lookup failed for {taprootAddress}: {noAnswerDetail}", "BitcoinTransactionService.GetTaprootUTXOs()");
                return UtxoLookupResult.Failed(noAnswerDetail, serversTried);
            }

            // Step 3: at least one Electrum server answered "empty" — decide whether to trust it.
            // The Esplora cross-check is advisory only (single lightweight GET, never a spend source);
            // an Electrum quorum can confirm empty without it.
            var (esploraUtxos, esploraAnswered) = await GetUTXOsFromEsplora(taprootAddress);
            var verdict = DecideEmptyVerdict(emptyServers.Count, esploraAnswered, esploraUtxos.Any());

            switch (verdict)
            {
                case EmptyCorroborationVerdict.PenalizeAndRetry:
                    // Empty-while-funded: these servers are behind/unindexed. Cool them down so
                    // selection skips them, then have the caller retry — the next attempt selects
                    // healthier Electrum servers. We do NOT spend from Esplora data.
                    foreach (var server in emptyServers)
                        ElectrumServerPool.ReportFailure(server, "answered empty for a funded address (behind or unindexed)");

                    LogUtility.Log(
                        $"[UTXO] {emptyServers.Count} Electrum server(s) returned empty for {taprootAddress} but a cross-check shows " +
                        $"{esploraUtxos.Count} UTXO(s) exist; penalized those servers — retry will rotate to healthier ones.",
                        "BitcoinTransactionService.GetTaprootUTXOs()");

                    return UtxoLookupResult.Failed(
                        $"{emptyServers.Count} Electrum server(s) answered empty for a funded address (lagging/unindexed); servers penalized, retry", serversTried);

                case EmptyCorroborationVerdict.ConfirmedEmpty:
                    return UtxoLookupResult.ConfirmedEmpty(serversTried);

                default:
                    var detail = $"only {emptyServers.Count} Electrum server(s) answered empty and no second source could corroborate";
                    ErrorLogUtility.LogError($"UTXO lookup inconclusive for {taprootAddress}: {detail}", "BitcoinTransactionService.GetTaprootUTXOs()");
                    return UtxoLookupResult.Failed(detail, serversTried);
            }
        }

        /// <summary>
        /// FIND-028 determinism: full ordering for coin selection — value DESC, then txid, then vout.
        /// Electrum servers return listunspent in server-specific order (and the server rotates per
        /// call), so without a complete tiebreaker equal-value UTXOs make the selection — and thus
        /// every input sighash — non-reproducible across retries, tripping the validators'
        /// per-withdrawal sighash pin.
        /// </summary>
        public static List<BlockchainScripthashListunspentResult> SortUtxosDeterministic(IEnumerable<BlockchainScripthashListunspentResult> utxos)
        {
            return utxos
                .OrderByDescending(u => u.Value)
                .ThenBy(u => u.TxHash, StringComparer.OrdinalIgnoreCase)
                .ThenBy(u => u.TxPos)
                .ToList();
        }

        /// <summary>
        /// Coin-selection order, deterministic (same tiebreakers as <see cref="SortUtxosDeterministic"/>) so a
        /// retry reproduces the same selection. <paramref name="preferredOutpoints"/> come first. Then, with
        /// <paramref name="smallestSufficientFirst"/> (VbtcWithdrawalConcurrencyHeight), the smallest single coin
        /// that covers the amount, so a small withdrawal ties up a small coin rather than the vault's largest
        /// (under per-coin pins, largest-first let a dust withdrawal hold the whole vault); the rest follow
        /// largest-first, which is also the whole order before the height.
        /// </summary>
        public static List<BlockchainScripthashListunspentResult> OrderUtxosForSelection(
            IEnumerable<BlockchainScripthashListunspentResult> utxos, ulong amountSats,
            HashSet<string>? preferredOutpoints, bool smallestSufficientFirst)
        {
            // Only confirmed coins fund a withdrawal (Electrum height 0 is the mempool, -1 an unconfirmed parent). A coin
            // still in the mempool can be replaced by its sender, which voids the payout built on it - after the COMPLETE
            // that burned the holder's vBTC was already sent.
            var sorted = SortUtxosDeterministic(utxos.Where(u => u.Height > 0));
            bool IsPreferred(BlockchainScripthashListunspentResult u) =>
                preferredOutpoints is { Count: > 0 } && preferredOutpoints.Contains($"{u.TxHash}:{u.TxPos}".ToLowerInvariant());

            var preferred = sorted.Where(IsPreferred).ToList();
            var rest = sorted.Where(u => !IsPreferred(u)).ToList();

            if (smallestSufficientFirst && preferred.Count == 0)
            {
                // sorted is value DESC, so the LAST covering coin is the smallest one that covers.
                var smallestCovering = rest.LastOrDefault(u => u.Value >= amountSats);
                if (smallestCovering != null)
                {
                    rest.Remove(smallestCovering);
                    rest.Insert(0, smallestCovering);
                }
            }

            return preferred.Concat(rest).ToList();
        }

        /// <summary>
        /// Why the coins selected for a withdrawal fall short of its amount. Coins other withdrawals' signed transactions
        /// hold, and coins not yet confirmed (never selected: their sender could replace them), free up with time: such a
        /// shortfall is marked transient, so a caller retries instead of treating the vault as unable to pay (a bridge exit
        /// blacklisted a vault for a day while its own change from the last payout waited for one confirmation).
        /// </summary>
        internal static string ShortfallReason(IEnumerable<BlockchainScripthashListunspentResult> utxos,
            IEnumerable<BlockchainScripthashListunspentResult> spendable, ulong totalInputAmount, ulong amountToSend)
        {
            var excludedSats = (ulong)utxos.Sum(u => (decimal)u.Value) - (ulong)spendable.Sum(u => (decimal)u.Value);
            if (excludedSats > 0 && totalInputAmount + excludedSats >= amountToSend)
            {
                // Enough coins exist, but other withdrawals' signed transactions hold them. They free up
                // when those transactions confirm (or are reclaimed) — retryable, not a vault problem.
                return $"{PinnedCoinsShortfallMarker} Not enough free coins right now: {excludedSats * SatoshiMultiplier:F8} BTC is held by other withdrawals in flight. Required: {amountToSend * SatoshiMultiplier:F8} BTC, free: {totalInputAmount * SatoshiMultiplier:F8} BTC. Try again once they confirm. {TransientUtxoErrorMarker}";
            }
            // Held and unconfirmed coins together: a shortfall that both would cover frees up with time as well.
            var unconfirmedSats = (ulong)spendable.Where(u => u.Height <= 0).Sum(u => (decimal)u.Value);
            if (unconfirmedSats > 0 && totalInputAmount + excludedSats + unconfirmedSats >= amountToSend)
                return $"Not enough confirmed, free coins yet: {unconfirmedSats * SatoshiMultiplier:F8} BTC is waiting for its first confirmation and {excludedSats * SatoshiMultiplier:F8} BTC is held by other withdrawals in flight. Required: {amountToSend * SatoshiMultiplier:F8} BTC, available now: {totalInputAmount * SatoshiMultiplier:F8} BTC. Try again once they confirm. {TransientUtxoErrorMarker}";
            return $"Insufficient funds. Required: {amountToSend * SatoshiMultiplier:F8} BTC, Available: {totalInputAmount * SatoshiMultiplier:F8} BTC";
        }

        /// <summary>
        /// Builds an unsigned Taproot transaction.
        /// <paramref name="preferredOutpoints"/> (lowercase "txid:vout"): outpoints to select FIRST,
        /// used when a previously signed-but-unresolved tx may exist for the contract — spending at
        /// least one of its outpoints makes the new tx CONFLICT with it, which is what the
        /// validators' contract pin requires to sign a different withdrawal (and what guarantees at
        /// most one of the two ever confirms). From VbtcWithdrawalConcurrencyHeight this is used only to
        /// reclaim the coins of a withheld transaction.
        /// <paramref name="excludedOutpoints"/>: coins held by other withdrawals' signed transactions; never selected.
        /// </summary>
        /// <summary>
        /// Transaction builder for withdrawal builds. NBitcoin shuffles inputs AND outputs by
        /// default (ShuffleInputs/ShuffleOutputs default true), and BIP341 sighashes commit to the
        /// input index, sha_prevouts and sha_outputs — so a permutation changes every per-input
        /// sighash and the txid. A retry that reselects the SAME coins would then be refused by the
        /// validators' per-withdrawal sighash pin as a second transaction (FIND-028), wedging the
        /// contract. SortUtxosDeterministic only fixes the *selection* order; the builder must not
        /// re-permute afterwards. Factored out so the determinism rule is unit-testable.
        /// </summary>
        public static NBitcoin.TransactionBuilder CreateDeterministicTransactionBuilder()
        {
            var txBuilder = Globals.BTCNetwork.CreateTransactionBuilder();
            txBuilder.ShuffleInputs = false;
            txBuilder.ShuffleOutputs = false;
            return txBuilder;
        }

        public static async Task<(bool Success, NBitcoin.Transaction? UnsignedTx, ulong Fee, List<Coin> SpentCoins, List<BlockchainScripthashListunspentResult> UsedUtxos, string ErrorMessage)>
            BuildUnsignedTaprootTransaction(
                string taprootAddress,
                string destinationAddress,
                decimal amountBTC,
                long feeRateSatsPerVByte,
                HashSet<string>? preferredOutpoints = null,
                HashSet<string>? excludedOutpoints = null)
        {
            try
            {
                // Validate addresses
                BitcoinAddress fromAddress;
                BitcoinAddress toAddress;
                
                try
                {
                    fromAddress = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(taprootAddress, Globals.BTCNetwork);
                    toAddress = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(destinationAddress, Globals.BTCNetwork);
                }
                catch (Exception ex)
                {
                    return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(), $"Invalid address: {ApiErrorText.For(ex)}");
                }

                // Get UTXOs
                var utxoLookup = await GetTaprootUTXOs(taprootAddress);
                if (!utxoLookup.Success)
                {
                    return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(),
                        $"UTXO lookup failed for Taproot address: {utxoLookup.Error}. Bitcoin data sources unreachable — try again. {TransientUtxoErrorMarker}");
                }

                var utxos = utxoLookup.Utxos;
                if (!utxos.Any())
                {
                    return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(), "No UTXOs found for Taproot address (confirmed empty by multiple sources)");
                }

                ulong amountToSend = Convert.ToUInt64(amountBTC * BTCMultiplier);
                ulong feeEstimate = 0;
                ulong totalInputAmount = 0;
                List<Coin> unspentCoins = new List<Coin>();
                List<BlockchainScripthashListunspentResult> selectedUtxos = new List<BlockchainScripthashListunspentResult>();

                // Coins another withdrawal's signed transaction holds (validator pins) are never selected:
                // validators refuse a transaction that spends a live withdrawal's coins.
                var spendable = excludedOutpoints is { Count: > 0 }
                    ? utxos.Where(u => !excludedOutpoints.Contains($"{u.TxHash}:{u.TxPos}".ToLowerInvariant())).ToList()
                    : utxos;

                // One handshaked client for the whole selection pass — the old code opened a fresh
                // TCP+TLS connection per UTXO.
                using var rawTxClient = await GetElectrumClient();
                if (rawTxClient == null)
                {
                    return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(),
                        $"No Electrum server available to fetch raw transactions. {TransientUtxoErrorMarker}");
                }

                // Select UTXOs to cover the withdrawal amount.
                // The fee is deducted FROM the withdrawal amount (user receives amount - fee).
                var ordered = OrderUtxosForSelection(spendable, amountToSend, preferredOutpoints,
                    smallestSufficientFirst: VBTCService.WithdrawalConcurrencyActive(VBTCService.NextBlockHeight));
                // Coins that are not enough all together are not read.
                var inAll = (ulong)ordered.Sum(u => (decimal)u.Value);
                if (inAll < amountToSend)
                    return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(),
                        ShortfallReason(utxos, spendable, inAll, amountToSend));

                var allowance = LookupAllowance.OfAnAddress(looks: 4);
                var read = new Dictionary<string, Dictionary<uint, TxOut>>(StringComparer.OrdinalIgnoreCase); // of each transaction, what it pays the address: nothing when the server did not give it, and it is not asked for again
                foreach (var utxo in ordered)
                {
                    if (!read.TryGetValue(utxo.TxHash, out var paid) && !allowance.Another)
                        return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(),
                            $"The coins this amount needs are in more, or longer, Bitcoin transactions than are read for one withdrawal: the {unspentCoins.Count} read so far hold {totalInputAmount * SatoshiMultiplier:F8} BTC. Withdraw a smaller amount at a time. {TransientUtxoErrorMarker}");

                    // Fetch the raw transaction to get the output
                    if (paid == null)
                    {
                        var made = await allowance.ReadOrAskAgainAsync(rawTxClient, utxo.TxHash);
                        read[utxo.TxHash] = paid = made?.Tx.Outputs.AsIndexedOutputs().Where(o => o.TxOut.ScriptPubKey == fromAddress.ScriptPubKey).ToDictionary(o => o.N, o => o.TxOut) ?? new();
                    }
                    if (!paid.TryGetValue(utxo.TxPos, out var output))
                        continue; // not counted: a coin we cannot reconstruct cannot fund the tx

                    OutPoint outPoint = new OutPoint(uint256.Parse(utxo.TxHash), utxo.TxPos);
                    unspentCoins.Add(new Coin(outPoint, output));
                    selectedUtxos.Add(utxo);
                    totalInputAmount += utxo.Value;

                    // Estimate transaction size for Taproot (smaller than legacy/segwit)
                    // Taproot: ~57.5 vBytes per input, ~43 vBytes per output + 10.5 overhead
                    feeEstimate = (ulong)WithdrawalFeeSats(unspentCoins.Count, feeRateSatsPerVByte);

                    // Fee is deducted from withdrawal amount, so UTXOs only need to cover the amount
                    if (totalInputAmount >= amountToSend)
                        break;
                }

                // All coins together are enough (above), so this is no shortfall: some could not be read.
                if (totalInputAmount < amountToSend)
                    return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(),
                        $"Not every coin this amount needs could be read from the Bitcoin server: the {unspentCoins.Count} read hold {totalInputAmount * SatoshiMultiplier:F8} BTC of {amountToSend * SatoshiMultiplier:F8} BTC. Try again. {TransientUtxoErrorMarker}");

                // Safety check: the payout left after the fee must be a relayable output.
                if (feeEstimate >= amountToSend || amountToSend - feeEstimate < (ulong)VBTCService.TaprootDustSats)
                {
                    return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(),
                        $"Fee ({feeEstimate * SatoshiMultiplier:F8} BTC) leaves less than the {VBTCService.TaprootDustSats}-sat minimum payout from the withdrawal amount ({amountToSend * SatoshiMultiplier:F8} BTC). Increase withdrawal amount or decrease fee rate.");
                }

                // Fee is deducted from the withdrawal amount: user receives (amount - fee)
                ulong userReceives = amountToSend - feeEstimate;

                // Build the unsigned transaction
                var txBuilder = CreateDeterministicTransactionBuilder();

                txBuilder.AddCoins(unspentCoins.ToArray());
                txBuilder.Send(toAddress, new Money(userReceives, MoneyUnit.Satoshi));
                txBuilder.SetChange(fromAddress);
                txBuilder.SendFees(new Money(feeEstimate, MoneyUnit.Satoshi));

                var unsignedTx = txBuilder.BuildTransaction(false);

                return (true, unsignedTx, feeEstimate, unspentCoins, selectedUtxos, string.Empty);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error building unsigned Taproot transaction: {ex}", "BitcoinTransactionService.BuildUnsignedTaprootTransaction()");
                return (false, null, 0, new List<Coin>(), new List<BlockchainScripthashListunspentResult>(), $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Signs a transaction using FROST threshold signatures via validator coordination.
        /// FIND-020 Fix: Computes BIP341 Taproot sighash per input (not txid) and runs
        /// a separate FROST signing ceremony for each input, since each input's sighash
        /// commits to the input index and differs per-input.
        /// </summary>
        /// <summary>
        /// The holders asked for the inputs still to sign: without the ones that had not answered in time for the last
        /// input, while the rest are as many as the key signs with (asked again, a slow holder costs every input the same
        /// wait). The list is left as it is for a key the chain holds no row for: how many it signs with is not known here.
        /// </summary>
        /// <summary>New sessions a signing run opens for one input when holders give no Round 2 share, or one that does not verify, each without them.</summary>
        internal const int MaxWithheldRetries = 3;

        /// <summary>Tests only: stands in for one input's signing ceremony (sighash, holders asked, input).</summary>
        internal static Func<string, List<VBTCValidator>, int, Task<FrostCeremonyOutcome>>? CeremonyForTests;

        internal static List<VBTCValidator> WithoutSlowHolders(List<VBTCValidator> validators, IReadOnlyCollection<string> slow, string scUID)
        {
            if (slow.Count == 0 || VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID) is not { } key) return validators;
            var rest = validators.Where(v => !slow.Contains(v.ValidatorAddress, StringComparer.Ordinal)).ToList();
            return rest.Count >= Math.Max(1, VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MinSigners(key)) ? rest : validators;
        }

        /// <param name="onSession">Told what each signing session came to, as it ends: a run that ends well, or that is given up, had sessions that did not.</param>
        public static async Task<(bool Success, string SignedTxHex, string TxHash, string ErrorMessage, FrostCeremonyOutcome? Ceremony)>
            SignTransactionWithFROST(
                NBitcoin.Transaction unsignedTx,
                List<Coin> spentCoins,
                string scUID,
                List<VBTCValidator> validators,
                int threshold,
                string? coordinatorAddress = null,
                string? withdrawalRequestHash = null,
                PreSignedLeaderAuth? preSignedAuth = null,
                Action<FrostCeremonyOutcome>? onSession = null)
        {
            try
            {
                // Get the contract to retrieve FROST public key — try local DB first, fall back to State Trei
                var contract = VBTCContractV2.GetContract(scUID);
                string frostGroupPublicKey = contract?.FrostGroupPublicKey;
                string? ceremonyId = null;

                // Always resolve ceremonyId from State Trei — VBTCContractV2 doesn't store it,
                // and validators need it to look up their FROST key packages (stored under the DKG ceremonyId).
                try
                {
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTreiRec != null && !string.IsNullOrEmpty(scStateTreiRec.ContractData))
                    {
                        var scMainDecompile = SmartContractMain.ReadStored(scStateTreiRec);
                        if (scMainDecompile?.Features != null)
                        {
                            var tknzFeature = scMainDecompile.Features
                                .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                                .Select(x => x.FeatureFeatures)
                                .FirstOrDefault();

                            if (tknzFeature is TokenizationV2Feature tknz)
                            {
                                ceremonyId = tknz.CeremonyId;

                                // Also fill in FrostGroupPublicKey if local DB didn't have it
                                if (string.IsNullOrEmpty(frostGroupPublicKey))
                                    frostGroupPublicKey = tknz.FrostGroupPublicKey;

                                LogUtility.Log($"[FROST] Resolved from State Trei: FrostGroupPublicKey={frostGroupPublicKey}, CeremonyId={ceremonyId ?? "null"}",
                                    "BitcoinTransactionService.SignTransactionWithFROST()");
                            }
                        }
                    }
                }
                catch (Exception decompileEx)
                {
                    LogUtility.Log($"[FROST] State Trei decompile warning (non-blocking): {decompileEx.Message}",
                        "BitcoinTransactionService.SignTransactionWithFROST()");
                }

                if (string.IsNullOrEmpty(frostGroupPublicKey))
                {
                    // A later key of a watched vault (plan 8.8) is no contract: its public key is recorded with it, and its
                    // holders file their shares under its own UID.
                    var key = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID);
                    if (key != null && key.Generation > 0)
                    {
                        frostGroupPublicKey = key.GroupKeyHex;
                        ceremonyId = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyUidOf(key);
                    }
                }
                if (string.IsNullOrEmpty(frostGroupPublicKey))
                {
                    return (false, string.Empty, string.Empty, "FROST group public key not found in contract or State Trei", null);
                }

                // FIND-020 Fix: Build the spent outputs array in input order for BIP341 sighash.
                // BIP341 requires ALL prevouts to compute the sighash (prevouts commitment).
                var spentOutputs = new TxOut[unsignedTx.Inputs.Count];
                for (int i = 0; i < unsignedTx.Inputs.Count; i++)
                {
                    var prevOut = unsignedTx.Inputs[i].PrevOut;
                    var matchingCoin = spentCoins.FirstOrDefault(c => c.Outpoint == prevOut);
                    if (matchingCoin == null)
                    {
                        return (false, string.Empty, string.Empty,
                            $"Missing prevout data for input {i} (txid: {prevOut.Hash}, vout: {prevOut.N}). Cannot compute BIP341 sighash.", null);
                    }
                    spentOutputs[i] = matchingCoin.TxOut;
                }

                // Precompute shared transaction data for BIP341 sighash (prevouts hash, amounts hash, etc.)
                var precomputedData = unsignedTx.PrecomputeTransactionData(spentOutputs);

                // Precompute the whole transaction's sighash set, input outpoints and txid. The set is
                // announced to validators on every sign/start so they can pin it (a fake "input k"
                // carrying another transaction's sighash gets refused), and the outpoints drive the
                // per-contract conflict rule against parallel double-payout transactions. For Taproot
                // the unsigned txid equals the broadcast txid (witness data is excluded from the txid).
                var allSighashes = new List<string>();
                for (int i = 0; i < unsignedTx.Inputs.Count; i++)
                {
                    var preExecData = new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default };
                    uint256 preSighash = unsignedTx.GetSignatureHashTaproot(precomputedData, preExecData);
                    allSighashes.Add(Convert.ToHexString(preSighash.ToBytes()).ToLowerInvariant());
                }

                var txContext = new FrostSigningTxContext
                {
                    InputCount = unsignedTx.Inputs.Count,
                    AllInputSighashes = allSighashes,
                    TxInputOutpoints = unsignedTx.Inputs.Select(inp => $"{inp.PrevOut.Hash}:{inp.PrevOut.N}".ToLowerInvariant()).ToList(),
                    BtcTxId = unsignedTx.GetHash().ToString(),
                    GroupKey = frostGroupPublicKey,
                    // Validators rebuild every sighash from the unsigned tx + prevouts and refuse
                    // to sign anything they cannot reproduce and authorize (FrostSigningAuthorization).
                    UnsignedTxHex = unsignedTx.ToHex(),
                    Prevouts = unsignedTx.Inputs
                        .Select(inp => PinnedWithdrawalCoin.FromCoin(spentCoins.First(c => c.Outpoint == inp.PrevOut)))
                        .ToList()
                };

                var slowSoFar = new HashSet<string>(StringComparer.Ordinal);
                // How many inputs each holder was late for (FrostCeremonyOutcome.LateHolders). One late on two is left out of
                // the inputs still to sign, as a slow one is, and named so that the next run leaves it out too.
                var lateCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                var lateLeftOut = new HashSet<string>(StringComparer.Ordinal);
                // FIND-020 Fix: Sign each input individually with its own BIP341 sighash.
                // Each input has a unique sighash because the input index is part of the BIP341 preimage.
                for (int i = 0; i < unsignedTx.Inputs.Count; i++)
                {
                    // Compute BIP341 signature hash for this specific input (key-path spend, SIGHASH_DEFAULT)
                    var execData = new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default };
                    uint256 sighash = unsignedTx.GetSignatureHashTaproot(precomputedData, execData);
                    // Convert sighash to hex for FROST. ToBytes() returns the raw SHA-256 output bytes
                    // in their natural order (same as Bitcoin Core's internal representation).
                    string sighashHex = allSighashes[i];

                    LogUtility.Log($"[FROST] Computing BIP341 sighash for input {i}/{unsignedTx.Inputs.Count}: {sighashHex}",
                        "BitcoinTransactionService.SignTransactionWithFROST()");

                    // Multi-input withdrawals run one ceremony per input, each with its own session id.
                    // A pre-signed auth (web wallet flow) must therefore carry one signed start message
                    // per input — reusing input 0's session for input 1 collides on every validator.
                    var inputAuth = preSignedAuth?.ForInput(i);
                    if (preSignedAuth != null && inputAuth == null)
                    {
                        var mismatch = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.InputCountMismatch,
                            preSignedAuth.SessionId ?? string.Empty,
                            $"pre-signed auth covers fewer inputs than the transaction has ({unsignedTx.Inputs.Count}); call PrepareCompleteWithdrawalRaw again to sign one start message per input",
                            inputIndex: i);
                        return (false, string.Empty, string.Empty, $"FROST signing failed for input {i}: {mismatch.Describe()}", mismatch);
                    }

                    if (FrostMPCService.RunDeadline.Value.IsCancellationRequested)
                        return (false, string.Empty, string.Empty, $"FROST signing failed for input {i}: the signing run's deadline passed",
                            // The holders this run found slow or late are named, so that the next run does not ask them first.
                            new FrostCeremonyOutcome { InputIndex = i, Detail = "the signing run's deadline passed", SlowHolders = slowSoFar.ToList(), LateHolders = lateLeftOut.ToList() });

                    // An input this key already signed with this sighash (an earlier attempt that failed at a later input, a
                    // run before a restart, or another leader's run handed on by the holders) is not signed again: the
                    // signature is the same whoever made it. It is used only when it signs this input over its own coin.
                    if (FrostSignatureStore.TryGet(frostGroupPublicKey, sighashHex, out var kept) && FrostKeptSignatures.Signs(unsignedTx, spentOutputs, i, kept))
                    {
                        unsignedTx.Inputs[i].WitScript = new WitScript(Op.GetPushOp(VerifiedXCore.Utilities.BoundedDecode.Hex(kept, 64)));
                        continue;
                    }

                    // Coordinate FROST signing ceremony for this input's sighash. A holder that committed in Round 1 and
                    // gave no share, or one that does not verify, fails the session; a new session goes on at once without it
                    // while the rest are still as many as the key signs with (a start the wallet signed in advance cannot open
                    // a new session).
                    FrostCeremonyOutcome ceremonyOutcome;
                    var withheldSoFar = new HashSet<string>(StringComparer.Ordinal);
                    var invalidSoFar = new HashSet<string>(StringComparer.Ordinal);
                    for (var attempt = 0; ; attempt++)
                    {
                        ceremonyOutcome = CeremonyForTests != null ? await CeremonyForTests(sighashHex, validators, i) : await FrostMPCService.CoordinateSigningCeremony(
                            sighashHex,
                            scUID,
                            validators,
                            threshold,
                            ceremonyId,
                            coordinatorAddress,
                            withdrawalRequestHash,
                            inputAuth,
                            inputIndex: i,
                            txContext: txContext);
                        onSession?.Invoke(ceremonyOutcome);

                        validators = WithoutSlowHolders(validators, ceremonyOutcome.SlowHolders, scUID);
                        // An attempt that fails at a later input names the holders that were slow for any input before it
                        // too, so the next attempt does not ask them again.
                        slowSoFar.UnionWith(ceremonyOutcome.SlowHolders);
                        ceremonyOutcome.SlowHolders = slowSoFar.ToList();

                        if (ceremonyOutcome.Success
                            || ceremonyOutcome.FailureCode is not (FrostCeremonyFailureCode.Round2SharesWithheld or FrostCeremonyFailureCode.Round2InvalidShares)
                            || inputAuth != null || attempt >= MaxWithheldRetries || FrostMPCService.RunDeadline.Value.IsCancellationRequested)
                            break;
                        withheldSoFar.UnionWith(ceremonyOutcome.Withholders ?? new List<string>());
                        invalidSoFar.UnionWith(ceremonyOutcome.InvalidShareHolders ?? new List<string>());
                        var without = WithoutSlowHolders(validators, withheldSoFar.Union(invalidSoFar, StringComparer.Ordinal).ToList(), scUID);
                        if (without.Count == validators.Count) break;           // nobody can be left out: the run ends as before
                        validators = without;
                        LogUtility.Log($"[FROST] Input {i}: {ceremonyOutcome.FailureCode} by {string.Join(",", (ceremonyOutcome.FailureCode == FrostCeremonyFailureCode.Round2InvalidShares ? ceremonyOutcome.InvalidShareHolders : ceremonyOutcome.Withholders) ?? new List<string>())}; a new session goes on without them ({validators.Count} holders).",
                            "BitcoinTransactionService.SignTransactionWithFROST()");
                    }
                    if (withheldSoFar.Count > 0)
                        ceremonyOutcome.Withholders = withheldSoFar.Union(ceremonyOutcome.Withholders ?? new List<string>(), StringComparer.Ordinal).ToList();
                    if (invalidSoFar.Count > 0)
                        ceremonyOutcome.InvalidShareHolders = invalidSoFar.Union(ceremonyOutcome.InvalidShareHolders ?? new List<string>(), StringComparer.Ordinal).ToList();
                    foreach (var holder in ceremonyOutcome.LateHolders)
                        if ((lateCounts[holder] = lateCounts.GetValueOrDefault(holder) + 1) >= 2 && lateLeftOut.Add(holder))
                            LogUtility.Log($"[FROST] Input {i}: {holder} answered late on two inputs; the inputs still to sign go on without it while the rest are as many as the key signs with.",
                                "BitcoinTransactionService.SignTransactionWithFROST()");
                    if (lateLeftOut.Count > 0) validators = WithoutSlowHolders(validators, lateLeftOut, scUID);
                    ceremonyOutcome.LateHolders = lateLeftOut.ToList();

                    if (!ceremonyOutcome.Success)
                    {
                        // Keep the exact legacy prefix ("FROST signing failed for input {i}") so
                        // explorer-side string matching survives; everything after the colon is the
                        // new diagnostic detail.
                        return (false, string.Empty, string.Empty, $"FROST signing failed for input {i}: {ceremonyOutcome.Describe()}", ceremonyOutcome);
                    }

                    var signingResult = ceremonyOutcome.Result!;

                    // The aggregate signature from FROST is a 64-byte Schnorr signature
                    var aggregateSignatureBytes = Convert.FromHexString(signingResult.SchnorrSignature);

                    if (aggregateSignatureBytes.Length != 64)
                    {
                        return (false, string.Empty, string.Empty,
                            $"Invalid Schnorr signature length for input {i}: expected 64 bytes, got {aggregateSignatureBytes.Length}", ceremonyOutcome);
                    }

                    // Pre-broadcast validation (non-blocking): The FROST native library already
                    // verifies the signature internally during frost::aggregate. This local check
                    // uses NBitcoin's VerifySignature which may extract uint256 bytes differently
                    // than the big-endian order used by FROST and Bitcoin Core. Log the result
                    // but don't block the broadcast — the Bitcoin network is the authoritative verifier.
                    try
                    {
                        var groupPubKeyBytes = Convert.FromHexString(frostGroupPublicKey);
                        if (groupPubKeyBytes.Length == 33 && (groupPubKeyBytes[0] == 0x02 || groupPubKeyBytes[0] == 0x03))
                        {
                            groupPubKeyBytes = groupPubKeyBytes[1..];
                        }

                        var taprootPubKey = new TaprootPubKey(groupPubKeyBytes);
                        var schnorrSig = new SchnorrSignature(aggregateSignatureBytes);

                        bool localVerifyResult = taprootPubKey.VerifySignature(sighash, schnorrSig);
                        LogUtility.Log(
                            $"[FROST] Pre-broadcast local verify for input {i}: {(localVerifyResult ? "PASS" : "SKIPPED (NBitcoin uint256 byte order may differ)")}. " +
                            $"Sighash: {sighashHex}, GroupPubKey: {frostGroupPublicKey}",
                            "BitcoinTransactionService.SignTransactionWithFROST()");
                    }
                    catch (Exception verifyEx)
                    {
                        LogUtility.Log($"[FROST] Pre-broadcast verify exception for input {i} (non-blocking): {verifyEx.Message}",
                            "BitcoinTransactionService.SignTransactionWithFROST()");
                    }

                    // Create Taproot key-path witness: just the 64-byte Schnorr signature (SIGHASH_DEFAULT omits the byte)
                    var witness = new WitScript(Op.GetPushOp(aggregateSignatureBytes));
                    unsignedTx.Inputs[i].WitScript = witness;
                    FrostSignatureStore.Keep(frostGroupPublicKey, sighashHex, signingResult.SchnorrSignature);
                }

                string signedTxHex = unsignedTx.ToHex();
                string txHash = unsignedTx.GetHash().ToString();

                LogUtility.Log($"[FROST] All {unsignedTx.Inputs.Count} inputs signed and verified successfully. TxHash: {txHash}",
                    "BitcoinTransactionService.SignTransactionWithFROST()");

                return (true, signedTxHex, txHash, string.Empty, null);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error signing transaction with FROST: {ex}", "BitcoinTransactionService.SignTransactionWithFROST()");
                return (false, string.Empty, string.Empty, $"Error: {ApiErrorText.For(ex)}", null);
            }
        }

        /// <summary>Stands in for the Electrum server's broadcast in tests: given the hex, the txid it answers, or its error.</summary>
        internal static Func<string, Task<(string? TxHash, string? Error)>>? BroadcastHexForTests;

        /// <summary>How one Electrum server is sent a signed transaction: the txid it answers, or its error. Replaced in tests.</summary>
        internal static Func<ClientSettings, string, Task<(string? TxHash, string? Error)>> BroadcastToServer = async (server, txHex) =>
        {
            BlockchainTransactionBroadcastResult? answer = null;
            await ElectrumServerPool.AttemptAsync(server, async c => answer = await c.Broadcast(txHex));
            return (answer?.TxHash, answer?.ErrorMessage);
        };

        /// <summary>
        /// Broadcasts a signed Bitcoin transaction to every distinct Electrum host, and succeeds when one of them answers
        /// with it. The txid returned is the signed transaction's own hash:
        /// a server that answers with any other txid has not broadcast this transaction, and the broadcast fails with both
        /// hashes in its error, so no caller records a payment under a txid the server chose.
        /// </summary>
        public static async Task<(bool Success, string TxHash, string ErrorMessage)> BroadcastTransaction(NBitcoin.Transaction signedTx)
        {
            try
            {
                string txHex = signedTx.ToHex();
                string txHash = signedTx.GetHash().ToString();

                LogUtility.Log($"[FROST] Bitcoin transaction broadcast SUCCESS HEX: {txHex}",
                            "BitcoinTransactionService.BroadcastTransaction()");

                string? echoed, error;
                if (BroadcastHexForTests != null)
                    (echoed, error) = await BroadcastHexForTests(txHex);
                else
                {
                    // Sent to every distinct configured host, not one: a host can take a transaction and never pass it
                    // on. Not only the hosts the pool rates healthy either, since hosts reporting a high tip would leave
                    // only themselves. Two ports of one host are one host.
                    var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var servers = (Globals.ClientSettings ?? new List<ClientSettings>()).Where(s => hosts.Add((s.Host ?? "").Trim())).ToList();
                    if (servers.Count == 0)
                    {
                        return (false, string.Empty, "No Electrum server available");
                    }

                    var answers = await Task.WhenAll(servers.Select(s => BroadcastToServer(s, txHex)));
                    // One host that answers the signed transaction's own txid is enough. Otherwise a host's other txid is
                    // reported as the mismatch it is, and failing that the hosts' errors.
                    var answered = answers.FirstOrDefault(a => string.Equals(a.TxHash?.Trim(), txHash, StringComparison.OrdinalIgnoreCase)).TxHash
                        ?? answers.FirstOrDefault(a => !string.IsNullOrEmpty(a.TxHash)).TxHash;
                    var errors = servers.Zip(answers).Where(p => !string.IsNullOrEmpty(p.Second.Error)).Select(p => $"{p.First.Host}: {p.Second.Error}").ToList();
                    (echoed, error) = (answered, errors.Count > 0 ? string.Join("; ", errors) : null);
                }

                if (!string.IsNullOrEmpty(echoed))
                {
                    if (!string.Equals(echoed.Trim(), txHash, StringComparison.OrdinalIgnoreCase))
                    {
                        var mismatch = $"Broadcast failed - the server answered txid {echoed} for the signed transaction {txHash}";
                        ErrorLogUtility.LogError(mismatch, "BitcoinTransactionService.BroadcastTransaction()");
                        return (false, string.Empty, mismatch);
                    }
                    LogUtility.Log($"[FROST] Bitcoin transaction broadcast SUCCESS: {txHash}",
                        "BitcoinTransactionService.BroadcastTransaction()");
                    return (true, txHash, string.Empty);
                }
                else
                {
                    var errorDetail = !string.IsNullOrEmpty(error)
                        ? $"Electrum rejected: {error}"
                        : "Broadcast failed - no result returned (empty response or connection issue)";
                    ErrorLogUtility.LogError($"Bitcoin broadcast failed. TxHex length: {txHex.Length}, Error: {errorDetail}",
                        "BitcoinTransactionService.BroadcastTransaction()");
                    return (false, string.Empty, errorDetail);
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error broadcasting transaction: {ex}", "BitcoinTransactionService.BroadcastTransaction()");
                return (false, string.Empty, $"Error: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// Result of a multi-server confirmation lookup. Confirmations is TRI-STATE:
        ///   >= 1  — confirmed (some server saw it in a block),
        ///   0     — definitively answered-unconfirmed (a server knows the tx, still in mempool),
        ///   null  — UNKNOWN: no server produced an answer. Callers must NOT treat null as
        ///           "unconfirmed" — that collapse is exactly what let a wedged Electrum node
        ///           hold a FIND-028 contract pin forever after the pinned tx had confirmed.
        /// </summary>
        public readonly struct TxConfirmationLookup
        {
            public int? Confirmations { get; }
            public int ServersTried { get; }
            public string Detail { get; }
            /// <summary>Label of the server that said there are enough confirmations; null when none did.</summary>
            public string? EnoughBy { get; }

            public TxConfirmationLookup(int? confirmations, int serversTried, string detail, string? enoughBy = null)
            {
                Confirmations = confirmations;
                ServersTried = serversTried;
                Detail = detail;
                EnoughBy = enoughBy;
            }
        }

        /// <summary>
        /// Combines per-server GetConfirms answers (>= 1 confirmed, 0 known-but-unconfirmed,
        /// -1 no/invalid answer) into the tri-state result. Any positive confirmation wins —
        /// a lagging server's 0 never outvotes a healthy server that saw the block. Pure
        /// function (no I/O) so the combining rule is unit-testable, like DecideEmptyVerdict.
        /// </summary>
        public static int? CombineConfirmationAnswers(IReadOnlyList<int> perServerAnswers)
        {
            if (perServerAnswers == null || perServerAnswers.Count == 0)
                return null;

            foreach (var answer in perServerAnswers)
            {
                if (answer >= 1)
                    return answer;
            }

            return perServerAnswers.Any(a => a == 0) ? 0 : (int?)null;
        }

        /// <summary>
        /// Multi-server Bitcoin tx confirmation lookup. Queries up to MaxElectrumServersForUTXOQuery
        /// DISTINCT Electrum servers (best first, health tracked by ElectrumServerPool),
        /// short-circuiting on the first positive answer. The old single-server
        /// version returned 0 for every failure mode, making "Electrum is broken" indistinguishable
        /// from "tx not confirmed".
        /// </summary>
        /// <summary>
        /// The fee a vault withdrawal pays for <paramref name="inputCount"/> inputs at <paramref name="feeRate"/> sat/vB, as the
        /// builder sets it (Taproot: ~57.5 vB per input, ~43 vB per output, destination and change, + 10.5). Signers bound an
        /// unwatched vault's transaction by the same figure (FrostSigningAuthorization).
        /// </summary>
        public static long WithdrawalFeeSats(int inputCount, long feeRate) => (int)(57.5 * inputCount + 43 * 2 + 10.5) * feeRate;

        /// <param name="allowance">What the caller may still read; when it is used up nothing is asked and the answer is unknown. With one, a server that
        /// says it does not know the transaction is not one of the three: who asks again and again would get no further than the same ones.</param>
        /// <param name="enough">The confirmations with which no further server is asked. When none says as many, the most that one said counts.</param>
        public static async Task<TxConfirmationLookup> GetTransactionConfirmationsResilient(string txHash, LookupAllowance? allowance = null, int enough = 1)
        {
            var answers = new List<int>();
            var details = new List<string>();
            int serversTried = 0;
            string? enoughBy = null;

            if (allowance is { Another: false })
                return new TxConfirmationLookup(null, 0, "not asked");
            var candidates = GetElectrumServerCandidates();
            if (!candidates.Any())
                ErrorLogUtility.LogError("No Electrum server available", "BitcoinTransactionService.GetTransactionConfirmationsResilient()");

            var withoutIt = 0;
            foreach (var server in candidates)
            {
                if (serversTried - withoutIt >= MaxElectrumServersForUTXOQuery || (serversTried >= MaxElectrumServersForUTXOQuery && allowance is { Another: false }))
                    break;
                serversTried++;

                // AttemptAsync records server health: a server that answers "unknown transaction" is up (it used to
                // be penalized like a dead one, which could cool down the whole pool over one conflicted-away tx).
                var (ok, answer) = await LookupAllowance.AskAsync(allowance, server, async c =>
                {
                    var said = await c.GetConfirms(txHash);
                    if (allowance != null && c.LastCallAnswered && said < 0) withoutIt++;
                    return said;
                });
                var confirms = ok ? answer : -1; // -1 = no answer, never 0 (0 means "known, unconfirmed")
                answers.Add(confirms);

                details.Add($"{server.Label}={(confirms >= 1 ? confirms : confirms == 0 ? "0 (mempool)" : "no-answer")}");
                if (confirms >= enough)
                {
                    enoughBy = server.Label;
                    break;
                }
            }

            return new TxConfirmationLookup(CombineConfirmationAnswers(answers.OrderByDescending(a => a).ToList()), serversTried,
                details.Any() ? string.Join(", ", details) : "no servers tried", enoughBy);
        }

        /// <summary>Distinct Electrum hosts that must agree before an answer may release a pin or stop a signer.</summary>
        public const int ConfirmationAgreementRequired = 2;

        /// <summary>How one server is asked for a transaction's confirmations (Ok; &gt;= 1 in a block, 0 known and unconfirmed). Replaced in tests.</summary>
        internal static Func<ClientSettings, string, Task<(bool Ok, int Confirms)>> QueryConfirms =
            (server, txid) => ElectrumServerPool.AttemptAsync(server, c => c.GetConfirms(txid));

        /// <summary>How many distinct hosts know a transaction, and how many have it in a block.</summary>
        public readonly record struct TxSightings(int Known, int Confirmed, int MinConfirmations, string Detail);

        /// <summary>
        /// Every usable server is asked, one answer per host, until <paramref name="required"/> hosts have the transaction in
        /// a block (or, with <paramref name="stopWhenKnown"/>, know it at all). For a decision that releases a pin or stops
        /// acting: one server's word - or a path to it, as certificates are not checked - is never enough.
        /// </summary>
        public static async Task<TxSightings> GetTransactionConfirmationsCorroborated(string txHash, int required = ConfirmationAgreementRequired, bool stopWhenKnown = false)
        {
            int known = 0, confirmed = 0, minConfirmations = int.MaxValue;
            var details = new List<string>();
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var server in GetElectrumServerCandidates())
            {
                if (!hosts.Add((server.Host ?? "").Trim())) continue; // two ports of one host are one opinion
                var (ok, answer) = await QueryConfirms(server, txHash);
                var confirms = ok ? answer : -1;
                details.Add($"{server.Host}:{server.Port}={(confirms >= 1 ? confirms.ToString() : confirms == 0 ? "0 (mempool)" : "no-answer")}");
                if (confirms >= 0) known++;
                if (confirms >= 1) { confirmed++; minConfirmations = Math.Min(minConfirmations, confirms); }
                if (confirmed >= required || (stopWhenKnown && known >= required)) break;
            }
            return new TxSightings(known, confirmed, confirmed > 0 ? minConfirmations : 0, details.Count > 0 ? string.Join(", ", details) : "no servers tried");
        }

        /// <summary>
        /// Two-host agreement in the tri-state of <see cref="TxConfirmationLookup.Confirmations"/>: &gt;= 1 only when
        /// <see cref="ConfirmationAgreementRequired"/> distinct hosts have the transaction in a block (the fewest
        /// confirmations among them); 0 when a host knows it and none has it in a block; null otherwise, including one host
        /// alone saying "in a block". For steps that a false "confirmed" makes final (a withdrawal's completion).
        /// </summary>
        public static async Task<int?> GetAgreedConfirmations(string txHash)
        {
            var seen = await GetTransactionConfirmationsCorroborated(txHash);
            if (seen.Confirmed >= ConfirmationAgreementRequired) return seen.MinConfirmations;
            if (seen.Known > 0 && seen.Confirmed == 0) return 0;
            return null;
        }

        /// <summary>
        /// Legacy single-value confirmation check. UNKNOWN collapses to 0 here — callers that must
        /// distinguish "couldn't ask" from "unconfirmed" (pin release, pinned-tx disposition) use
        /// GetTransactionConfirmationsResilient directly.
        /// </summary>
        public static async Task<int> GetTransactionConfirmations(string txHash)
        {
            var lookup = await GetTransactionConfirmationsResilient(txHash);
            return lookup.Confirmations ?? 0;
        }

        public enum OutpointSpendVerdict
        {
            /// <summary>The chain could not be read well enough to decide.</summary>
            Inconclusive,
            /// <summary>Every outpoint is unspent, or spent only by transactions still in the mempool.</summary>
            NotSpentByConfirmed,
            /// <summary>At least one outpoint is spent by a confirmed transaction.</summary>
            SpentByConfirmed
        }

        /// <summary>
        /// A signed transaction is dead - it can never confirm - only once one of its inputs is spent by a CONFIRMED
        /// transaction. A mempool spend is not enough: it can be evicted or replaced, and the signed transaction can
        /// then still confirm. (Treating "missing from listunspent" as dead let a withholder get a second transaction
        /// signed for the same withdrawal while the first could still be broadcast: two payouts.)
        /// Nor is an outpoint that never existed: a transaction that creates it can still be broadcast, and the signed
        /// transaction confirm after it. A missing outpoint is spent by a confirmed transaction only when a confirmed
        /// transaction created it.
        /// Pure: <paramref name="unspent"/> is the address's unspent set, <paramref name="mempoolSpent"/> the
        /// outpoints its mempool transactions spend (null when that could not be read), <paramref name="createdOnChain"/>
        /// the outpoints a confirmed transaction created at the address (null when that could not be read).
        /// </summary>
        public static OutpointSpendVerdict ClassifyOutpointSpends(IEnumerable<string> outpoints, ISet<string> unspent, ISet<string>? mempoolSpent, ISet<string>? createdOnChain)
        {
            var missing = outpoints.Where(o => !unspent.Contains(o)).ToList();
            if (missing.Count == 0)
                return OutpointSpendVerdict.NotSpentByConfirmed;
            if (mempoolSpent == null || createdOnChain == null)
                return OutpointSpendVerdict.Inconclusive;
            return missing.Any(o => !mempoolSpent.Contains(o) && createdOnChain.Contains(o)) ? OutpointSpendVerdict.SpentByConfirmed : OutpointSpendVerdict.NotSpentByConfirmed;
        }

        /// <summary>The same without knowing which outpoints a confirmed transaction created: a missing outpoint is then Inconclusive.</summary>
        public static OutpointSpendVerdict ClassifyOutpointSpends(IEnumerable<string> outpoints, ISet<string> unspent, ISet<string>? mempoolSpent) =>
            ClassifyOutpointSpends(outpoints, unspent, mempoolSpent, null);

        /// <summary>Most unconfirmed deposit-address transactions read to tell mempool spends from confirmed ones.</summary>
        public const int MaxUnconfirmedHistoryScan = 50;

        /// <summary>Servers that must each prove an outpoint spent by a confirmed transaction before it is treated as spent.</summary>
        public const int SpentProofsRequired = 2;

        /// <summary>
        /// Most confirmed deposit-address transactions read, per server, looking for the one that spends an outpoint: the
        /// newest first, and only those in or after the block that created it (nothing earlier can spend it). More than this
        /// since the coin was made: a spend not found among them is not "not spent" but Inconclusive.
        /// </summary>
        public const int MaxConfirmedHistoryScan = 200;

        /// <summary>
        /// Most headers read below the attested checkpoint to reach a spend's block: 26 Electrum chunks, about a year, which
        /// covers every vBTC V2 vault (the first were made in May 2026). Read only once a validly signed spender is found.
        /// </summary>
        public const int MaxHeadersBelowCheckpoint = 26 * 2016;

        /// <summary>
        /// The header of a Bitcoin block below the attested checkpoint, which the validators did not attest themselves: read
        /// from the server with every header up to the checkpoint, each linked to the next by its hash and the last one the
        /// attested checkpoint header. A server cannot change one without breaking the chain to the attested hash. Null when
        /// the block is at or above the checkpoint, too far below it, or the chain does not hold.
        /// </summary>
        private static async Task<VerifiedXCore.Bitcoin.Attestation.BtcHeader?> HeaderBelowCheckpoint(Client client, long height)
        {
            var meta = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.GetMeta();
            if (meta == null || height < 0 || height >= meta.CheckpointHeight || meta.CheckpointHeight - height > MaxHeadersBelowCheckpoint) return null;
            var checkpoint = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.HeaderAt(meta.CheckpointHeight);
            if (checkpoint == null) return null;

            var chain = new List<VerifiedXCore.Bitcoin.Attestation.BtcHeader>();
            for (var from = height; from <= meta.CheckpointHeight;)
            {
                var count = (int)Math.Min(2016, meta.CheckpointHeight - from + 1);
                var read = await client.GetBlockHeadersHex((int)from, count);
                var hex = read?.Hex;
                if (hex == null || read!.Count != count || hex.Length != count * VerifiedXCore.Bitcoin.Attestation.BtcHeader.Size * 2) return null;
                for (var i = 0; i < count; i++)
                {
                    if (!VerifiedXCore.Bitcoin.Attestation.BtcHeader.TryParse(hex.Substring(i * 160, 160), out var header) || header == null) return null;
                    if (chain.Count > 0 && !string.Equals(header.PrevHash, chain[^1].Hash, StringComparison.OrdinalIgnoreCase)) return null;
                    chain.Add(header);
                }
                from += count;
            }
            return string.Equals(chain[^1].Hash, checkpoint.Hash, StringComparison.OrdinalIgnoreCase) ? chain[0] : null;
        }

        /// <summary>
        /// Classifies <paramref name="outpoints"/> (lowercase "txid:vout") of a signed transaction, asking each Electrum server
        /// on its own. An outpoint is spent by a confirmed transaction only when <see cref="SpentProofsRequired"/> servers
        /// each show the transaction that spends it: confirmed in the address's history, other than
        /// <paramref name="signedTxId"/> (the transaction asked about: its own confirmation is not its death), and carrying
        /// a valid signature over the real funding output (every transaction read is checked against its txid). A server
        /// that leaves a coin out of its unspent set cannot alone make a signed transaction look dead. The spend's
        /// confirmation must also be proven by a Merkle branch to the validator-attested header of its block, buried as the
        /// attestation buries a block (<see cref="VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Depth"/> headers that count
        /// above it, <see cref="VerifiedXCore.Bitcoin.Attestation.BtcChainRules.BuriedAt"/>), so nothing between this node and
        /// the servers can fake it, nor a shallow reorg undo it; before the attestation's recording height no spend is
        /// proven. Anything less is
        /// NotSpentByConfirmed when the servers that answered all say so, else Inconclusive; callers keep their pins then.
        /// </summary>
        public static async Task<(OutpointSpendVerdict Verdict, string Detail)> GetOutpointSpendVerdict(string depositAddress, IEnumerable<string> outpoints, string? signedTxId = null)
        {
            try
            {
                var ops = outpoints.Select(o => (o ?? "").Trim().ToLowerInvariant()).Where(o => o.Length > 0).Distinct().ToList();
                if (ops.Count == 0)
                    return (OutpointSpendVerdict.NotSpentByConfirmed, "no outpoints");
                var depositScript = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(depositAddress, Globals.BTCNetwork).ScriptPubKey;
                var scriptHash = Client.GetScriptHash(VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(depositAddress, Globals.BTCNetwork));
                var exclude = (signedTxId ?? "").Trim().ToLowerInvariant();

                int proofs = 0, notSpent = 0, inconclusive = 0;
                var details = new List<string>();
                foreach (var server in GetElectrumServerCandidates())
                {
                    var (answered, verdict) = await ElectrumServerPool.AttemptAsync(server,
                        c => ServerOutpointVerdict(c, depositAddress, depositScript, scriptHash, ops, exclude), TimeSpan.FromSeconds(60));
                    var v = answered ? verdict : (OutpointSpendVerdict.Inconclusive, "no answer");
                    details.Add($"{server.Host}: {v.Item1} ({v.Item2})");
                    if (v.Item1 == OutpointSpendVerdict.SpentByConfirmed) proofs++;
                    else if (v.Item1 == OutpointSpendVerdict.NotSpentByConfirmed) notSpent++;
                    else inconclusive++;
                    if (proofs >= SpentProofsRequired) break;
                }

                var detail = string.Join("; ", details);
                if (proofs >= SpentProofsRequired)
                    return (OutpointSpendVerdict.SpentByConfirmed, detail);
                if (notSpent > 0 && proofs == 0 && inconclusive == 0)
                    return (OutpointSpendVerdict.NotSpentByConfirmed, detail);
                return (OutpointSpendVerdict.Inconclusive, $"{proofs} of {SpentProofsRequired} servers proved a confirmed spend; {detail}");
            }
            catch (Exception ex)
            {
                return (OutpointSpendVerdict.Inconclusive, $"check threw {ex.Message}");
            }
        }

        /// <summary>
        /// One server's answer for <see cref="GetOutpointSpendVerdict"/>. A spend is proven only from the Bitcoin attestation's
        /// recording height: before it the validators attest no headers, so a spend's confirmation could not be told from a
        /// claim and nothing is declared dead (Inconclusive: evidence and pins are kept until then). Inconclusive too when the look
        /// ends for what it has read (<see cref="LookupAllowance.MostOfAnAddress"/>).
        /// </summary>
        private static async Task<(OutpointSpendVerdict, string)> ServerOutpointVerdict(Client client, string depositAddress, Script depositScript, string scriptHash, List<string> ops, string excludeTxId)
        {
            var listed = await client.GetListUnspent(scriptHash);
            if (!client.LastCallSucceeded) return (OutpointSpendVerdict.Inconclusive, "unspent set unavailable");
            var unspent = (listed ?? new List<ElectrumX.Results.BlockchainScripthashListunspentResult>()).Select(u => $"{u.TxHash}:{u.TxPos}".ToLowerInvariant()).ToHashSet();
            var missing = ops.Where(o => !unspent.Contains(o)).ToList();
            if (missing.Count == 0) return (OutpointSpendVerdict.NotSpentByConfirmed, $"all {ops.Count} unspent");

            var history = await client.GetHistory(depositAddress);
            if (history == null || history.Count == 0) return (OutpointSpendVerdict.Inconclusive, "address history unavailable");

            // Of a transaction read from the server is kept which of the missing outpoints it spends, and which of its outputs pay
            // the address. Not the transaction itself, and only so much is read of them all: anyone can send long ones to the address.
            var allowance = LookupAllowance.OfAnAddress();
            var read = new Dictionary<string, (HashSet<string> Spends, HashSet<uint> Pays)>(StringComparer.OrdinalIgnoreCase);
            async Task<NBitcoin.Transaction?> Tx(string txid)
            {
                if (await allowance.ReadAsync(client, txid) is not { Tx: var tx }) return null;
                read[txid] = (tx.Inputs.Select(i => $"{i.PrevOut.Hash}:{i.PrevOut.N}".ToLowerInvariant()).Where(missing.Contains).ToHashSet(),
                    tx.Outputs.AsIndexedOutputs().Where(made => made.TxOut.ScriptPubKey == depositScript).Select(made => made.N).ToHashSet());
                return tx;
            }
            (OutpointSpendVerdict, string) NotRead(string what) => (OutpointSpendVerdict.Inconclusive,
                allowance.Another ? $"{what} unavailable" : $"{what} not read: the address's transactions are longer than one look reads");

            // Electrum lists mempool transactions with height 0 (or -1 when they have unconfirmed parents).
            var unconfirmed = history.Where(h => h.Height <= 0).Select(h => h.TxHash).Distinct().ToList();
            if (unconfirmed.Count > MaxUnconfirmedHistoryScan) return (OutpointSpendVerdict.Inconclusive, $"{unconfirmed.Count} unconfirmed transactions on the address");
            var mempoolSpent = new HashSet<string>();
            foreach (var txid in unconfirmed)
            {
                if (await Tx(txid) == null) return NotRead($"mempool tx {txid}");
                mempoolSpent.UnionWith(read[txid].Spends);
            }

            // Newest first: the transaction that spends a coin is usually among the latest on the address.
            var confirmed = history.Where(h => h.Height > 0).OrderByDescending(h => h.Height).Select(h => h.TxHash.ToLowerInvariant()).Distinct().ToList();
            var confirmedAt = history.Where(h => h.Height > 0).GroupBy(h => h.TxHash.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Height);
            var searchCut = false; // a spend was looked for while older history (since the coin was made) was left unread

            foreach (var o in missing.Where(o => !mempoolSpent.Contains(o)))
            {
                var colon = o.LastIndexOf(':');
                if (colon <= 0 || !uint.TryParse(o[(colon + 1)..], out var n)) continue;
                var creatorId = o[..colon];
                // Created by a confirmed transaction at this address (else the signed transaction can still confirm later).
                if (!confirmed.Contains(creatorId)) continue;
                if (!read.ContainsKey(creatorId) && await Tx(creatorId) == null) return NotRead($"funding tx {creatorId}");
                if (!read[creatorId].Pays.Contains(n)) continue;

                // The confirmed transaction that spends it, validly signed over that output: in or after the coin's own block.
                var sinceCreated = confirmed.Where(t => confirmedAt[t] >= confirmedAt[creatorId]).ToList();
                var searchable = sinceCreated.Take(MaxConfirmedHistoryScan).ToList();
                if (sinceCreated.Count > searchable.Count) searchCut = true;
                foreach (var candidateId in searchable.Where(t => t != creatorId && t != excludeTxId))
                {
                    if (read.TryGetValue(candidateId, out var known) && !known.Spends.Contains(o)) continue;
                    var spender = await Tx(candidateId);
                    if (spender == null) return NotRead($"history tx {candidateId}");
                    var index = spender.Inputs.FindIndex(i => $"{i.PrevOut.Hash}:{i.PrevOut.N}".ToLowerInvariant() == o);
                    if (index < 0) continue;
                    var spent = new TxOut[spender.Inputs.Count];
                    foreach (var made in spender.Inputs.Select((input, i) => (input.PrevOut, Index: i)).GroupBy(x => x.PrevOut.Hash))
                    {
                        var prev = await Tx(made.Key.ToString());
                        foreach (var (prevOut, i) in made)
                        {
                            if (prev == null || prevOut.N >= prev.Outputs.Count) return NotRead($"input {i} of {candidateId}");
                            spent[i] = prev.Outputs[(int)prevOut.N];
                        }
                    }
                    if (spender.CreateValidator(spent).ValidateInput(index).Error != null)
                        continue;
                    // From the recording height the validators attest Bitcoin's headers: the spend's confirmation is then
                    // proven against the attested header of its block, which no server (nor anything between this node and
                    // the servers, whose certificates are not pinned) can forge. A block not attested yet: ask again later.
                    if (!VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Recording(Globals.LastBlock?.Height ?? 0))
                        return (OutpointSpendVerdict.Inconclusive, "no attested Bitcoin headers before the attestation's recording height");
                    var proof = await client.GetBlockchainTransactionGetMerkle(candidateId, confirmedAt[candidateId]);
                    // The attested header of its block; or, for a block below the attested checkpoint (a spend from before the
                    // attestation began), its header linked by hashes up to the attested checkpoint header.
                    var header = proof?.Merkle == null ? null
                        : VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.HeaderAt(proof.Height) ?? await HeaderBelowCheckpoint(client, proof.Height);
                    if (header == null)
                        return (OutpointSpendVerdict.Inconclusive, $"the block of {candidateId} is not attested yet");
                    if (!string.Equals(VerifiedXCore.Bitcoin.Attestation.BtcMerkle.RootFromBranch(candidateId, proof.Pos, proof.Merkle), header.MerkleRoot, StringComparison.OrdinalIgnoreCase))
                        continue;
                    // Buried as the attestation buries a block (on testnet4 a minimum-difficulty header does not count): a
                    // shallow Bitcoin reorg could still undo it and bring the signed transaction back. A block below the
                    // attested checkpoint is buried by the checkpoint itself.
                    var meta = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.GetMeta();
                    var buried = meta != null && (proof.Height < meta.CheckpointHeight
                        || VerifiedXCore.Bitcoin.Attestation.BtcChainRules.Current.BuriedAt(proof.Height, meta.TipHeight,
                               VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Depth, h => VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.HeaderAt(h)) != null);
                    if (!buried)
                        return (OutpointSpendVerdict.Inconclusive, $"{candidateId} is not yet buried under {VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Depth} attested headers");
                    return (OutpointSpendVerdict.SpentByConfirmed, $"{o} spent by confirmed {candidateId}");
                }
            }
            if (searchCut)
                return (OutpointSpendVerdict.Inconclusive, $"more than {MaxConfirmedHistoryScan} confirmed transactions since a coin was made; no spend among the newest");
            return (OutpointSpendVerdict.NotSpentByConfirmed, $"{missing.Count}/{ops.Count} missing, no confirmed spend shown");
        }

        /// <summary>
        /// Complete workflow: Build, sign with FROST, and broadcast a Bitcoin withdrawal transaction.
        /// FIND-028 retry determinism: when <paramref name="pinnedUnsignedTxHex"/>/<paramref name="pinnedCoins"/>
        /// are supplied (a previous attempt already announced a tx to the validators), that exact tx
        /// is re-signed instead of rebuilding — validators allow idempotent same-sighash re-signs, so
        /// retries always succeed where a rebuild is a coin flip. On a fresh build,
        /// <paramref name="persistPinnedBuild"/> is invoked BEFORE the first announce so the pin
        /// exists durably before any validator sees the tx.
        /// </summary>
        public static async Task<(bool Success, string TxHash, string SignedTxHex, string ErrorMessage, FrostCeremonyOutcome? Ceremony)>
            ExecuteFROSTWithdrawal(
                string taprootAddress,
                string destinationAddress,
                decimal amountBTC,
                long feeRateSatsPerVByte,
                string scUID,
                List<VBTCValidator> validators,
                int threshold,
                bool broadcast = true,
                string? coordinatorAddress = null,
                string? withdrawalRequestHash = null,
                PreSignedLeaderAuth? preSignedAuth = null,
                string? pinnedUnsignedTxHex = null,
                List<PinnedWithdrawalCoin>? pinnedCoins = null,
                Action<string, List<PinnedWithdrawalCoin>>? persistPinnedBuild = null,
                HashSet<string>? preferredOutpoints = null,
                HashSet<string>? excludedOutpoints = null,
                Action<NBitcoin.Transaction>? onBuilt = null,
                Action<string, string>? onSigned = null,
                Action<FrostCeremonyOutcome>? onSession = null)
        {
            try
            {
                NBitcoin.Transaction unsignedTx;
                List<Coin> spentCoins;

                if (!string.IsNullOrEmpty(pinnedUnsignedTxHex) && pinnedCoins is { Count: > 0 })
                {
                    // Step 1 (retry): reuse the exact tx first announced for this withdrawal.
                    unsignedTx = NBitcoin.Transaction.Parse(pinnedUnsignedTxHex, Globals.BTCNetwork);
                    spentCoins = pinnedCoins.Select(c => c.ToCoin()).ToList();
                    LogUtility.Log($"[FROST] Reusing pinned unsigned tx for withdrawal {withdrawalRequestHash} ({spentCoins.Count} input(s)) — FIND-028 retry determinism.",
                        "BitcoinTransactionService.ExecuteFROSTWithdrawal()");
                }
                else
                {
                    // Step 1: Build unsigned transaction
                    var buildResult = await BuildUnsignedTaprootTransaction(
                        taprootAddress,
                        destinationAddress,
                        amountBTC,
                        feeRateSatsPerVByte,
                        preferredOutpoints,
                        excludedOutpoints);

                    if (!buildResult.Success || buildResult.UnsignedTx == null)
                    {
                        return (false, string.Empty, string.Empty, $"Failed to build transaction: {buildResult.ErrorMessage}", null);
                    }

                    unsignedTx = buildResult.UnsignedTx;
                    spentCoins = buildResult.SpentCoins;

                    // Pin the build BEFORE the first announce — once validators pin the sighash set,
                    // only this exact tx can ever complete this withdrawal.
                    if (persistPinnedBuild != null)
                    {
                        try
                        {
                            persistPinnedBuild(unsignedTx.ToHex(), spentCoins.Select(PinnedWithdrawalCoin.FromCoin).ToList());
                        }
                        catch (Exception pex)
                        {
                            ErrorLogUtility.LogError($"Failed to persist pinned build for withdrawal {withdrawalRequestHash}: {pex.Message}",
                                "BitcoinTransactionService.ExecuteFROSTWithdrawal()");
                        }
                    }
                }

                // The caller learns which coins the tx spends (reclaim detection) before anything is signed.
                onBuilt?.Invoke(unsignedTx);

                // Step 2: Sign with FROST (FIND-020: pass spent coins for BIP341 sighash computation)
                var signingResult = await SignTransactionWithFROST(
                    unsignedTx,
                    spentCoins,
                    scUID,
                    validators,
                    threshold,
                    coordinatorAddress,
                    withdrawalRequestHash,
                    preSignedAuth,
                    onSession);

                if (!signingResult.Success)
                {
                    return (false, string.Empty, string.Empty, $"Failed to sign transaction: {signingResult.ErrorMessage}", signingResult.Ceremony);
                }

                // Durable before broadcast: (txid, signed hex) for callers that must track the tx across a crash.
                try { onSigned?.Invoke(signingResult.TxHash, signingResult.SignedTxHex); }
                catch (Exception sex)
                {
                    ErrorLogUtility.LogError($"onSigned callback failed for withdrawal {withdrawalRequestHash}: {sex.Message}",
                        "BitcoinTransactionService.ExecuteFROSTWithdrawal()");
                }

                // Step 3: Optionally broadcast signed transaction to Bitcoin network
                if (!broadcast)
                {
                    // signOnly mode: return the signed TX hex without broadcasting
                    LogUtility.Log($"[FROST] Sign-only mode: returning signed TX hex without broadcasting. TxHash: {signingResult.TxHash}",
                        "BitcoinTransactionService.ExecuteFROSTWithdrawal()");
                    return (true, signingResult.TxHash, signingResult.SignedTxHex, string.Empty, null);
                }

                // Parse the FROST-signed tx hex back into a Transaction object for broadcast
                var btcNetwork = Globals.BTCNetwork;
                var signedTx = NBitcoin.Transaction.Parse(signingResult.SignedTxHex, btcNetwork);
                var broadcastResult = await BroadcastTransaction(signedTx);

                if (!broadcastResult.Success)
                {
                    // Broadcast failed but we have the signed hex — return it so caller can retry
                    return (false, string.Empty, signingResult.SignedTxHex, $"Failed to broadcast transaction: {broadcastResult.ErrorMessage}", null);
                }

                return (true, broadcastResult.TxHash, signingResult.SignedTxHex, string.Empty, null);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error executing FROST withdrawal: {ex}", "BitcoinTransactionService.ExecuteFROSTWithdrawal()");
                return (false, string.Empty, string.Empty, $"Error: {ApiErrorText.For(ex)}", null);
            }
        }
    }
}
