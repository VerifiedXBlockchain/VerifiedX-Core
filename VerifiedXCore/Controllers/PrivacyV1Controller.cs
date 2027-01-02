using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Controllers
{
    /// <summary>VFX shielded pool operations (Phase 7). Uses local <see cref="Account"/> + <c>DB_Privacy</c>; identities are VFX addresses, not numeric user ids.</summary>
    [ActionFilterController]
    [Route("privacyapi/[controller]")]
    [ApiController]
    public class PrivacyV1Controller : ControllerBase
    {
        private static string Fail(string msg) =>
            JsonConvert.SerializeObject(new { Success = false, Message = msg });

        private static string Ok(object payload) =>
            JsonConvert.SerializeObject(new { Success = true, Result = payload });

        /// <summary>Node / wallet ops: native PLONK caps, strict proof flag, params mirror size (no paths or secrets).</summary>
        [HttpGet("GetPlonkStatus")]
        public Task<string> GetPlonkStatus()
        {
            try
            {
                PLONKSetup.RefreshVerificationCapability();
                uint caps = 0;
                try
                {
                    caps = PlonkNative.plonk_capabilities();
                }
                catch
                {
                    /* older plonk_ffi without capabilities */
                }

                var envSet = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PLONKSetup.ParamsPathEnvironmentVariable));
                return Task.FromResult(Ok(new
                {
                    ProofVerificationImplemented = PLONKSetup.IsProofVerificationImplemented,
                    ProofProvingImplemented = PLONKSetup.IsProofProvingImplemented,
                    EnforcePlonkProofsForZk = Globals.EnforcePlonkProofsForZk,
                    ParamsBytesMirrored = Globals.PLONKParamsFileSize,
                    ParamsPathEnvSet = envSet,
                    NativeCapabilities = caps,
                    CapVerifyV1 = (caps & PlonkNative.CapVerifyV1) != 0,
                    CapParsePublicInputsV1 = (caps & PlonkNative.CapParsePublicInputsV1) != 0,
                    CapProveV1 = (caps & PlonkNative.CapProveV1) != 0,
                    // Fund-loss audit item 1, stage 2: what this node can do once proofs are required.
                    VfxPi2VerifyAvailable = PLONKSetup.IsVfxPi2VerifyAvailable,
                    V1ProvingAvailable = PLONKSetup.IsV1ProvingAvailable,
                    CircuitPoseidonAvailable = PoseidonV1.IsAvailable,
                    ProofRulesHeight = Globals.PrivateTxProofRulesHeight,
                    ProofRulesActive = PrivacyEpoch.ProofRulesActive((Globals.LastBlock?.Height ?? 0) + 1)
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Transparent VFX → shielded (T→Z). Signs with local account keys for <paramref name="req"/>.FromAddress.</summary>
        [HttpPost("ShieldVFX")]
        public async Task<string> ShieldVFX([FromBody] ShieldVfxRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.FromAddress))
                    return Fail("FromAddress is required.");
                if (!AddressValidateUtility.ValidateAddress(req.FromAddress))
                    return Fail("Invalid FromAddress.");
                var account = AccountData.GetSingleAccount(req.FromAddress);
                if (account == null)
                    return Fail("FromAddress not found in local wallet.");

                var nonce = AccountStateTrei.GetNextNonce(req.FromAddress);
                var ts = TimeUtil.GetTime();
                if (!VfxPrivateTransactionBuilder.TryBuildShield(
                        req.FromAddress,
                        req.ShieldAmount,
                        Globals.MinFeePerKB,
                        nonce,
                        ts,
                        req.RecipientZfxAddress,
                        req.Memo,
                        out var tx,
                        out var err,
                        DbContext.DB_Privacy))
                    return Fail(err ?? "Build failed.");

                tx!.Fee = req.TransparentFee ?? FeeCalcService.CalculateTXFee(tx);
                tx.BuildPrivate();
                var pk = account.GetPrivKey;
                if (pk == null)
                    return Fail("Cannot sign (wallet locked?).");
                var sig = SignatureService.CreateSignature(tx.Hash, pk, account.PublicKey);
                if (sig == "ERROR")
                    return Fail("Signature failed.");
                tx.Signature = sig;

                var (broadcastOk, json) = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx);

                // Save local TX record so it appears in GetPendingLocalTX / GetAllLocalTX immediately
                if (broadcastOk)
                {
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx, req.FromAddress, req.RecipientZfxAddress, req.ShieldAmount, TransactionStatus.Pending);
                }

                return json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Shielded VFX → transparent (Z→T).</summary>
        [HttpPost("UnshieldVFX")]
        public async Task<string> UnshieldVFX([FromBody] UnshieldVfxRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Fail("ZfxAddress is required.");
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Fail("No shielded wallet row for this zfx address.");
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return Fail(kmErr ?? "Keys");

                var fee = Globals.PrivateTxFixedFee;
                if (!CommitmentSelectionService.TrySelectInputs(
                        (w.UnspentCommitments ?? new List<UnspentCommitment>()).Where(c => c != null && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal)).ToList(), // VFX notes only (round 25)
                        req.TransparentAmount + fee,
                        out var inputs,
                        out _,
                        out var selErr))
                    return Fail(selErr ?? "Input selection failed.");

                using var send = NodeShutdown.BeginSend(); // notes set aside for a send that is refused would stay set aside
                // Mark spent inputs BEFORE broadcast to prevent race with auto-scanner
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, inputs, "VFX");

                var ts = TimeUtil.GetTime();
                if (!VfxPrivateTransactionBuilder.TryBuildUnshield(
                        inputs,
                        req.TransparentAmount,
                        req.TransparentToAddress,
                        keys,
                        ts,
                        out var tx,
                        out var berr,
                        DbContext.DB_Privacy))
                {
                    // Rollback: unmark spent inputs on failure
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, "VFX");
                    return Fail(berr ?? "Build failed.");
                }

                var br = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);

                if (!br.ok)
                {
                    // Rollback: unmark spent inputs on broadcast failure
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, "VFX");
                }
                else
                {
                    // Save local TX record so it appears in GetPendingLocalTX / GetAllLocalTX immediately
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx!, req.ZfxAddress, req.TransparentToAddress, req.TransparentAmount, TransactionStatus.Pending);
                }

                return br.json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Shielded VFX → shielded VFX (Z→Z).</summary>
        [HttpPost("PrivateTransferVFX")]
        public async Task<string> PrivateTransferVFX([FromBody] PrivateTransferVfxRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Fail("ZfxAddress is required.");
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Fail("No shielded wallet row for this zfx address.");
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return Fail(kmErr ?? "Keys");

                var fee = Globals.PrivateTxFixedFee;
                if (!CommitmentSelectionService.TrySelectInputs(
                        (w.UnspentCommitments ?? new List<UnspentCommitment>()).Where(c => c != null && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal)).ToList(), // VFX notes only (round 25)
                        req.PaymentAmount + fee,
                        out var inputs,
                        out _,
                        out var selErr))
                    return Fail(selErr ?? "Input selection failed.");

                using var send = NodeShutdown.BeginSend(); // notes set aside for a send that is refused would stay set aside
                // Mark spent inputs BEFORE broadcast to prevent race with auto-scanner
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, inputs, "VFX");

                var ts = TimeUtil.GetTime();
                if (!VfxPrivateTransactionBuilder.TryBuildPrivateTransfer(
                        inputs,
                        req.PaymentAmount,
                        req.RecipientZfxAddress,
                        keys,
                        ts,
                        out var tx,
                        out var berr,
                        DbContext.DB_Privacy))
                {
                    // Rollback: unmark spent inputs on failure
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, "VFX");
                    return Fail(berr ?? "Build failed.");
                }

                var br = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);

                if (!br.ok)
                {
                    // Rollback: unmark spent inputs on broadcast failure
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, "VFX");
                }
                else
                {
                    // Save local TX record so it appears in GetPendingLocalTX / GetAllLocalTX immediately
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx!, req.ZfxAddress, req.RecipientZfxAddress, req.PaymentAmount, TransactionStatus.Pending);
                }

                return br.json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Combines the two smallest unspent VFX notes into one (Z→Z to self). Call again to merge additional pairs.</summary>
        [HttpPost("ConsolidateShieldedVFX")]
        public async Task<string> ConsolidateShieldedVFX([FromBody] ConsolidateShieldedVfxRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Fail("ZfxAddress is required.");
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Fail("No shielded wallet row for this zfx address.");
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return Fail(kmErr ?? "Keys");

                var vfx = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal))
                    .OrderBy(c => c!.Amount)
                    .ThenBy(c => c!.TreePosition)
                    .Cast<UnspentCommitment>()
                    .ToList();
                if (vfx.Count < 2)
                    return Fail("Need at least two unspent VFX notes to consolidate.");

                var first = vfx[0];
                var second = vfx[1];
                var sumAmt = first.Amount + second.Amount;
                var fee = Globals.PrivateTxFixedFee;
                if (sumAmt <= fee)
                    return Fail("Combined VFX amount must exceed the fixed shielded fee.");
                var payment = sumAmt - fee;
                var inputs = first.TreePosition <= second.TreePosition
                    ? new[] { first, second }
                    : new[] { second, first };

                using var send = NodeShutdown.BeginSend(); // notes set aside for a send that is refused would stay set aside
                // Mark spent inputs BEFORE broadcast to prevent race with auto-scanner
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, inputs.ToArray(), "VFX");

                var ts = TimeUtil.GetTime();
                if (!VfxPrivateTransactionBuilder.TryBuildPrivateTransfer(
                        inputs,
                        payment,
                        w.ShieldedAddress,
                        keys,
                        ts,
                        out var tx,
                        out var berr,
                        DbContext.DB_Privacy))
                {
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs.ToArray(), "VFX");
                    return Fail(berr ?? "Build failed.");
                }

                var br = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);

                if (!br.ok)
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs.ToArray(), "VFX");
                else
                {
                    // Save local TX record for consolidation (Z→Z to self)
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx!, req.ZfxAddress, w.ShieldedAddress, payment, TransactionStatus.Pending);
                }

                return br.json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Per-asset shielded balances from local wallet row. Use <paramref name="includeCommitments"/> for a sanitized note list (no randomness).</summary>
        [HttpGet("GetShieldedBalance")]
        public Task<string> GetShieldedBalance([FromQuery] string zfxAddress, [FromQuery] bool includeCommitments = false)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(zfxAddress))
                    return Task.FromResult(Fail("zfxAddress query required."));
                var w = ShieldedWalletService.FindByZfxAddress(zfxAddress);
                if (w == null)
                    return Task.FromResult(Ok(new { ShieldedBalances = new Dictionary<string, decimal>(), UnspentCommitments = 0 }));

                var unspentOnly = w.UnspentCommitments?.Where(c => c != null && !c.IsSpent).ToList() ?? new List<UnspentCommitment>();
                var sum = unspentOnly.Sum(c => c.Amount);
                object payload = includeCommitments
                    ? new
                    {
                        w!.ShieldedBalances,
                        UnspentCommitments = unspentOnly.Count,
                        UnspentSum = sum,
                        w.LastScannedBlock,
                        w.IsViewOnly,
                        Commitments = unspentOnly
                            .Select(c => new
                            {
                                c!.Commitment,
                                c.AssetType,
                                c.Amount,
                                c.TreePosition,
                                c.BlockHeight,
                                c.IsSpent
                            })
                            .ToList()
                    }
                    : new
                    {
                        w!.ShieldedBalances,
                        UnspentCommitments = unspentOnly.Count,
                        UnspentSum = sum,
                        w.LastScannedBlock,
                        w.IsViewOnly
                    };

                return Task.FromResult(Ok(payload));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Pool state for an asset (e.g. <c>VFX</c> or <c>VBTC:uid</c>).</summary>
        [HttpGet("GetShieldedPoolState")]
        public Task<string> GetShieldedPoolState([FromQuery] string asset = "VFX")
        {
            try
            {
                var st = ShieldedPoolService.GetState(asset);
                if (st == null)
                    return Task.FromResult(Ok(new { asset, CurrentMerkleRoot = (string?)null, TotalCommitments = 0L, TotalShieldedSupply = 0.0M, LastUpdateHeight = 0L }));
                return Task.FromResult(Ok(new
                {
                    st.AssetType,
                    st.CurrentMerkleRoot,
                    st.TotalCommitments,
                    st.TotalShieldedSupply,
                    st.LastUpdateHeight
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Create a <c>zfx_</c> shielded address from a single transparent account's private key (no HD wallet required).</summary>
        [HttpPost("CreateShieldedAddressFromAccount")]
        public Task<string> CreateShieldedAddressFromAccount([FromBody] CreateShieldedAddressFromAccountRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.TransparentAddress))
                    return Task.FromResult(Fail("TransparentAddress is required."));
                if (!AddressValidateUtility.ValidateAddress(req.TransparentAddress))
                    return Task.FromResult(Fail("Invalid TransparentAddress."));
                var account = AccountData.GetSingleAccount(req.TransparentAddress);
                if (account == null)
                    return Task.FromResult(Fail("TransparentAddress not found in local wallet."));

                var accountKey = account.GetKey;
                if (string.IsNullOrWhiteSpace(accountKey))
                    return Task.FromResult(Fail("Cannot access account private key. Is the wallet locked?"));

                var keyMat = ShieldedWalletService.UpsertFromAccountKey(accountKey, req.TransparentAddress, req.WalletPassword);

                return Task.FromResult(Ok(new
                {
                    keyMat.ZfxAddress,
                    TransparentSourceAddress = req.TransparentAddress
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Derive a <c>zfx_</c> address from HD seed (local HD wallet or explicit hex).</summary>
        [HttpPost("GenerateShieldedAddress")]
        [ThisMachineOnly]
        public Task<string> GenerateShieldedAddress([FromBody] GenerateShieldedAddressRequest req)
        {
            try
            {
                if (req == null)
                    return Task.FromResult(Fail("Body required."));
                string? seedHex = null;
                if (req.UseLocalHdWallet)
                {
                    var hdw = HDWallet.HDWalletData.GetHDWallet();
                    if (hdw == null)
                        return Task.FromResult(Fail("No local HD wallet."));
                    seedHex = hdw.WalletSeed;
                }
                else
                {
                    seedHex = req.WalletSeedHex;
                }
                if (string.IsNullOrWhiteSpace(seedHex))
                    return Task.FromResult(Fail("WalletSeedHex or UseLocalHdWallet required."));

                var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, req.CoinType, req.AddressIndex);
                return Task.FromResult(Ok(new
                {
                    m.ZfxAddress,
                    DerivationPath = ShieldedHdDerivation.FormatDerivationPath(req.CoinType, req.AddressIndex),
                    CoinType = req.CoinType,
                    AddressIndex = req.AddressIndex
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Scan blocks for notes decryptable with wallet encryption key; updates local wallet row.</summary>
        [HttpPost("ScanShielded")]
        public Task<string> ScanShielded([FromBody] ScanShieldedRequest req) =>
            ShieldedWalletLock.Holding(req?.ZfxAddress, () => ScanShieldedCore(req!)); // the wallet's lock: a scan wrote over the auto-scanner's changes made meanwhile (round 25)

        private Task<string> ScanShieldedCore(ScanShieldedRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Task.FromResult(Fail("ZfxAddress required."));
                if (req.ToHeight < req.FromHeight)
                    return Task.FromResult(Fail("ToHeight must be >= FromHeight."));
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Task.FromResult(Fail("No shielded wallet row for this zfx address."));

                // Scanning only needs the encryption private key (derived from viewing key).
                // Fall back to full key material if password is provided (backwards compat).
                ShieldedKeyMaterial keys;
                if (!string.IsNullOrEmpty(req.WalletPassword))
                {
                    if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var fullKeys, out var kmErr))
                        return Task.FromResult(Fail(kmErr ?? "Keys"));
                    keys = fullKeys;
                }
                else
                {
                    if (!PrivacyApiHelper.TryGetViewingKeyMaterial(w, out var viewKeys, out var vkErr))
                        return Task.FromResult(Fail(vkErr ?? "Cannot derive viewing keys."));
                    keys = viewKeys;
                }

                var blocks = new List<Block>();
                for (var h = req.FromHeight; h <= req.ToHeight; h++)
                {
                    var b = BlockchainData.GetBlockByHeight(h);
                    if (b != null)
                        blocks.Add(b);
                }

                var merged = new HashSet<string>(StringComparer.Ordinal);
                foreach (var u in w.UnspentCommitments ?? new List<UnspentCommitment>())
                {
                    if (!string.IsNullOrEmpty(u.Commitment))
                        merged.Add(PrivacyApiHelper.NoteIdentity(u));
                }

                // Build a set of wallet commitment strings for spent detection
                var walletCommitmentStrings = new HashSet<string>(
                    (w.UnspentCommitments ?? new List<UnspentCommitment>())
                        .Where(uc => uc != null && !uc.IsSpent && !string.IsNullOrEmpty(uc.Commitment))
                        .Select(uc => uc.Commitment),
                    StringComparer.Ordinal);

                var notesFound = 0;
                var notesMarkedSpent = 0;
                var transactionsScanned = 0;
                foreach (var block in blocks)
                {
                    if (block.Transactions == null)
                        continue;
                    foreach (var tx in block.Transactions)
                    {
                        transactionsScanned++;
                        if (tx?.Data == null || !PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType) || !PrivateTxPayloadCodec.TryDecode(tx.Data, out var payload, out _))
                            continue;
                        if (payload == null)
                            continue;

                        // --- Mark wallet notes consumed by this tx's nullifiers (each note's own; round 22) ---
                        foreach (var uc in w.UnspentCommitments ?? new List<UnspentCommitment>())
                        {
                            if (uc == null || uc.IsSpent || string.IsNullOrEmpty(uc.Commitment))
                                continue;
                            if (!PrivacyApiHelper.SpendsWalletNote(tx, payload, uc, keys, block.Height))
                                continue;
                            uc.IsSpent = true;
                            notesMarkedSpent++;
                            var assetKey = uc.AssetType ?? "";
                            if (w.ShieldedBalances.ContainsKey(assetKey))
                                w.ShieldedBalances[assetKey] -= uc.Amount;
                        }

                        // --- Detect new incoming notes ---
                        if (payload.Outs == null)
                            continue;
                        foreach (var o in payload.Outs)
                        {
                            if (string.IsNullOrWhiteSpace(o.EncryptedNoteB64))
                                continue;
                            byte[] enc;
                            try
                            {
                                enc = Convert.FromBase64String(o.EncryptedNoteB64);
                            }
                            catch
                            {
                                continue;
                            }
                            if (!ShieldedNoteEncryption.TryOpen(enc, keys.EncryptionPrivateKey32, out var plain, out _))
                                continue;
                            if (!ShieldedPlainNoteCodec.TryDeserializeUtf8(plain, out var note, out _) || note == null)
                                continue;
                            var c = o.CommitmentB64;
                            if (string.IsNullOrEmpty(c) || merged.Contains(PrivacyApiHelper.NoteIdentity(c, note.Amount, note.RandomnessB64)))
                                continue;
                            byte[] r32 = Array.Empty<byte>();
                            if (!string.IsNullOrEmpty(note.RandomnessB64))
                            {
                                try
                                {
                                    r32 = Convert.FromBase64String(note.RandomnessB64);
                                }
                                catch { /* ignore */ }
                            }


                            w.UnspentCommitments ??= new List<UnspentCommitment>();
                            if (!PrivacyApiHelper.NoteMatchesOutput(o, note.Amount, r32, keys, note.AssetType, out var matchedPos)) continue; // the note is the output it came with (round 22)
                            merged.Add(PrivacyApiHelper.NoteIdentity(c, note.Amount, note.RandomnessB64)); // seen once it matched: a copy that does not match hid the real output (round 24)
                            notesFound++;
                            w.UnspentCommitments.Add(new UnspentCommitment
                            {
                                Commitment = c,
                                AssetType = note.AssetType ?? "",
                                Amount = note.Amount,
                                Randomness = r32,
                                TreePosition = matchedPos, // the matched leaf's (round 25)
                                BlockHeight = block.Height,
                                IsSpent = false
                            });
                            var key = note.AssetType ?? "";
                            if (!w.ShieldedBalances.ContainsKey(key))
                                w.ShieldedBalances[key] = 0;
                            w.ShieldedBalances[key] += note.Amount;
                        }
                    }
                }
                w.LastScannedBlock = Math.Max(w.LastScannedBlock, req.ToHeight);
                ShieldedWalletService.Upsert(w);

                return Task.FromResult(Ok(new
                {
                    NotesFound = notesFound,
                    NotesMarkedSpent = notesMarkedSpent,
                    LastScannedBlock = w.LastScannedBlock,
                    BlocksScanned = blocks.Count,
                    TransactionsScanned = transactionsScanned,
                    FromHeight = req.FromHeight,
                    ToHeight = req.ToHeight
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>
        /// Wipes the wallet's cached notes and balances, then rescans from <paramref name="req"/>.FromHeight
        /// to current chain height, rebuilding from scratch. Use this to fix corrupted/inflated balances.
        /// </summary>
        [HttpPost("ResyncShieldedWallet")]
        public Task<string> ResyncShieldedWallet([FromBody] ResyncShieldedWalletRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Task.FromResult(Fail("ZfxAddress required."));

                long toHeight = req.ToHeight > 0 ? req.ToHeight : Globals.LastBlock.Height;
                long fromHeight = req.FromHeight >= 0 ? req.FromHeight : 0;

                var result = PrivacyApiHelper.ResyncShieldedWallet(req.ZfxAddress, fromHeight, toHeight);

                if (!result.Success)
                    return Task.FromResult(Fail(result.Error ?? "Resync failed."));

                return Task.FromResult(Ok(new
                {
                    result.BlocksScanned,
                    result.TransactionsScanned,
                    result.NotesFound,
                    result.NotesMarkedSpent,
                    result.LastScannedBlock,
                    result.FinalBalance,
                    result.FinalUnspentCount,
                    FromHeight = fromHeight,
                    ToHeight = toHeight
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>
        /// Export the 32-byte viewing key (Base64). It is spend-capable, not watch-only (PrivacyApiHelper.TryExportSpendCapableViewingKey),
        /// so it needs the wallet password and the response says it can spend.
        /// </summary>
        [HttpPost("ExportViewingKey")]
        public Task<string> ExportViewingKey([FromBody] ExportViewingKeyRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Task.FromResult(Fail("ZfxAddress required."));
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Task.FromResult(Fail("Wallet not found."));
                if (!PrivacyApiHelper.TryExportSpendCapableViewingKey(w, req.WalletPassword, out var vk, out var err))
                    return Task.FromResult(Fail(err ?? "Viewing key not exported."));
                return Task.FromResult(Ok(new { ViewingKeyBase64 = vk, CanSpend = true, Warning = PrivacyApiHelper.ViewingKeySpendWarning }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Import view-only wallet from viewing key + zfx address. The key can spend (<see cref="ExportViewingKey"/>), so this
        /// answers on the node's own machine only, like every import of a key.</summary>
        [HttpPost("ImportViewingKey")]
        [ThisMachineOnly]
        public Task<string> ImportViewingKey([FromBody] ImportViewingKeyRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Task.FromResult(Fail("ZfxAddress required."));
                byte[] vk;
                try
                {
                    vk = Convert.FromBase64String(req.ViewingKeyBase64);
                }
                catch
                {
                    return Task.FromResult(Fail("ViewingKeyBase64 invalid."));
                }
                if (vk.Length != 32)
                    return Task.FromResult(Fail("Viewing key must be 32 bytes."));

                // The key must be this address's own: any other produced a wallet that sees nothing and, imported over a
                // spendable row, replaced its viewing key while the row kept its spend key.
                if (!PrivateRawTxService.TryKeyMaterial(req.ZfxAddress, vk, out _, out var bindErr))
                    return Task.FromResult(Fail(bindErr ?? "The viewing key does not belong to this zfx address."));

                var existing = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (existing?.SpendingKey != null && existing.SpendingKey.Length > 0)
                    return Task.FromResult(Ok(new { Message = "This node already holds the spendable wallet for this address; nothing imported." }));

                var row = new ShieldedWallet
                {
                    ShieldedAddress = req.ZfxAddress,
                    TransparentSourceAddress = req.TransparentSourceAddress,
                    ViewingKey = vk,
                    IsViewOnly = true,
                    SpendingKey = null,
                    ShieldedBalances = new Dictionary<string, decimal>(),
                    UnspentCommitments = new List<UnspentCommitment>(),
                    LastScannedBlock = 0
                };
                ShieldedWalletService.Upsert(row);
                return Task.FromResult(Ok(new { Message = "Imported view-only wallet." }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  Raw shielded VFX (externally held keys: web wallet and integrators)
        //  Build here (the node reads the pool and runs the prover), sign / submit there.
        //  Shield: GetRawShieldTxData → sign Hash → SendRawPrivateTx { Hash, Signature }.
        //  Unshield / transfer: GetRaw*TxData (zfx + viewing key) → SendRawPrivateTx { Hash }.
        // ═══════════════════════════════════════════════════════════════════════════

        /// <summary>Unsigned, proven T→Z shield for a FromAddress this node does not hold. Sign the Hash and submit via SendRawPrivateTx.</summary>
        [HttpPost("GetRawShieldTxData")]
        public Task<string> GetRawShieldTxData([FromBody] RawShieldVfxRequest req)
        {
            try
            {
                if (req == null)
                    return Task.FromResult(Fail("Request body is required."));
                var r = PrivateRawTxService.BuildShield(req.FromAddress, req.RecipientZfxAddress, req.ShieldAmount, req.Memo, req.TransparentFee, DbContext.DB_Privacy);
                return Task.FromResult(r.Success ? Ok(r) : Fail(r.Message ?? "Build failed."));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>
        /// Stateless scan: the VFX notes a viewing key can open (position, spent / pending / spendable, randomness). Needs no
        /// wallet row on this node. The viewing key is spend authority: send it only to a node you trust, over TLS.
        /// </summary>
        [HttpPost("GetShieldedNotesRaw")]
        public Task<string> GetShieldedNotesRaw([FromBody] RawShieldedNotesRequest req)
        {
            try
            {
                if (req == null)
                    return Task.FromResult(Fail("Request body is required."));
                if (!PrivateRawTxService.TryParseKey32(req.ViewingKey, out var vk, out var kErr))
                    return Task.FromResult(Fail(kErr ?? "Invalid viewing key."));
                var r = PrivateRawTxService.ScanNotes(req.ZfxAddress, vk, req.FromHeight, req.ToHeight, req.IncludeSpent, DbContext.DB_Privacy);
                return Task.FromResult(r.Success ? Ok(r) : Fail(r.Message ?? "Scan failed."));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Complete, proven Z→T unshield from the caller's notes (found by viewing key). No signature; submit the Hash via SendRawPrivateTx.</summary>
        [HttpPost("GetRawUnshieldTxData")]
        public Task<string> GetRawUnshieldTxData([FromBody] RawUnshieldVfxRequest req)
        {
            try
            {
                if (req == null)
                    return Task.FromResult(Fail("Request body is required."));
                if (!PrivateRawTxService.TryParseKey32(req.ViewingKey, out var vk, out var kErr))
                    return Task.FromResult(Fail(kErr ?? "Invalid viewing key."));
                var r = PrivateRawTxService.BuildUnshield(req.ZfxAddress, vk, req.TransparentToAddress, req.TransparentAmount, req.InputCommitments, DbContext.DB_Privacy);
                return Task.FromResult(r.Success ? Ok(r) : Fail(r.Message ?? "Build failed."));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Complete, proven Z→Z private transfer (pay another zfx address, or your own to consolidate). No signature; submit the Hash via SendRawPrivateTx.</summary>
        [HttpPost("GetRawPrivateTransferTxData")]
        public Task<string> GetRawPrivateTransferTxData([FromBody] RawPrivateTransferVfxRequest req)
        {
            try
            {
                if (req == null)
                    return Task.FromResult(Fail("Request body is required."));
                if (!PrivateRawTxService.TryParseKey32(req.ViewingKey, out var vk, out var kErr))
                    return Task.FromResult(Fail(kErr ?? "Invalid viewing key."));
                var r = PrivateRawTxService.BuildPrivateTransfer(req.ZfxAddress, vk, req.RecipientZfxAddress, req.PaymentAmount, req.InputCommitments, DbContext.DB_Privacy);
                return Task.FromResult(r.Success ? Ok(r) : Fail(r.Message ?? "Build failed."));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Dry run: the node's full verifier on a built transaction (with the signature for a shield), nothing broadcast.</summary>
        [HttpPost("VerifyRawPrivateTx")]
        public async Task<string> VerifyRawPrivateTx([FromBody] RawPrivateTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash))
                    return Fail("Hash is required.");
                var (ok, message) = await PrivateRawTxService.VerifyAsync(body.Hash, body.Signature);
                return ok ? Ok(new { Hash = body.Hash, Message = "Transaction verifies." }) : Fail(message);
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Submit a built transaction: shield with { Hash, Signature }, unshield / transfer with { Hash }.</summary>
        [HttpPost("SendRawPrivateTx")]
        public async Task<string> SendRawPrivateTx([FromBody] RawPrivateTxSubmission body)
        {
            try
            {
                if (body == null || string.IsNullOrWhiteSpace(body.Hash))
                    return Fail("Hash is required.");
                var (ok, message, hash) = await PrivateRawTxService.SendAsync(body.Hash, body.Signature);
                return ok ? Ok(new { Hash = hash, Message = message }) : Fail(message);
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        // ═══════════════════════════════════════════════════════════════════════════
        //  vBTC Shielded Pool Operations
        // ═══════════════════════════════════════════════════════════════════════════

        /// <summary>Transparent vBTC → shielded (T→Z). Burns vBTC on the transparent side and creates a shielded commitment.</summary>
        [HttpPost("ShieldVBTC")]
        public async Task<string> ShieldVBTC([FromBody] ShieldVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.FromAddress))
                    return Fail("FromAddress is required.");
                if (string.IsNullOrWhiteSpace(req.VbtcContractUid))
                    return Fail("VbtcContractUid is required.");
                if (!AddressValidateUtility.ValidateAddress(req.FromAddress))
                    return Fail("Invalid FromAddress.");
                var account = AccountData.GetSingleAccount(req.FromAddress);
                if (account == null)
                    return Fail("FromAddress not found in local wallet.");

                var nonce = AccountStateTrei.GetNextNonce(req.FromAddress);
                var ts = TimeUtil.GetTime();
                if (!VbtcPrivateTransactionBuilder.TryBuildShield(
                        req.FromAddress,
                        req.VbtcContractUid,
                        req.VbtcAmount,
                        Globals.MinFeePerKB,
                        nonce,
                        ts,
                        req.RecipientZfxAddress,
                        req.Memo,
                        out var tx,
                        out var err,
                        DbContext.DB_Privacy))
                    return Fail(err ?? "Build failed.");

                tx!.Fee = req.TransparentFee ?? FeeCalcService.CalculateTXFee(tx);
                tx.BuildPrivate();
                var pk = account.GetPrivKey;
                if (pk == null)
                    return Fail("Cannot sign (wallet locked?).");
                var sig = SignatureService.CreateSignature(tx.Hash, pk, account.PublicKey);
                if (sig == "ERROR")
                    return Fail("Signature failed.");
                tx.Signature = sig;

                var (broadcastOk2, json) = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx);

                // Save local TX record so it appears in GetPendingLocalTX / GetAllLocalTX immediately
                if (broadcastOk2)
                {
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx, req.FromAddress, req.RecipientZfxAddress, req.VbtcAmount, TransactionStatus.Pending);
                }

                return json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Shielded vBTC → transparent (Z→T). Requires both vBTC inputs and a VFX fee input.</summary>
        [HttpPost("UnshieldVBTC")]
        public async Task<string> UnshieldVBTC([FromBody] UnshieldVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Fail("ZfxAddress is required.");
                if (string.IsNullOrWhiteSpace(req.VbtcContractUid))
                    return Fail("VbtcContractUid is required.");
                if (string.IsNullOrWhiteSpace(req.TransparentToAddress))
                    return Fail("TransparentToAddress is required.");
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Fail("No shielded wallet row for this zfx address.");
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return Fail(kmErr ?? "Keys");

                var asset = VbtcPrivacyAsset.FormatAssetKey(req.VbtcContractUid);
                var fee = Globals.PrivateTxFixedFee;

                // Select vBTC inputs for the amount
                var vbtcCommitments = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, asset, StringComparison.Ordinal))
                    .ToList();

                if (!CommitmentSelectionService.TrySelectInputs(
                        vbtcCommitments,
                        req.TransparentVbtcAmount,
                        out var inputs,
                        out _,
                        out var selErr))
                    return Fail(selErr ?? "vBTC input selection failed.");

                // Select a VFX fee input (single note >= fee)
                var vfxNotes = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal))
                    .OrderByDescending(c => c.Amount)
                    .ToList();
                if (!vfxNotes.Any(n => n.Amount >= fee))
                    return Fail($"No VFX note with sufficient balance to cover the fixed ZK fee of {fee} VFX.");
                var vfxFeeInput = vfxNotes.First(n => n.Amount >= fee);

                using var send = NodeShutdown.BeginSend(); // notes set aside for a send that is refused would stay set aside
                // Mark spent inputs BEFORE broadcast to prevent race with auto-scanner
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, inputs, asset);
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");

                var ts = TimeUtil.GetTime();
                if (!VbtcPrivateTransactionBuilder.TryBuildUnshield(
                        req.VbtcContractUid,
                        inputs,
                        req.TransparentVbtcAmount,
                        req.TransparentToAddress,
                        keys,
                        ts,
                        out var tx,
                        out var berr,
                        vfxFeeInput,
                        DbContext.DB_Privacy))
                {
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, asset);
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");
                    return Fail(berr ?? "Build failed.");
                }

                var br = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);

                if (!br.ok)
                {
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, asset);
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");
                }
                else
                {
                    // Save local TX record so it appears in GetPendingLocalTX / GetAllLocalTX immediately
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx!, req.ZfxAddress, req.TransparentToAddress, req.TransparentVbtcAmount, TransactionStatus.Pending);
                }

                return br.json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Shielded vBTC → shielded vBTC (Z→Z). Requires both vBTC inputs and a VFX fee input.</summary>
        [HttpPost("PrivateTransferVBTC")]
        public async Task<string> PrivateTransferVBTC([FromBody] PrivateTransferVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Fail("ZfxAddress is required.");
                if (string.IsNullOrWhiteSpace(req.VbtcContractUid))
                    return Fail("VbtcContractUid is required.");
                if (string.IsNullOrWhiteSpace(req.RecipientZfxAddress))
                    return Fail("RecipientZfxAddress is required.");
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Fail("No shielded wallet row for this zfx address.");
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return Fail(kmErr ?? "Keys");

                var asset = VbtcPrivacyAsset.FormatAssetKey(req.VbtcContractUid);
                var fee = Globals.PrivateTxFixedFee;

                // Select vBTC inputs
                var vbtcCommitments = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, asset, StringComparison.Ordinal))
                    .ToList();

                if (!CommitmentSelectionService.TrySelectInputs(
                        vbtcCommitments,
                        req.PaymentAmount,
                        out var inputs,
                        out _,
                        out var selErr))
                    return Fail(selErr ?? "vBTC input selection failed.");

                // Select a VFX fee input (single note >= fee)
                var vfxNotes = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal))
                    .OrderByDescending(c => c.Amount)
                    .ToList();
                if (!vfxNotes.Any(n => n.Amount >= fee))
                    return Fail($"No VFX note with sufficient balance to cover the fixed ZK fee of {fee} VFX.");
                var vfxFeeInput = vfxNotes.First(n => n.Amount >= fee);

                using var send = NodeShutdown.BeginSend(); // notes set aside for a send that is refused would stay set aside
                // Mark spent inputs BEFORE broadcast to prevent race with auto-scanner
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, inputs, asset);
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");

                var ts = TimeUtil.GetTime();
                if (!VbtcPrivateTransactionBuilder.TryBuildPrivateTransfer(
                        req.VbtcContractUid,
                        inputs,
                        req.PaymentAmount,
                        req.RecipientZfxAddress,
                        keys,
                        ts,
                        out var tx,
                        out var berr,
                        vfxFeeInput,
                        DbContext.DB_Privacy))
                {
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, asset);
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");
                    return Fail(berr ?? "Build failed.");
                }

                var br = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);

                if (!br.ok)
                {
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs, asset);
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");
                }
                else
                {
                    // Save local TX record so it appears in GetPendingLocalTX / GetAllLocalTX immediately
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx!, req.ZfxAddress, req.RecipientZfxAddress, req.PaymentAmount, TransactionStatus.Pending);
                }

                return br.json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Combines the two smallest unspent vBTC notes into one (Z→Z to self). Requires a VFX fee input. Call again to merge additional pairs.</summary>
        [HttpPost("ConsolidateShieldedVBTC")]
        public async Task<string> ConsolidateShieldedVBTC([FromBody] ConsolidateShieldedVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Fail("ZfxAddress is required.");
                if (string.IsNullOrWhiteSpace(req.VbtcContractUid))
                    return Fail("VbtcContractUid is required.");
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Fail("No shielded wallet row for this zfx address.");
                if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var keys, out var kmErr))
                    return Fail(kmErr ?? "Keys");

                var asset = VbtcPrivacyAsset.FormatAssetKey(req.VbtcContractUid);
                var fee = Globals.PrivateTxFixedFee;

                var vbtcNotes = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, asset, StringComparison.Ordinal))
                    .OrderBy(c => c!.Amount)
                    .ThenBy(c => c!.TreePosition)
                    .Cast<UnspentCommitment>()
                    .ToList();
                if (vbtcNotes.Count < 2)
                    return Fail("Need at least two unspent vBTC notes to consolidate.");

                var first = vbtcNotes[0];
                var second = vbtcNotes[1];
                var sumAmt = first.Amount + second.Amount;
                var inputs = first.TreePosition <= second.TreePosition
                    ? new[] { first, second }
                    : new[] { second, first };

                // Select a VFX fee input (single note >= fee)
                var vfxNotes = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, "VFX", StringComparison.Ordinal))
                    .OrderByDescending(c => c.Amount)
                    .ToList();
                if (!vfxNotes.Any(n => n.Amount >= fee))
                    return Fail($"No VFX note with sufficient balance to cover the fixed ZK fee of {fee} VFX.");
                var vfxFeeInput = vfxNotes.First(n => n.Amount >= fee);

                using var send = NodeShutdown.BeginSend(); // notes set aside for a send that is refused would stay set aside
                // Mark spent inputs BEFORE broadcast
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, inputs.ToArray(), asset);
                PrivacyApiHelper.MarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");

                var ts = TimeUtil.GetTime();
                if (!VbtcPrivateTransactionBuilder.TryBuildPrivateTransfer(
                        req.VbtcContractUid,
                        inputs,
                        sumAmt,
                        w.ShieldedAddress,
                        keys,
                        ts,
                        out var tx,
                        out var berr,
                        vfxFeeInput,
                        DbContext.DB_Privacy))
                {
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs.ToArray(), asset);
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");
                    return Fail(berr ?? "Build failed.");
                }

                var br = await PrivacyApiHelper.BroadcastVerifiedPrivateTxAsync(tx!);

                if (!br.ok)
                {
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, inputs.ToArray(), asset);
                    PrivacyApiHelper.UnmarkInputsSpentLocally(req.ZfxAddress, new[] { vfxFeeInput }, "VFX");
                }
                else
                {
                    // Save local TX record for vBTC consolidation (Z→Z to self)
                    await PrivacyApiHelper.SavePrivacyTxLocally(
                        tx!, req.ZfxAddress, w.ShieldedAddress, sumAmt, TransactionStatus.Pending);
                }

                return br.json;
            }
            catch (Exception ex)
            {
                return Fail(ApiErrorText.For(ex));
            }
        }

        /// <summary>Per-asset shielded vBTC balance from local wallet row for a specific contract UID.</summary>
        [HttpGet("GetShieldedVbtcBalance")]
        public Task<string> GetShieldedVbtcBalance([FromQuery] string zfxAddress, [FromQuery] string vbtcContractUid, [FromQuery] bool includeCommitments = false)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(zfxAddress))
                    return Task.FromResult(Fail("zfxAddress query required."));
                if (string.IsNullOrWhiteSpace(vbtcContractUid))
                    return Task.FromResult(Fail("vbtcContractUid query required."));
                var w = ShieldedWalletService.FindByZfxAddress(zfxAddress);
                if (w == null)
                    return Task.FromResult(Ok(new { ShieldedVbtcBalance = 0M, UnspentCommitments = 0 }));

                var asset = VbtcPrivacyAsset.FormatAssetKey(vbtcContractUid);
                var unspentOnly = (w.UnspentCommitments ?? new List<UnspentCommitment>())
                    .Where(c => c != null && !c.IsSpent && string.Equals(c.AssetType, asset, StringComparison.Ordinal))
                    .ToList();
                var sum = unspentOnly.Sum(c => c.Amount);

                object payload = includeCommitments
                    ? new
                    {
                        VbtcContractUid = vbtcContractUid,
                        AssetKey = asset,
                        ShieldedVbtcBalance = sum,
                        UnspentCommitments = unspentOnly.Count,
                        w.LastScannedBlock,
                        w.IsViewOnly,
                        Commitments = unspentOnly
                            .Select(c => new
                            {
                                c!.Commitment,
                                c.AssetType,
                                c.Amount,
                                c.TreePosition,
                                c.BlockHeight,
                                c.IsSpent
                            })
                            .ToList()
                    }
                    : new
                    {
                        VbtcContractUid = vbtcContractUid,
                        AssetKey = asset,
                        ShieldedVbtcBalance = sum,
                        UnspentCommitments = unspentOnly.Count,
                        w.LastScannedBlock,
                        w.IsViewOnly
                    };

                return Task.FromResult(Ok(payload));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Pool state for a vBTC contract (asset key <c>VBTC:{uid}</c>).</summary>
        [HttpGet("GetVbtcShieldedPoolState")]
        public Task<string> GetVbtcShieldedPoolState([FromQuery] string vbtcContractUid)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(vbtcContractUid))
                    return Task.FromResult(Fail("vbtcContractUid query required."));
                var asset = VbtcPrivacyAsset.FormatAssetKey(vbtcContractUid);
                var st = ShieldedPoolService.GetState(asset);
                if (st == null)
                    return Task.FromResult(Ok(new { VbtcContractUid = vbtcContractUid, AssetType = asset, CurrentMerkleRoot = (string?)null, TotalCommitments = 0L, TotalShieldedSupply = 0.0M, LastUpdateHeight = 0L }));
                return Task.FromResult(Ok(new
                {
                    VbtcContractUid = vbtcContractUid,
                    st.AssetType,
                    st.CurrentMerkleRoot,
                    st.TotalCommitments,
                    st.TotalShieldedSupply,
                    st.LastUpdateHeight
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>Scan blocks for vBTC notes decryptable with wallet encryption key; updates local wallet row. Scoped to a specific vBTC contract UID.</summary>
        [HttpPost("ScanShieldedVBTC")]
        public Task<string> ScanShieldedVBTC([FromBody] ScanShieldedVbtcRequest req) =>
            ShieldedWalletLock.Holding(req?.ZfxAddress, () => ScanShieldedVBTCCore(req!)); // the wallet's lock: a scan wrote over the auto-scanner's changes made meanwhile (round 25)

        private Task<string> ScanShieldedVBTCCore(ScanShieldedVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Task.FromResult(Fail("ZfxAddress required."));
                if (string.IsNullOrWhiteSpace(req.VbtcContractUid))
                    return Task.FromResult(Fail("VbtcContractUid required."));
                if (req.ToHeight < req.FromHeight)
                    return Task.FromResult(Fail("ToHeight must be >= FromHeight."));
                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Task.FromResult(Fail("No shielded wallet row for this zfx address."));

                ShieldedKeyMaterial keys;
                if (!string.IsNullOrEmpty(req.WalletPassword))
                {
                    if (!PrivacyApiHelper.TryGetKeyMaterial(w, req.WalletPassword, out var fullKeys, out var kmErr))
                        return Task.FromResult(Fail(kmErr ?? "Keys"));
                    keys = fullKeys;
                }
                else
                {
                    if (!PrivacyApiHelper.TryGetViewingKeyMaterial(w, out var viewKeys, out var vkErr))
                        return Task.FromResult(Fail(vkErr ?? "Cannot derive viewing keys."));
                    keys = viewKeys;
                }

                var asset = VbtcPrivacyAsset.FormatAssetKey(req.VbtcContractUid);
                var blocks = new List<Block>();
                for (var h = req.FromHeight; h <= req.ToHeight; h++)
                {
                    var b = BlockchainData.GetBlockByHeight(h);
                    if (b != null)
                        blocks.Add(b);
                }

                var merged = new HashSet<string>(StringComparer.Ordinal);
                foreach (var u in w.UnspentCommitments ?? new List<UnspentCommitment>())
                {
                    if (!string.IsNullOrEmpty(u.Commitment))
                        merged.Add(PrivacyApiHelper.NoteIdentity(u));
                }

                var walletCommitmentStrings = new HashSet<string>(
                    (w.UnspentCommitments ?? new List<UnspentCommitment>())
                        .Where(uc => uc != null && !uc.IsSpent && !string.IsNullOrEmpty(uc.Commitment)
                            && string.Equals(uc.AssetType, asset, StringComparison.Ordinal))
                        .Select(uc => uc.Commitment),
                    StringComparer.Ordinal);

                var notesFound = 0;
                var notesMarkedSpent = 0;
                var transactionsScanned = 0;
                foreach (var block in blocks)
                {
                    if (block.Transactions == null)
                        continue;
                    foreach (var tx in block.Transactions)
                    {
                        transactionsScanned++;
                        if (tx?.Data == null || !PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType) || !PrivateTxPayloadCodec.TryDecode(tx.Data, out var payload, out _))
                            continue;
                        if (payload == null)
                            continue;

                        // Mark wallet notes consumed by this tx's nullifiers (each note's own; round 22)
                        foreach (var uc in w.UnspentCommitments ?? new List<UnspentCommitment>())
                        {
                            if (uc == null || uc.IsSpent || string.IsNullOrEmpty(uc.Commitment))
                                continue;
                            if (!string.Equals(uc.AssetType, asset, StringComparison.Ordinal))
                                continue;
                            if (!PrivacyApiHelper.SpendsWalletNote(tx, payload, uc, keys, block.Height))
                                continue;
                            uc.IsSpent = true;
                            notesMarkedSpent++;
                            var assetKey = uc.AssetType ?? "";
                            if (w.ShieldedBalances.ContainsKey(assetKey))
                                w.ShieldedBalances[assetKey] -= uc.Amount;
                        }

                        // Detect new incoming vBTC notes
                        if (payload.Outs == null)
                            continue;
                        foreach (var o in payload.Outs)
                        {
                            if (string.IsNullOrWhiteSpace(o.EncryptedNoteB64))
                                continue;
                            byte[] enc;
                            try
                            {
                                enc = Convert.FromBase64String(o.EncryptedNoteB64);
                            }
                            catch
                            {
                                continue;
                            }
                            if (!ShieldedNoteEncryption.TryOpen(enc, keys.EncryptionPrivateKey32, out var plain, out _))
                                continue;
                            if (!ShieldedPlainNoteCodec.TryDeserializeUtf8(plain, out var note, out _) || note == null)
                                continue;
                            // Only collect notes matching this vBTC asset key
                            if (!string.Equals(note.AssetType, asset, StringComparison.Ordinal))
                                continue;
                            var c = o.CommitmentB64;
                            if (string.IsNullOrEmpty(c) || merged.Contains(PrivacyApiHelper.NoteIdentity(c, note.Amount, note.RandomnessB64)))
                                continue;
                            byte[] r32 = Array.Empty<byte>();
                            if (!string.IsNullOrEmpty(note.RandomnessB64))
                            {
                                try
                                {
                                    r32 = Convert.FromBase64String(note.RandomnessB64);
                                }
                                catch { /* ignore */ }
                            }


                            w.UnspentCommitments ??= new List<UnspentCommitment>();
                            if (!PrivacyApiHelper.NoteMatchesOutput(o, note.Amount, r32, keys, note.AssetType, out var matchedPos)) continue; // the note is the output it came with (round 22)
                            merged.Add(PrivacyApiHelper.NoteIdentity(c, note.Amount, note.RandomnessB64)); // seen once it matched: a copy that does not match hid the real output (round 24)
                            notesFound++;
                            w.UnspentCommitments.Add(new UnspentCommitment
                            {
                                Commitment = c,
                                AssetType = note.AssetType ?? "",
                                Amount = note.Amount,
                                Randomness = r32,
                                TreePosition = matchedPos, // the matched leaf's (round 25)
                                BlockHeight = block.Height,
                                IsSpent = false
                            });
                            var key = note.AssetType ?? "";
                            if (!w.ShieldedBalances.ContainsKey(key))
                                w.ShieldedBalances[key] = 0;
                            w.ShieldedBalances[key] += note.Amount;
                        }
                    }
                }
                w.LastScannedBlock = Math.Max(w.LastScannedBlock, req.ToHeight);
                ShieldedWalletService.Upsert(w);

                decimal vbtcBalance = 0;
                if (w.ShieldedBalances.ContainsKey(asset))
                    vbtcBalance = w.ShieldedBalances[asset];

                return Task.FromResult(Ok(new
                {
                    VbtcContractUid = req.VbtcContractUid,
                    AssetKey = asset,
                    NotesFound = notesFound,
                    NotesMarkedSpent = notesMarkedSpent,
                    LastScannedBlock = w.LastScannedBlock,
                    BlocksScanned = blocks.Count,
                    TransactionsScanned = transactionsScanned,
                    ShieldedVbtcBalance = vbtcBalance,
                    FromHeight = req.FromHeight,
                    ToHeight = req.ToHeight
                }));
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }

        /// <summary>
        /// Wipes the wallet's cached vBTC notes and balances for a specific contract, then rescans from
        /// <paramref name="req"/>.FromHeight to rebuild from scratch.
        /// </summary>
        [HttpPost("ResyncShieldedVBTC")]
        public Task<string> ResyncShieldedVBTC([FromBody] ResyncShieldedVbtcRequest req) =>
            ShieldedWalletLock.Holding(req?.ZfxAddress, () => ResyncShieldedVBTCCore(req!)); // the wallet's lock: a scan wrote over the auto-scanner's changes made meanwhile (round 25)

        private Task<string> ResyncShieldedVBTCCore(ResyncShieldedVbtcRequest req)
        {
            try
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ZfxAddress))
                    return Task.FromResult(Fail("ZfxAddress required."));
                if (string.IsNullOrWhiteSpace(req.VbtcContractUid))
                    return Task.FromResult(Fail("VbtcContractUid required."));

                long toHeight = req.ToHeight > 0 ? req.ToHeight : Globals.LastBlock.Height;
                long fromHeight = req.FromHeight >= 0 ? req.FromHeight : 0;

                var w = ShieldedWalletService.FindByZfxAddress(req.ZfxAddress);
                if (w == null)
                    return Task.FromResult(Fail("No shielded wallet row for this zfx address."));

                var asset = VbtcPrivacyAsset.FormatAssetKey(req.VbtcContractUid);

                // Wipe only the vBTC notes for this contract
                if (w.UnspentCommitments != null)
                    w.UnspentCommitments.RemoveAll(c => string.Equals(c.AssetType, asset, StringComparison.Ordinal));
                if (w.ShieldedBalances.ContainsKey(asset))
                    w.ShieldedBalances.Remove(asset);
                ShieldedWalletService.Upsert(w, notesAsGiven: true); // the wipe stands even when nothing else is left (round 25)

                // Now rescan using the ScanShieldedVBTC logic
                var scanReq = new ScanShieldedVbtcRequest
                {
                    ZfxAddress = req.ZfxAddress,
                    VbtcContractUid = req.VbtcContractUid,
                    FromHeight = fromHeight,
                    ToHeight = toHeight
                };
                return ScanShieldedVBTCCore(scanReq); // under the lock this resync holds
            }
            catch (Exception ex)
            {
                return Task.FromResult(Fail(ApiErrorText.For(ex)));
            }
        }
    }
}
