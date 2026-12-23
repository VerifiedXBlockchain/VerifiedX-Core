using System.Net.Http;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    public static class CasterBlockFetch
    {
        /// <summary>The longest one request to a caster for a block takes, its answer included.</summary>
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The longest a round asks the casters, one after another, for the block it could not get from the winner. Without
        /// it each caster could hold the round for three requests of the client's whole timeout, and a caster that took
        /// requests and never answered stopped the round for minutes.
        /// </summary>
        public static readonly TimeSpan FallbackDeadline = TimeSpan.FromSeconds(30);

        /// <summary>
        /// One caster's share of a round's <see cref="FallbackDeadline"/>: an even part for each of the round's
        /// <paramref name="casters"/>, and never past the round's own deadline. A caster that never answers spends its share
        /// only, so the casters after it are still asked.
        /// </summary>
        public static CancellationTokenSource ShareOf(CancellationToken round, int casters)
        {
            var share = CancellationTokenSource.CreateLinkedTokenSource(round);
            share.CancelAfter(TimeSpan.FromTicks(FallbackDeadline.Ticks / Math.Max(1, casters)));
            return share;
        }

        /// <summary>
        /// Fetches a block from a peer caster. Retries up to 3 times with 1-second delays
        /// to allow the winning caster's consensus loop time to craft and store the block.
        /// The RequestBlock endpoint only returns cached blocks (never crafts independently)
        /// to prevent fork-causing hash divergence.
        /// 
        /// FIX: Reduced from 5×2s to 3×1s because blocks typically arrive via broadcast
        /// within seconds. Also short-circuits if block arrives via broadcast during retries.
        /// </summary>
        /// <param name="cancel">The round's deadline for asking casters (<see cref="FallbackDeadline"/>): nothing more is asked once it passes.</param>
        public static async Task<Block?> TryFetchBlockAsync(Peers caster, long blockHeight, string winnerAddress, CancellationToken cancel = default)
        {
            if (caster == null || string.IsNullOrEmpty(caster.PeerIP))
                return null;

            // FIX: Short-circuit if block already arrived via broadcast
            if (Globals.LastBlock.Height >= blockHeight)
                return null;

            var ip = caster.PeerIP.Replace("::ffff:", "");
            var baseUri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/";

            if (Globals.IsBootstrapMode)
                return await GetBlockLegacyAsync(baseUri, blockHeight, cancel).ConfigureAwait(false);

            var acc = AccountData.GetLocalValidator();
            if (acc == null || acc.GetPrivKey == null)
                return null;

            // Retry loop: the winning caster may not have stored the block yet.
            // RequestBlock returns "0" until the block is ready (it no longer crafts independently).
            const int maxRetries = 3;
            const int retryDelayMs = 1000;

            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                // FIX: Check if block arrived via broadcast before each retry
                if (Globals.LastBlock.Height >= blockHeight || cancel.IsCancellationRequested)
                    return null;

                if (attempt > 0)
                {
                    try { await Task.Delay(retryDelayMs, cancel).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return null; }
                }

                // Re-sign each attempt with fresh timestamp to pass the 90-second window check
                var ts = TimeUtil.GetTime();
                var msg = ConsensusMessageFormatter.FormatRequestBlockV1(blockHeight, acc.Address, winnerAddress, ts);
                var sig = SignatureService.CreateSignature(msg, acc.GetPrivKey, acc.PublicKey);
                if (sig == "ERROR")
                    return null;

                var req = new RequestBlockRequest
                {
                    BlockHeight = blockHeight,
                    CasterAddress = acc.Address,
                    WinnerAddress = winnerAddress,
                    Timestamp = ts,
                    Signature = sig
                };

                try
                {
                    // One deadline for the request and its answer, and no more read than a block can be.
                    var responseBody = await NodeHttp.PostForShortReplyAsync(baseUri + "RequestBlock", JsonConvert.SerializeObject(req), cancel,
                        RequestTimeout, NodeHttp.MaxBlockAnswerBytes).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(responseBody) || responseBody == "0")
                        continue; // not ready yet, refused or too large: retry
                    // Judged as text before any of it is built, as the winner's own answer is: a caster passes on a
                    // block the winner served, so its answer holds no more than that one may.
                    if (ProofUtility.ServedBlockRefusal(responseBody) != null)
                        return null;

                    var block = JsonConvert.DeserializeObject<Block>(responseBody, JsonSecurityHelper.PeerObjectSettings);
                    // Served on to other casters from the round before it is staged: only the fields its height reads.
                    BlockStaging.TrimCertificate(block);
                    // A copy this node would refuse before it reads a transaction is not taken from this caster (as from
                    // the winner itself, ProofUtility.FetchedBlockRefusal); another caster may hold a sound one.
                    // Nor is a block of another height than the one asked for.
                    if (block != null)
                        return Taken(block, blockHeight);
                }
                catch
                {
                    // Network error — retry
                }
            }

            return null;
        }

        /// <summary>
        /// The block a caster answered with when it is taken, else null: of the height asked for and not refused as fetched
        /// (ProofUtility.FetchedBlockRefusal). It keeps an election record only with a certificate that holds under it
        /// (ProofUtility.KeepOnlyACertifiedRecord). The block that starts the membership chain with a run this caster would
        /// not certify is taken only when it is certified already, as one the casters committed is.
        /// </summary>
        private static Block? Taken(Block block, long blockHeight)
        {
            if (block.Height != blockHeight || ProofUtility.FetchedBlockRefusal(block, out _) != null)
                return null;
            // The certificate is read as validation reads it: under the committee the block itself is judged by.
            using (MembershipChain.Judging(block))
            {
                ProofUtility.KeepOnlyACertifiedRecord(block);
                if (MembershipChain.ActivationSigningRefusal(block) != null && !ConsensusCertificateVerifier.HasValidCertificate(block))
                    return null;
            }
            return block;
        }

        private static async Task<Block?> GetBlockLegacyAsync(string baseUri, long blockHeight, CancellationToken cancel)
        {
            try
            {
                var responseBody = await NodeHttp.GetForShortReplyAsync(baseUri + $"GetBlock/{blockHeight}", cancel, RequestTimeout, NodeHttp.MaxBlockAnswerBytes).ConfigureAwait(false);
                if (string.IsNullOrEmpty(responseBody) || responseBody == "0" || ProofUtility.ServedBlockRefusal(responseBody) != null)
                    return null;
                var block = JsonConvert.DeserializeObject<Block>(responseBody, JsonSecurityHelper.PeerObjectSettings);
                BlockStaging.TrimCertificate(block);
                return block != null ? Taken(block, blockHeight) : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
