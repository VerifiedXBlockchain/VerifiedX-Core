using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.BrowserWalletServices;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Controllers
{
    [Route("wallet")]
    [ActionFilterController] // VX-03: this controller had no API filter at all
    [ApiController]
    public class WalletController : ControllerBase
    {
        // ── HTML page ─────────────────────────────────────────────────────────────
        [HttpGet("")]
        public ContentResult Index() => Content(BrowserUIService.GetHtml(), "text/html; charset=utf-8");

        // ═══════════════════════════════════════════════════════════════════════════
        //  VFX Endpoints
        // ═══════════════════════════════════════════════════════════════════════════

        [HttpGet("api/accounts")]
        public IActionResult GetAccounts()
        {
            try { return Ok(WalletVfxService.GetAccounts()); }
            catch (Exception ex) { return StatusCode(500, new { error = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/txs/{address}")]
        public IActionResult GetTransactions(string address)
        {
            try { return Ok(WalletVfxService.GetTransactions(address)); }
            catch (Exception ex) { return StatusCode(500, new { error = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/nfts/{address}")]
        public IActionResult GetNFTs(string address, [FromQuery] long? after = null)
        {
            try
            {
                var records = WalletVfxService.GetNFTs(address, after, out var next);
                if (next != null) Response.Headers["X-Next"] = next.ToString();
                return Ok(records);
            }
            catch (Exception ex) { return StatusCode(500, new { error = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/send/vfx")]
        public async Task<IActionResult> SendVFX([FromBody] SendRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.From) || string.IsNullOrWhiteSpace(req.To) || string.IsNullOrWhiteSpace(req.Amount))
                    return BadRequest(new { success = false, message = "From, To, and Amount are required." });

                if (!decimal.TryParse(req.Amount, AmountStyle,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount <= 0)
                    return BadRequest(new { success = false, message = "Invalid amount." });

                var (success, message) = await WalletVfxService.SendVFX(req.From, req.To, amount);
                return Ok(new { success, message });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  Bitcoin / vBTC Endpoints
        // ═══════════════════════════════════════════════════════════════════════════

        [HttpGet("api/btc")]
        public IActionResult GetBitcoinAccounts()
        {
            try { return Ok(WalletVbtcService.GetBitcoinAccounts()); }
            catch (Exception ex) { return StatusCode(500, new { error = ApiErrorText.For(ex) }); }
        }

        /// <summary>ETH + vBTC.b on Base for each BTC account that has a linked EVM address (Nethereum read; respects Globals.IsTestNet defaults).</summary>
        [HttpGet("api/btc/base-balances")]
        public async Task<IActionResult> GetBitcoinBaseBalances()
        {
            try { return Ok(await WalletBtcBaseService.GetLinkedBaseBalancesAsync()); }
            catch (Exception ex) { return StatusCode(500, new { error = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/btc/link-evm")]
        public IActionResult LinkBtcEvm([FromBody] BtcLinkEvmRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.BtcAddress))
                    return BadRequest(new { success = false, message = "btcAddress is required." });

                var ok = BitcoinAccount.SetLinkedEvmAddress(req.BtcAddress, req.EvmAddress);
                if (!ok)
                    return BadRequest(new { success = false, message = "Invalid BTC address or EVM address format (expect 0x + 40 hex)." });

                return Ok(new { success = true, message = "Linked EVM address updated." });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>The address's vBTC contracts. When there are more than one answer goes over, its header X-Next is what to ask with as after for the next ones.</summary>
        [HttpGet("api/vbtc/{address}")]
        public IActionResult GetVBTC(string address, [FromQuery] long after = 0)
        {
            try
            {
                var contracts = WalletVbtcService.GetVBTCContracts(address, out var next, after);
                if (next != null) Response.Headers["X-Next"] = next.ToString();
                return Ok(contracts);
            }
            catch (Exception ex) { return StatusCode(500, new { error = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/vbtc/withdraw/request")]
        public async Task<IActionResult> VBTCWithdrawRequest([FromBody] VBTCWDRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.OwnerAddress) ||
                    string.IsNullOrWhiteSpace(req.BTCAddress) || string.IsNullOrWhiteSpace(req.Amount))
                    return BadRequest(new { success = false, message = "scUID, ownerAddress, btcAddress, and amount are required." });

                if (!decimal.TryParse(req.Amount, AmountStyle,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount <= 0)
                    return BadRequest(new { success = false, message = "Invalid amount." });

                int feeRate = 10;
                if (!string.IsNullOrWhiteSpace(req.FeeRate) && int.TryParse(req.FeeRate, out int fr) && fr > 0)
                    feeRate = fr;

                var (success, message) = await WalletVbtcService.RequestWithdrawal(req.ScUID, req.OwnerAddress, req.BTCAddress, amount, feeRate);
                // attested: the vault's signers pay the request; the wallet does not complete it.
                return Ok(new { success, message, attested = Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(req.ScUID) });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/vbtc/withdraw/complete")]
        public async Task<IActionResult> VBTCWithdrawComplete([FromBody] VBTCWDComplete req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.RequestHash))
                    return BadRequest(new { success = false, message = "scUID and requestHash are required." });

                var result = await WalletVbtcService.CompleteWithdrawal(req.ScUID, req.RequestHash);

                if (result.success)
                    return Ok(new { success = true, message = result.message, vfxTxHash = result.vfxTxHash, btcTxHash = result.btcTxHash,
                        attested = Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(req.ScUID) });
                else
                    return Ok(new { success = false, message = result.message });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/vbtc/withdraw/cancel")]
        public async Task<IActionResult> VBTCWithdrawCancel([FromBody] VBTCWDCancel req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.OwnerAddress) ||
                    string.IsNullOrWhiteSpace(req.RequestHash))
                    return BadRequest(new { success = false, message = "scUID, ownerAddress, and requestHash are required." });

                var (success, message) = await WalletVbtcService.CancelWithdrawal(req.ScUID, req.OwnerAddress, req.RequestHash);
                return Ok(new { success, message });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>Raise the Bitcoin fee of a pinned withdrawal on a vault the chain watches.</summary>
        [HttpPost("api/vbtc/withdraw/bumpfee")]
        public async Task<IActionResult> VBTCWithdrawBumpFee([FromBody] VBTCWDBump req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.OwnerAddress) || string.IsNullOrWhiteSpace(req.RequestHash))
                    return BadRequest(new { success = false, message = "scUID, ownerAddress, and requestHash are required." });
                if (!long.TryParse(req.FeeRate, out var feeRate) || feeRate <= 0)
                    return BadRequest(new { success = false, message = "Invalid fee rate." });

                var (success, message) = await WalletVbtcService.BumpWithdrawalFee(req.ScUID, req.OwnerAddress, req.RequestHash, feeRate);
                return Ok(new { success, message });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>Give up a pinned withdrawal on a vault the chain watches: its coins go back to the vault and the vBTC is refunded, less the Bitcoin fee.</summary>
        [HttpPost("api/vbtc/withdraw/release")]
        public async Task<IActionResult> VBTCWithdrawRelease([FromBody] VBTCWDBump req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.OwnerAddress) || string.IsNullOrWhiteSpace(req.RequestHash))
                    return BadRequest(new { success = false, message = "scUID, ownerAddress, and requestHash are required." });
                if (!long.TryParse(req.FeeRate, out var feeRate) || feeRate <= 0)
                    return BadRequest(new { success = false, message = "Invalid fee rate." });

                var (success, message) = await WalletVbtcService.ReleaseWithdrawal(req.ScUID, req.OwnerAddress, req.RequestHash, feeRate);
                return Ok(new { success, message });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>Where a withdrawal from a vault the chain watches stands, with its Bitcoin transaction(s).</summary>
        [HttpGet("api/vbtc/withdraw/pin/{scUID}/{requestHash}")]
        public IActionResult VBTCWithdrawPin(string scUID, string requestHash)
        {
            try
            {
                var withdrawal = WalletVbtcService.GetWithdrawalPin(scUID, requestHash);
                return Ok(new { success = withdrawal != null, withdrawal, bitcoinReporting = Bitcoin.Attestation.BtcReportDelay.Withdrawal(scUID, requestHash), message = withdrawal == null ? "No such withdrawal on a vault the chain watches." : null });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/vbtc/withdraw/status/{scUID}")]
        public IActionResult VBTCWithdrawStatus(string scUID)
        {
            try { return Ok(WalletVbtcService.GetWithdrawStatus(scUID)); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/vbtc/transfer")]
        public async Task<IActionResult> VBTCTransfer([FromBody] VBTCTransferRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.FromAddress) ||
                    string.IsNullOrWhiteSpace(req.ToAddress) || string.IsNullOrWhiteSpace(req.Amount))
                    return BadRequest(new { success = false, message = "scUID, fromAddress, toAddress, and amount are required." });

                if (!decimal.TryParse(req.Amount, AmountStyle,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount <= 0)
                    return BadRequest(new { success = false, message = "Invalid amount." });

                var (success, message) = await WalletVbtcService.TransferVBTC(req.ScUID, req.FromAddress, req.ToAddress, amount);
                return Ok(new { success, message });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  vBTC Bridge to Base Endpoints
        // ═══════════════════════════════════════════════════════════════════════════

        [HttpGet("api/vbtc/bridge/preflight/{ownerAddress}/{scUID}")]
        public async Task<IActionResult> VBTCBridgePreflight(string ownerAddress, string scUID)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(ownerAddress) || string.IsNullOrWhiteSpace(scUID))
                    return BadRequest(new { success = false, message = "ownerAddress and scUID are required." });

                var result = await WalletVbtcService.GetBridgePreflight(ownerAddress, scUID);
                return Ok(result);
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/vbtc/bridge/toBase")]
        public async Task<IActionResult> VBTCBridgeToBase([FromBody] VBTCBridgeToBaseRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.OwnerAddress) ||
                    string.IsNullOrWhiteSpace(req.Amount) || string.IsNullOrWhiteSpace(req.EvmDestination))
                    return BadRequest(new { success = false, message = "scUID, ownerAddress, amount, and evmDestination are required." });

                if (!decimal.TryParse(req.Amount, AmountStyle,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount <= 0)
                    return BadRequest(new { success = false, message = "Invalid amount." });

                var result = await WalletVbtcService.BridgeToBase(req.ScUID, req.OwnerAddress, amount, req.EvmDestination);
                return Ok(result);
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/vbtc/bridge/status/{lockId}")]
        public IActionResult VBTCBridgeLockStatus(string lockId)
        {
            try { return Ok(WalletVbtcService.GetBridgeLockStatus(lockId)); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/vbtc/bridge/submitMint/{lockId}")]
        public async Task<IActionResult> VBTCSubmitMint(string lockId)
        {
            try
            {
                // Manual mint submission removed — user-driven model now handles this automatically.
                // Use the retry endpoint instead if a bridge failed.
                return Ok(new { success = false, message = "Manual caster mint removed. Use /api/vbtc/bridge/retry to retry a failed bridge." });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/vbtc/bridge/retry/{lockId}/{ownerAddress}")]
        public async Task<IActionResult> VBTCBridgeRetry(string lockId, string ownerAddress)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(lockId) || string.IsNullOrWhiteSpace(ownerAddress))
                    return BadRequest(new { success = false, message = "lockId and ownerAddress are required." });

                var result = await WalletVbtcService.RetryBridgeMint(lockId, ownerAddress);
                return Ok(result);
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>
        /// Force retry a stuck bridge mint. Reconstructs the local tracking record from on-chain
        /// consensus state if missing, checks the Base contract to see if already minted, then
        /// collects fresh validator attestations and submits mintWithProof on Base.
        /// </summary>
        [HttpPost("api/vbtc/bridge/forceRetry/{lockId}/{ownerAddress}")]
        public async Task<IActionResult> VBTCBridgeForceRetry(string lockId, string ownerAddress)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(lockId) || string.IsNullOrWhiteSpace(ownerAddress))
                    return BadRequest(new { success = false, message = "lockId and ownerAddress are required." });

                var result = await WalletVbtcService.ForceRetryBridgeMint(lockId, ownerAddress);
                return Ok(result);
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>
        /// Refunds on Base a burn VFX recorded it cannot pay (VBTCBridgeRefundState): collects the validators' signatures and
        /// sends refundBurn from the local account whose Base address is the refund's recipient.
        /// </summary>
        [HttpPost("api/vbtc/bridge/refund/{refundId}")]
        public async Task<IActionResult> VBTCBridgeRefund(string refundId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(refundId))
                    return BadRequest(new { success = false, message = "refundId is required." });
                var (ok, txHashOrReason) = await Bitcoin.Services.UserBridgeRefundService.SubmitRefundAsync(refundId);
                return Ok(ok ? new { success = true, message = "refundBurn sent", baseTxHash = txHashOrReason } : (object)new { success = false, message = txHashOrReason });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>The refund with the validators' signatures, for a wallet that holds the recipient's key to send refundBurn itself.</summary>
        [HttpGet("api/vbtc/bridge/refund/{refundId}/signatures")]
        public async Task<IActionResult> VBTCBridgeRefundSignatures(string refundId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(refundId))
                    return BadRequest(new { success = false, message = "refundId is required." });
                var (signed, reason) = await Bitcoin.Services.UserBridgeRefundService.CollectSignaturesAsync(refundId);
                if (signed == null) return Ok(new { success = false, message = reason });
                return Ok(new
                {
                    success = true,
                    refundId = signed.Refund.RefundId,
                    to = signed.Refund.BaseBurner,
                    amountSats = signed.Refund.AmountSats,
                    chainId = signed.ChainId,
                    contract = signed.ContractAddress,
                    signatures = signed.Signatures,
                });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/vbtc/bridge/base-balance/{evmAddress}")]
        public async Task<IActionResult> VBTCBaseBalance(string evmAddress)
        {
            try
            {
                var result = await Bitcoin.Services.BaseBridgeService.GetBaseBalance(evmAddress);
                return Ok(new { success = result.Success, evmAddress, balance = result.Balance.ToString(System.Globalization.CultureInfo.InvariantCulture), message = result.Message });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  VFX Privacy / Shielded Endpoints
        // ═══════════════════════════════════════════════════════════════════════════

        [HttpGet("api/privacy/addresses")]
        public IActionResult GetShieldedAddresses()
        {
            try { return Ok(WalletPrivacyVfxService.GetShieldedAddresses()); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        // VX-03: was GET with the password as a URL segment (logged, cached, CSRF-able).
        [HttpPost("api/privacy/createShieldedAddress")]
        public IActionResult CreateShieldedAddress([FromBody] ZfxCreateRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.Address) || string.IsNullOrEmpty(req.Password))
                    return BadRequest(new { success = false, message = "address and password are required." });
                return Ok(WalletPrivacyVfxService.CreateShieldedAddress(req.Address, req.Password));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/privacy/balance/{zfxAddress}")]
        public IActionResult GetShieldedBalance(string zfxAddress)
        {
            try { return Ok(WalletPrivacyVfxService.GetShieldedBalance(zfxAddress)); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        /// <summary>
        /// An amount as a person types it: digits and one decimal point. NumberStyles.Any took a comma as a thousands
        /// separator, so "0,5" was sent as 5 (fifth review, round 19).
        /// </summary>
        internal const System.Globalization.NumberStyles AmountStyle =
            System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingWhite | System.Globalization.NumberStyles.AllowTrailingWhite;

        internal static bool TryParseAmount(string? text, out decimal amount) =>
            decimal.TryParse(text, AmountStyle, System.Globalization.CultureInfo.InvariantCulture, out amount) && amount > 0;

        // VX-03: the shield / unshield / transfer / scan / resync routes below were GET (CSRF-able by
        // any page, passwords in the query string). They sign or mutate, so they are POST with a body.
        [HttpPost("api/privacy/shield")]
        public async Task<IActionResult> ShieldVFX([FromBody] ZfxShieldRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.FromAddress) || string.IsNullOrWhiteSpace(req.ZfxAddress) || !TryParseAmount(req.Amount, out var amount))
                    return BadRequest(new { success = false, message = "fromAddress, zfxAddress and a positive amount are required." });
                return Ok(await WalletPrivacyVfxService.ShieldVFX(req.FromAddress, req.ZfxAddress, amount));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/unshield")]
        public async Task<IActionResult> UnshieldVFX([FromBody] ZfxUnshieldRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ZfxAddress) || string.IsNullOrWhiteSpace(req.ToAddress) || !TryParseAmount(req.Amount, out var amount))
                    return BadRequest(new { success = false, message = "zfxAddress, toAddress and a positive amount are required." });
                return Ok(await WalletPrivacyVfxService.UnshieldVFX(req.ZfxAddress, req.ToAddress, amount, req.Password));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/transfer")]
        public async Task<IActionResult> PrivateTransferVFX([FromBody] ZfxTransferRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.FromZfxAddress) || string.IsNullOrWhiteSpace(req.ToZfxAddress) || !TryParseAmount(req.Amount, out var amount))
                    return BadRequest(new { success = false, message = "fromZfxAddress, toZfxAddress and a positive amount are required." });
                return Ok(await WalletPrivacyVfxService.PrivateTransferVFX(req.FromZfxAddress, req.ToZfxAddress, amount, req.Password));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/scan")]
        public IActionResult ScanShieldedVFX([FromBody] ZfxScanRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return BadRequest(new { success = false, message = "zfxAddress is required." });
                return Ok(WalletPrivacyVfxService.ScanShieldedVFX(req.ZfxAddress, req.Password, req.FromBlock, req.ToBlock));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/resync")]
        public IActionResult ResyncShieldedWallet([FromBody] ZfxResyncRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return BadRequest(new { success = false, message = "zfxAddress is required." });
                return Ok(WalletPrivacyVfxService.ResyncShieldedWallet(req.ZfxAddress, req.FromHeight, req.ToHeight));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/privacy/plonkStatus")]
        public IActionResult GetPlonkStatus()
        {
            try { return Ok(WalletPrivacyVfxService.GetPlonkStatus()); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/privacy/poolState")]
        public IActionResult GetShieldedPoolState()
        {
            try { return Ok(WalletPrivacyVfxService.GetShieldedPoolState()); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  vBTC Privacy / Shielded Endpoints
        // ═══════════════════════════════════════════════════════════════════════════

        [HttpGet("api/privacy/vbtc/balance/{zfxAddress}/{scUID}")]
        public IActionResult GetShieldedVbtcBalance(string zfxAddress, string scUID)
        {
            try { return Ok(WalletPrivacyVbtcService.GetShieldedVbtcBalance(zfxAddress, scUID)); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/vbtc/shield")]
        public async Task<IActionResult> ShieldVBTC([FromBody] VBTCShieldRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.FromAddress) || string.IsNullOrWhiteSpace(req.ZfxAddress) ||
                    string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.Amount))
                    return BadRequest(new { success = false, message = "fromAddress, zfxAddress, scUID, and amount are required." });

                if (!decimal.TryParse(req.Amount, AmountStyle,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount <= 0)
                    return BadRequest(new { success = false, message = "Invalid amount." });

                return Ok(await WalletPrivacyVbtcService.ShieldVBTC(req.FromAddress, req.ZfxAddress, req.ScUID, amount));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/vbtc/unshield")]
        public async Task<IActionResult> UnshieldVBTC([FromBody] VBTCPrivacyUnshieldRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ZfxAddress) || string.IsNullOrWhiteSpace(req.ToAddress) ||
                    string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.Amount))
                    return BadRequest(new { success = false, message = "zfxAddress, toAddress, scUID, and amount are required." });

                if (!decimal.TryParse(req.Amount, AmountStyle,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount <= 0)
                    return BadRequest(new { success = false, message = "Invalid amount." });

                return Ok(await WalletPrivacyVbtcService.UnshieldVBTC(req.ZfxAddress, req.ToAddress, req.ScUID, amount, req.Password));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/vbtc/transfer")]
        public async Task<IActionResult> PrivateTransferVBTC([FromBody] VBTCPrivacyTransferRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.FromZfxAddress) || string.IsNullOrWhiteSpace(req.ToZfxAddress) ||
                    string.IsNullOrWhiteSpace(req.ScUID) || string.IsNullOrWhiteSpace(req.Amount))
                    return BadRequest(new { success = false, message = "fromZfxAddress, toZfxAddress, scUID, and amount are required." });

                if (!decimal.TryParse(req.Amount, AmountStyle,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal amount) || amount <= 0)
                    return BadRequest(new { success = false, message = "Invalid amount." });

                return Ok(await WalletPrivacyVbtcService.PrivateTransferVBTC(req.FromZfxAddress, req.ToZfxAddress, req.ScUID, amount, req.Password));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpPost("api/privacy/vbtc/scan")]
        public IActionResult ScanShieldedVBTC([FromBody] ZfxScanRequest req)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.ZfxAddress) || string.IsNullOrWhiteSpace(req.ScUID))
                    return BadRequest(new { success = false, message = "zfxAddress and scUID are required." });
                return Ok(WalletPrivacyVbtcService.ScanShieldedVBTC(req.ZfxAddress, req.ScUID, req.Password, req.FromBlock, req.ToBlock));
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        [HttpGet("api/privacy/vbtc/poolState/{scUID}")]
        public IActionResult GetVbtcShieldedPoolState(string scUID)
        {
            try { return Ok(WalletPrivacyVbtcService.GetVbtcShieldedPoolState(scUID)); }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  Base Address Derivation
        // ═══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Derives the deterministic Base (EVM) address for a given VFX address.
        /// Uses the same key derivation as validators — Keccak256 of the secp256k1 private key.
        /// </summary>
        [HttpGet("api/base-address/{vfxAddress}")]
        public IActionResult GetBaseAddress(string vfxAddress)
        {
            try
            {
                if (string.IsNullOrEmpty(vfxAddress))
                    return BadRequest(new { success = false, message = "VFX address required." });

                var baseAddress = Bitcoin.Services.ValidatorEthKeyService.DeriveBaseAddressFromAccount(vfxAddress);
                if (string.IsNullOrEmpty(baseAddress))
                    return Ok(new { success = false, message = "Could not derive Base address. Account not found or key unavailable." });

                return Ok(new { success = true, message = "Base address derived.", baseAddress = baseAddress, vfxAddress = vfxAddress });
            }
            catch (Exception ex) { return StatusCode(500, new { success = false, message = ApiErrorText.For(ex) }); }
        }
    }
}
