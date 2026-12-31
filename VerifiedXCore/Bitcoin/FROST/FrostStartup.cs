using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Security.Cryptography;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// FROST Validator Startup - Defines all REST endpoints for DKG and signing ceremonies
    /// </summary>
    public class FrostStartup
    {
        public IConfiguration Configuration { get; }

        /// <summary>The DKG routes no coordinator uses (POST round1, share, round3) change no session (fourth review, round 4).</summary>
        internal static readonly bool DkgSideRoutesClosed = true;

        public FrostStartup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddMvc();
            services.Configure<FormOptions>(x =>
            {
                x.ValueLengthLimit = 8 * 1024 * 1024; // 8 MB (scaled for up to 200 FROST participants)
                x.MultipartBodyLengthLimit = 8 * 1024 * 1024; // 8 MB
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            VerifiedXCore.Data.StoreRoom.UseStoreRoom(app);
            app.UseBanList();      // a banned address reaches no FROST route (the other servers drop it in UseQuietCutOffBodies)
            app.UseRequestGate(RequestGate.Side.Peers);
            app.Use(FrostConnectionLimits.TrackRequest);
            app.Use(FrostRequestBodyLimits.Bound);
            // What a body holds is judged before any route parses it (each route reads it itself).
            app.Use(VerifiedXCore.Utilities.BoundedJsonBodies.ForPaths(FrostRequestBodyLimits.ShapeFor, modelFor: FrostRequestBodyLimits.ModelFor));
            app.UseRouting();
            app.UseOperatorRoutes(); // a route mapped with MapOperatorGet/MapOperatorPost answers the operator at the machine only
            app.UseEndpoints(endpoints =>
            {
                #region Health Check

                endpoints.MapGet("/", async context =>
                {
                    var ipAddress = VerifiedXCore.Utilities.RemoteIp.Text(context.Connection.RemoteIpAddress);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync($"FROST Validator Server - IP: {ipAddress}");
                });

                endpoints.MapGet("/health", async context =>
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    var response = JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = "FROST Validator Online",
                        ValidatorAddress = Globals.ValidatorAddress,
                        // Whether this validator has its own validating Bitcoin node (None, Unusable, Working; NotStarted before it
                        // follows Bitcoin): what is counted before a release requires one of every report signer. No address.
                        BtcOwnNode = VerifiedXCore.Bitcoin.Attestation.Net.BtcLightClient.Current?.OwnNodeState.ToString() ?? "NotStarted",
                        // It takes a web wallet's start delegated to a coordinator key below the signed-start height.
                        DelegatedStarts = true,
                        Timestamp = TimeUtil.GetTime()
                    }, Formatting.Indented);
                    await context.Response.WriteAsync(response);
                });

                /// <summary>
                /// GET /frost/pins/{scUID} - the contract's outstanding signed withdrawal transactions as this
                /// validator holds them: coins a new withdrawal must not spend, and whether each may be reclaimed
                /// (a withheld tx). Coordinators read it before building so they pick free coins instead of being
                /// refused. Public: outpoints and txids of the contract's own vault are chain data.
                /// </summary>
                endpoints.MapGet("/frost/pins/{scUID}", async context =>
                {
                    var scUID = context.Request.RouteValues["scUID"]?.ToString();
                    if (string.IsNullOrEmpty(scUID))
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "scUID required" }));
                        return;
                    }

                    var concurrency = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ConcurrencyMode;
                    var pins = new List<object>();
                    foreach (var pin in VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetContractPins(scUID))
                    {
                        var (reclaimable, reason) = concurrency ? await IsPinReclaimableAsync(pin) : (false, "withdrawal concurrency not active");
                        pins.Add(new { pin.WithdrawalRequestHash, pin.BtcTxId, pin.Outpoints, pin.PinnedAt, Reclaimable = reclaimable, ReclaimReason = reason });
                    }

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        ValidatorAddress = Globals.ValidatorAddress,
                        SmartContractUID = scUID,
                        ConcurrencyMode = concurrency,
                        Pins = pins
                    }));
                });

                #endregion

                #region Operator Endpoints (localhost-only)

                // These endpoints are gated at the SOCKET level (loopback source address), not by
                // signatures: only someone with a shell on this box can call them, and that person
                // can already restart the process — which wipes ALL pins unconditionally. So nothing
                // here grants capability beyond what box access already implies, and the public
                // FROST surface is unchanged.

                /// <summary>
                /// GET /frost/status - FIND-028 pin + Electrum health snapshot for operators.
                /// The pin data answers "why is this validator 409ing withdrawals" without log
                /// spelunking; the Electrum FailCounts answer "is this node's Bitcoin view wedged".
                /// </summary>
                endpoints.MapOperatorGet("/frost/status", async context =>
                {
                    var response = JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        ValidatorAddress = Globals.ValidatorAddress,
                        BTCNetwork = Globals.BTCNetwork?.Name,
                        Timestamp = TimeUtil.GetTime(),
                        PinnedContracts = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetAllContractPins(),
                        // Where this validator's signing records begin (cancellation votes abstain before it).
                        SigningRecordsEpoch = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.GetEpoch(),
                        AtNetworkHeight = VerifiedXCore.Bitcoin.Services.VBTCCancellationVoteService.NodeIsAtNetworkHeight().Ready,
                        ElectrumServers = Globals.ClientSettings?.Select(s => new { s.Host, s.Port, s.Count, s.FailCount, s.CooldownUntilUtc, s.LastSuccessUtc, s.LastLatencyMs, s.TipHeight, s.IsLagging })
                    }, Formatting.Indented);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(response);
                });

                /// <summary>
                /// POST /frost/btcreport/signature - one validator hands another its signature over a Bitcoin report hash
                /// (docs/PLAN-vBTC-Bitcoin-Attestation.md, 3.4). The signature is kept only when it is valid and its signer
                /// is in the stored signer set of the epoch it names, so the route needs no other authentication; the checks
                /// it makes are budgeted per member and for every other caller together (BtcReportSignatureBudget). The
                /// answer carries the signatures this node holds for the same report.
                /// </summary>
                /// <summary>
                /// POST /frost/booking/attest - this validator's word, from its own signing record, that the vault's payment
                /// in the body was signed for the withdrawal request in it (a payment booking carries the paying key's
                /// threshold of these). It says nothing it did not sign, so the route needs no caller check.
                /// </summary>
                endpoints.MapPost("/frost/booking/attest", VerifiedXCore.Bitcoin.Attestation.BtcPaymentBookingAttest.HandleAsync);

                // A key holder that no longer validates says where it is now, under its own signature, and any node asks
                // where a holder said it is (FrostHolderEndpoints). The signature is the check: the routes need no caller
                // check, and the signatures one source may have checked a minute are bounded.
                endpoints.MapPost("/frost/holder/address", FrostHolderEndpoints.HandleAnnounceAsync);
                endpoints.MapGet("/frost/holder/address/{address}", FrostHolderEndpoints.HandleWhereAsync);

                endpoints.MapPost("/frost/btcreport/signature", async context =>
                {
                    try
                    {
                        if (context.Request.ContentLength > 4096)
                        {
                            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                            return;
                        }
                        var buffer = new char[4097];
                        int read;
                        using (var reader = new StreamReader(context.Request.Body))
                            read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                        if (read > 4096)
                        {
                            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                            return;
                        }
                        var message = JsonConvert.DeserializeObject<VerifiedXCore.Bitcoin.Attestation.BtcReportSignatureMessage>(new string(buffer, 0, read));
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(VerifiedXCore.Bitcoin.Attestation.BtcReportService.HandleSignature(message, context.Connection.RemoteIpAddress)));
                    }
                    catch
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "The request is not a report signature." }));
                    }
                });

                /// <summary>
                /// POST /frost/btcreport/headers - the Bitcoin headers this validator follows, after the newest hash of
                /// the request's locator it holds. Validators ask each other so that one cut off from Bitcoin still
                /// learns of the heaviest chain; the asker checks every header itself, so the route needs no
                /// authentication and nothing it serves has to be believed.
                /// </summary>
                endpoints.MapPost("/frost/btcreport/headers", async context =>
                {
                    try
                    {
                        if (context.Request.ContentLength > 8192)
                        {
                            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                            return;
                        }
                        var buffer = new char[8193];
                        int read;
                        using (var reader = new StreamReader(context.Request.Body))
                            read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                        if (read > 8192)
                        {
                            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                            return;
                        }
                        var request = JsonConvert.DeserializeObject<VerifiedXCore.Bitcoin.Attestation.Net.BtcHeadersRequest>(new string(buffer, 0, read));
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(VerifiedXCore.Bitcoin.Attestation.BtcReportService.HandleHeaders(request)));
                    }
                    catch
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "The request is not a header request." }));
                    }
                });

                /// <summary>
                /// GET /frost/btcreport/status - what this validator's Bitcoin reporting is doing: its Bitcoin tip and
                /// peers, the tip the chain has attested, the reports it is offering to sign with their signature counts,
                /// and what it is waiting for. Operators compare the Bitcoin tip between validators. Loopback only.
                /// </summary>
                endpoints.MapOperatorGet("/frost/btcreport/status", async context =>
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        ValidatorAddress = Globals.ValidatorAddress,
                        ObserveHeight = Globals.BitcoinAttestationObserveHeight,
                        RecordHeight = Globals.BitcoinAttestationRecordHeight,
                        EnforceHeight = Globals.BitcoinAttestationHeight,
                        Depth = VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Depth,
                        Status = VerifiedXCore.Bitcoin.Attestation.BtcReportService.Status,
                    }, Formatting.Indented));
                });

                /// <summary>
                /// GET /frost/keystore - this validator's FROST key records and a one-line verdict (Ok / Verdict): after an
                /// upgrade nothing should be ambiguous and nothing should be waiting to be bound. A share whose ceremony never
                /// produced a contract stays under its session id and is normal. Each row shows the UID the share is filed
                /// under and which contracts on chain carry its group key. Loopback only; no key material.
                /// </summary>
                endpoints.MapOperatorGet("/frost/keystore", async context =>
                {
                    var report = FrostKeyShareBinding.Report(Globals.ValidatorAddress);
                    var response = JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        report.Ok,
                        report.Verdict,
                        report.ValidatorAddress,
                        report.ChainSynced,
                        report.BindingHasRun,
                        report.ChainStateError,
                        report.Records,
                        report.UnderSessionId,
                        report.Ambiguous,
                        report.PendingBind,
                        report.NoVault,
                        report.KeyCopied,
                        report.Keys,
                    }, Formatting.Indented);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(response);
                });

                /// <summary>
                /// POST /frost/keystore/migrate - run the session-id share binding now (it runs by itself once the node is
                /// synced): every share still under a session id is filed under the one vault that carries its group key.
                /// Refused while the node is not synced, because the answer is read from chain state. Loopback only.
                /// </summary>
                endpoints.MapOperatorPost("/frost/keystore/migrate", async context =>
                {
                    if (!Globals.IsChainSynced)
                    {
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Chain not synced; the binding is decided from current chain state." }));
                        return;
                    }
                    var result = FrostKeyShareBinding.BindSessionShares();
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = result.Failed == 0, Result = result }, Formatting.Indented));
                });

                /// <summary>
                /// POST /frost/keystore/bind/{id}/{scUID}?confirm=true - an operator's decision for a share left under its
                /// session id because more than one contract carries its key: file record {id} under {scUID}. Only onto a
                /// contract on chain that carries the record's group key; a share already under a contract is never moved.
                /// Binding to the wrong contract hands this validator's share to it. Loopback only; never called automatically.
                /// </summary>
                endpoints.MapOperatorPost("/frost/keystore/bind/{id}/{scUID}", async context =>
                {
                    if (!long.TryParse(context.Request.RouteValues["id"]?.ToString(), out var id))
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "id must be a key record id (see GET /frost/keystore)" }));
                        return;
                    }
                    if (context.Request.Query["confirm"] != "true")
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Add ?confirm=true. Binding to the wrong contract hands this validator's key share to it." }));
                        return;
                    }
                    var (ok, message) = FrostKeyShareBinding.BindByOperator(id, context.Request.RouteValues["scUID"] as string);
                    context.Response.StatusCode = ok ? StatusCodes.Status200OK : StatusCodes.Status409Conflict;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = ok, Message = message }));
                });

                /// <summary>
                /// POST /frost/pins/reconcile/{scUID} - Run the on-chain pin release check NOW instead
                /// of waiting for the 5-minute reconciler. Intrinsically safe: it can only release a
                /// pin when Bitcoin itself provides the evidence (pinned tx confirmed, or its inputs
                /// definitively spent) — the same check the background loop runs.
                /// </summary>
                endpoints.MapOperatorPost("/frost/pins/reconcile/{scUID}", async context =>
                {
                    var scUID = context.Request.RouteValues["scUID"]?.ToString();
                    if (string.IsNullOrEmpty(scUID))
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "scUID required" }));
                        return;
                    }

                    var released = await TryReleaseContractPinIfObservedOnChain(scUID);
                    var pinAfter = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetAllContractPins()
                        .FirstOrDefault(p => p.ScUID == scUID);

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Released = released,
                        Outcome = released ? "pin released (or no pin was held)" : pinAfter?.LastReleaseCheckOutcome ?? "pin kept",
                        Pin = pinAfter
                    }, Formatting.Indented));
                });

                /// <summary>
                /// POST /frost/pins/clear/{scUID}?confirm=true - Manual operator override that clears
                /// the pin WITHOUT on-chain evidence. Use /frost/pins/reconcile first; this exists for
                /// the case where the operator has verified resolution out-of-band and is strictly
                /// less disruptive than the alternative escape hatch (restarting the validator, which
                /// wipes every pin). Requires the explicit confirm flag.
                /// </summary>
                /// <summary>
                /// POST /frost/evidence/clear/{scUID}/{withdrawalRequestHash} - operator escape hatch
                /// (localhost only). Drops this validator's durable signed-share evidence for a
                /// withdrawal / exit reference when a ceremony failed before aggregation (no broadcastable
                /// tx exists) and the coordinator must rebuild a different transaction. Mirrors
                /// /frost/pins/clear; never called automatically.
                /// </summary>
                endpoints.MapOperatorPost("/frost/evidence/clear/{scUID}/{withdrawalRequestHash}", async context =>
                {
                    var scUID = context.Request.RouteValues["scUID"] as string ?? "";
                    var wrh = context.Request.RouteValues["withdrawalRequestHash"] as string ?? "";
                    var removed = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.Delete(scUID, wrh);
                    LogUtility.Log($"[FROST] Operator cleared durable signed evidence for {scUID}/{wrh}: removed={removed}", "FrostStartup.EvidenceClear");
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, Removed = removed }));
                });

                /// <summary>
                /// POST /frost/evidence/epoch/{height}?confirm=true - operator statement (localhost only) of where this
                /// validator's signing records begin. The node stamps this itself (its oldest record, or the tip when it
                /// has none); an operator who knows the machine's records are complete further back - it has run as a
                /// validator without interruption since that block - sets it so the validator can vote on older
                /// withdrawals. Setting it earlier than the truth makes the validator approve refunds for withdrawals
                /// it may have signed. Never called automatically.
                /// </summary>
                endpoints.MapOperatorPost("/frost/evidence/epoch/{height}", async context =>
                {

                    if (!long.TryParse(context.Request.RouteValues["height"]?.ToString(), out var height) || height < 0)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "height must be a block height" }));
                        return;
                    }
                    if (context.Request.Query["confirm"] != "true")
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = "This states that this machine holds every signing record of this validator since the given block. If it does not, the validator can approve a refund for a withdrawal it signed. To proceed, add ?confirm=true.",
                            Current = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.GetEpoch()
                        }));
                        return;
                    }

                    var previous = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.GetEpoch();
                    var epoch = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.SetEpoch(height, "set by operator via localhost endpoint");
                    LogUtility.Log($"[FROST] WARNING: operator set the signing-records epoch to block {height} (was {previous?.EpochHeight.ToString() ?? "unset"}).", "FrostStartup./frost/evidence/epoch");
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = epoch != null, Epoch = epoch, Previous = previous }, Formatting.Indented));
                });

                // An operator's release of signing records written before exact spellings (see NeedsOperatorRelease): after
                // confirming that no transaction signed for the withdrawal then can still pay.
                endpoints.MapOperatorPost("/frost/evidence/release/{scUID}", async context =>
                {
                    var scUID = context.Request.RouteValues["scUID"]?.ToString();
                    var withdrawal = context.Request.Query["withdrawal"].ToString();
                    if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(withdrawal) || context.Request.Query["confirm"] != "true")
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = "Releases this validator's signing records for one withdrawal written before exact spellings. Confirm first that no transaction signed for it then can still pay; then give ?withdrawal=<reference>&confirm=true."
                        }));
                        return;
                    }
                    var released = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.ReleaseByOperator(scUID, withdrawal);
                    LogUtility.Log($"[FROST Dedup] WARNING: operator released {released} signing record(s) for withdrawal {withdrawal} on {scUID} via localhost endpoint.", "FrostStartup./frost/evidence/release");
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, Released = released }));
                });

                endpoints.MapOperatorPost("/frost/pins/clear/{scUID}", async context =>
                {
                    var scUID = context.Request.RouteValues["scUID"]?.ToString();
                    if (string.IsNullOrEmpty(scUID))
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "scUID required" }));
                        return;
                    }

                    if (context.Request.Query["confirm"] != "true")
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = "This clears a FIND-028 double-payout pin WITHOUT on-chain evidence. Try /frost/pins/reconcile/{scUID} first; to proceed anyway, add ?confirm=true."
                        }));
                        return;
                    }

                    var hadPin = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetContractPin(scUID) != null;
                    LogUtility.Log($"[FROST Dedup] WARNING: manual operator pin clear requested for {scUID} via localhost endpoint (no on-chain evidence)", "FrostStartup./frost/pins/clear");
                    VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ClearContractPin(scUID, "manual operator clear via localhost endpoint");

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Cleared = hadPin,
                        Message = hadPin ? "Pin cleared by operator override." : "No pin was held for this contract."
                    }, Formatting.Indented));
                });

                /// <summary>
                /// GET /frost/withdrawals/status - Withdrawal-store health snapshot: row counts by
                /// status, mined vs local-only rows, the rebuild marker, and the last rebuild result.
                /// Answers "does this node's consensus-read withdrawal store look complete" without
                /// log spelunking.
                /// </summary>
                endpoints.MapOperatorGet("/frost/withdrawals/status", async context =>
                {
                    var vwrDb = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb();
                    var rows = vwrDb?.FindAll().ToList() ?? new List<VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest>();

                    var response = JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Timestamp = TimeUtil.GetTime(),
                        TotalRows = rows.Count,
                        MinedRows = rows.Count(x => !string.IsNullOrEmpty(x.TransactionHash)),
                        LocalOnlyRows = rows.Count(x => string.IsNullOrEmpty(x.TransactionHash)),
                        ByStatus = rows.GroupBy(x => x.Status.ToString()).ToDictionary(g => g.Key, g => g.Count()),
                        RebuildRunning = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.InProgress,
                        RebuildUnfinished = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsUnfinished,
                        RebuildMeta = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.GetMeta(),
                        LastRebuildResult = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.LastResult
                    }, Formatting.Indented);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(response);
                });

                /// <summary>
                /// POST /frost/withdrawals/rebuild?confirm=true - Merge-rebuild the withdrawal store
                /// from the local block store. Non-destructive (inserts missing rows, applies missing
                /// terminal transitions, never touches pins or local-only rows) and idempotent, but a
                /// full chain scan takes minutes — hence the confirm flag. Runs in the background;
                /// poll /frost/withdrawals/status for the result.
                /// </summary>
                endpoints.MapOperatorPost("/frost/withdrawals/rebuild", async context =>
                {
                    if (context.Request.Query["confirm"] != "true")
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = "This streams the entire local block store to merge-rebuild the withdrawal DB (safe but heavy). Add ?confirm=true to proceed."
                        }));
                        return;
                    }

                    if (VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.InProgress)
                    {
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "A rebuild is already running." }));
                        return;
                    }

                    _ = Task.Run(() => VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("operator request via /frost/withdrawals/rebuild"));

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                    {
                        Success = true,
                        Message = "Rebuild started in the background. Poll GET /frost/withdrawals/status for progress and the final result."
                    }, Formatting.Indented));
                });

                #endregion

                #region Public Key Endpoint

                /// <summary>
                /// GET /frost/key/pubkey/{scUID} - Retrieve the FROST pubkey package for a contract.
                /// Public data (no secrets) — needed by non-validator coordinators for signature aggregation.
                /// Tries both SCUID and ceremonyId lookups in FrostValidatorKeyStore.
                /// </summary>
                endpoints.MapGet("/frost/key/pubkey/{scUID}", async context =>
                {
                    try
                    {
                        var scUID = context.Request.RouteValues["scUID"]?.ToString();
                        if (string.IsNullOrEmpty(scUID))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "scUID required" }));
                            return;
                        }

                        var myAddr = FrostHolderIdentity.For(scUID, null) ?? Globals.ValidatorAddress;
                        string? pubkeyPackage = null;

                        if (!string.IsNullOrEmpty(myAddr))
                        {
                            // Try SCUID lookup
                            var keyStore = FrostValidatorKeyStore.GetKeyPackage(scUID, myAddr);
                            if (keyStore != null && !string.IsNullOrEmpty(keyStore.PubkeyPackage))
                            {
                                pubkeyPackage = keyStore.PubkeyPackage;
                            }

                            // Try GroupPublicKey fallback via local contract
                            if (string.IsNullOrEmpty(pubkeyPackage))
                            {
                                var vbtcContract = VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(scUID);
                                if (vbtcContract != null && !string.IsNullOrEmpty(vbtcContract.FrostGroupPublicKey))
                                {
                                    var gpkStore = FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey(vbtcContract.FrostGroupPublicKey, myAddr);
                                    if (gpkStore != null && !string.IsNullOrEmpty(gpkStore.PubkeyPackage))
                                        pubkeyPackage = gpkStore.PubkeyPackage;
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(pubkeyPackage))
                        {
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, PubkeyPackage = pubkeyPackage }));
                        }
                        else
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Pubkey package not found" }));
                        }
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = VerifiedXCore.ApiErrorText.Generic(ex) }));
                    }
                });

                #endregion

                #region DKG Endpoints (3-round ceremony)

                /// <summary>
                /// POST /frost/dkg/start - Leader broadcasts DKG ceremony initiation
                /// </summary>
                endpoints.MapPost("/frost/dkg/start", async context =>
                {
                    try
                    {
                        // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                        if (!FrostLibraryGate.Ready)
                        {
                            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                            return;
                        }

                        // FIND-0013 Fix: Opportunistic cleanup to prevent unbounded session growth
                        FrostSessionStorage.CleanupOldSessions();

                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var request = JsonConvert.DeserializeObject<FrostDKGStartRequest>(body);

                            if (request == null)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid request body"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Input validation bounds
                            if (!FrostSessionStorage.IsDkgSessionId(request.SessionId))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"Invalid SessionId (max {FrostSessionStorage.MAX_SESSION_ID_LENGTH} characters, without spaces)"
                                }));
                                return;
                            }
                            // The contract id is kept with the session for an hour, long after it stops counting toward the
                            // caps: unbounded, a few starts could hold gigabytes here (#208, D27). A contract's or a re-key's
                            // id is under 60 characters. The key made is filed under it, where another spelling of an id is the same one.
                            if (!FrostSessionStorage.IsDkgContractUid(request.SmartContractUID))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Invalid SmartContractUID (max {FrostSessionStorage.MAX_SESSION_ID_LENGTH} characters, without spaces or capital letters)" }));
                                return;
                            }

                            if (request.ParticipantAddresses == null || request.ParticipantAddresses.Count == 0
                                || request.ParticipantAddresses.Count > FrostSessionStorage.MAX_PARTICIPANTS)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"ParticipantAddresses must be 1-{FrostSessionStorage.MAX_PARTICIPANTS}"
                                }));
                                return;
                            }
                            // Each participant once and no empty entry: the start's hash reads the list as a set, so a copy
                            // listing someone twice had the leader's hash and signature, and opened a session with one more
                            // signer than the ceremony, which then failed here and was blamed on this validator (fourth review, round 5).
                            if (request.ParticipantAddresses.Any(string.IsNullOrEmpty)
                                || request.ParticipantAddresses.Distinct(StringComparer.Ordinal).Count() != request.ParticipantAddresses.Count)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "ParticipantAddresses lists each participant once" }));
                                return;
                            }

                            if (request.RequiredThreshold < FrostSessionStorage.MIN_THRESHOLD 
                                || request.RequiredThreshold > FrostSessionStorage.MAX_THRESHOLD)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"RequiredThreshold must be {FrostSessionStorage.MIN_THRESHOLD}-{FrostSessionStorage.MAX_THRESHOLD}"
                                }));
                                return;
                            }

                            // Said in every answer from here on: the coordinator tells a validator that keeps places when the creation has its key.
                            context.Response.Headers[KeptDkgPlace.Header] = "1";
                            // Room and age, before anything else is looked at (who leads is judged once its signature is checked).
                            var dkgNow = TimeUtil.GetTime();
                            var dkgSource = VerifiedXCore.Utilities.RemoteIp.Group(context.Connection.RemoteIpAddress);
                            var dkgRoomRefusal = FrostSessionStorage.DkgStartRefusal(FrostSessionStorage.DkgPlaceHolders(), dkgNow, request.SessionId, request.Timestamp, null, null, request.RekeyOf);
                            // Every creation's place taken: judged again once the leader's signature is checked, for a start
                            // signed in full whose leader holds a creation's fee (one read here), since it may take the place of
                            // one that holds less.
                            if (dkgRoomRefusal == FrostSessionStorage.DkgRoomFullReason && !string.IsNullOrEmpty(request.BodySignature)
                                && FrostSessionStorage.LeaderBalanceRefusal(request.LeaderAddress) == null)
                                dkgRoomRefusal = null;
                            // Every re-key's place taken: judged again once the signature is checked, for a start whose leader
                            // holds its vault's turn (read from committed state here), since it may take the place of one that
                            // does not, or has a place kept or an earlier attempt here, whose place it takes.
                            if (dkgRoomRefusal == FrostSessionStorage.RekeyRoomFullReason && !string.IsNullOrEmpty(request.BodySignature)
                                && (FrostSessionStorage.KeptPlaceFor(request.LeaderAddress, leaderSigned: true, request.RekeyOf, dkgNow) != null
                                    || FrostSessionStorage.EarlierRekeyAttempt(request.RekeyOf, request.LeaderAddress, leaderSigned: true, FrostDkgLeaderAuth.LeaderSignedTime(request), request.Timestamp, request.SessionId, dkgNow) != null
                                    || VerifiedXCore.Bitcoin.Attestation.BtcVaultKeyService.HoldsTurn(request.RekeyOf, request.LeaderAddress, Globals.LastBlock?.Height ?? 0)))
                                dkgRoomRefusal = null;
                            if (dkgRoomRefusal != null)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = dkgRoomRefusal
                                }));
                                return;
                            }

                            // Unified MPC: Any VFX wallet owner can coordinate (not just validators).
                            // The coordinator only orchestrates HTTP calls — it never touches private
                            // key material. FROST protocol guarantees this is safe.
                            if (string.IsNullOrEmpty(request.LeaderAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "LeaderAddress required"
                                }));
                                return;
                            }
                            // A vault UID made for its owner (FrostDkgAttestation.IsBoundUidForm) is led only by that owner: another
                            // leader's start under it, kept here first, had the owner's own start refused as another leader's
                            // ceremony for the UID. A re-key's UID never has this form.
                            if (FrostDkgAttestation.IsBoundUidForm(request.SmartContractUID) && !FrostDkgAttestation.UidBoundTo(request.SmartContractUID, request.LeaderAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This UID was made for another owner: only that owner leads a key ceremony under it." }));
                                return;
                            }

                            // Verify all participants are registered active validators, or seats that take part without a recent heartbeat on chain (UnlistedSeats)
                            var participantKeys = new Dictionary<string, string>(StringComparer.Ordinal);
                            foreach (var participantAddr in request.ParticipantAddresses)
                            {
                                var participantValidator = UnlistedSeats.Find(participantAddr);
                                if (participantValidator == null || !participantValidator.IsActive)
                                {
                                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                    {
                                        Success = false,
                                        Message = $"Participant {participantAddr} {FrostDkgAttestation.NotActiveRefusal}"
                                    }));
                                    return;
                                }
                                // Its key, taken now and kept for the ceremony (round 14).
                                if (FrostShareCrypto.IsOwnKey(participantValidator.FrostPublicKey, participantAddr))
                                    participantKeys[participantAddr] = participantValidator.FrostPublicKey;
                            }

                            // The leader's signature over the whole start (fourth review, round 4): required for a re-key, whose
                            // leader is a validator with its key on its node; a web wallet's pre-signed start has none.
                            // From Globals.CeremonyStartSignedHeight every start (TM-K1): its network named, signed in full by its
                            // leader or by the coordinator its owner delegated to.
                            // A delegated start's owner time is aged too, before any signature is checked: the coordinator's own
                            // signature, timed by itself, said nothing of when the owner signed, so the starts kept from one
                            // creation could be sent at any later time.
                            if (!string.IsNullOrEmpty(request.CoordinatorAddress) && request.OwnerTimestamp is { } signedByOwnerAt
                                && FrostSessionStorage.DelegatedOwnerTimeRefusal(signedByOwnerAt, TimeUtil.GetTime()) is { } ownerTimeRefusal)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = ownerTimeRefusal }));
                                return;
                            }
                            var startBodyHash = FrostDkgLeaderAuth.StartBodyHash(request);
                            // Each check is counted with the sender's own source (a bonded validator's address, or its network
                            // alone), and one found to verify before (the same start sent again) is not checked again.
                            var startChecks = FrostSignatureChecks.OfStartOrBackup(context);
                            var startChecksBusy = false;
                            bool CountedStartCheck(string signer, string message, string signature, long? signedAt)
                            {
                                var ok = FrostSignatureChecks.CheckedOnce(startChecks, signer, message, signature, signedAt, FrostSessionStorage.DKG_START_MAX_AGE_SECONDS, out var busy);
                                startChecksBusy |= busy;
                                return ok;
                            }
                            var (startSignatureRefusal, contentSigner, leaderSignedStart) = FrostDkgLeaderAuth.StartSignature(request, startBodyHash, (Globals.LastBlock?.Height ?? 0) + 1,
                                // The start's and the owner's delegation's checks are remembered for the start's time: the same start
                                // again (the coordinator's own after a copy, or its retry) costs no check and is never refused for a
                                // count a neighbour used.
                                (signer, message, signature) => CountedStartCheck(signer, message, signature,
                                    signedAt: message.StartsWith("DKG-START|", StringComparison.Ordinal) || message.StartsWith("DKG-DELEGATE|", StringComparison.Ordinal) ? request.Timestamp : null));
                            if (startChecksBusy)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostSignatureChecks.Busy }));
                                return;
                            }
                            if (startSignatureRefusal != null)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = startSignatureRefusal }));
                                return;
                            }
                            // A session id and a re-key's UID are the leader's own: another validator's signed start under them,
                            // reaching this node first, had the leader's own start refused (fourth review, round 7).
                            var boundRefusal = FrostDkgLeaderAuth.SessionIdRefusal(request.SessionId, request.LeaderAddress, rekey: !string.IsNullOrEmpty(request.RekeyOf), bodySigned: leaderSignedStart,
                                    coordinatorAddress: request.CoordinatorAddress)
                                ?? (string.IsNullOrEmpty(request.RekeyOf) ? null : VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyUidLeaderRefusal(request.SmartContractUID, request.LeaderAddress));
                            if (boundRefusal != null)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = boundRefusal }));
                                return;
                            }
                            // A UID the chain fixed for a due key's successor is used only by that vault's re-key, signed in full
                            // by its leader: a copy stripped of both was taken as an unsigned creation under the re-key's
                            // session id, and the leader's own start was then refused (fourth review, round 6).
                            var dueVaultOfUid = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.DueKeyClaiming(request.SmartContractUID);
                            if (dueVaultOfUid != null && (!string.Equals(request.RekeyOf, dueVaultOfUid, StringComparison.Ordinal) || !leaderSignedStart))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"This UID is the one fixed for vault {dueVaultOfUid}'s next key: only that vault's re-key, signed by its leader, runs under it." }));
                                return;
                            }
                            // Nor does a creation run under a UID of a re-key's form, due or not: its share would be kept as a re-key's.
                            if (string.IsNullOrEmpty(request.RekeyOf) && VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeptShareRefusal(request.SmartContractUID, null, request.LeaderAddress) is { } rekeyForm)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = rekeyForm }));
                                return;
                            }
                            // Nor is a new vault's UID dated ahead: this validator's attestation is what the chain knows its time by.
                            if (string.IsNullOrEmpty(request.RekeyOf) && FrostDkgAttestation.UidDatedAheadRefusal(request.SmartContractUID, dkgNow) is { } datedAhead)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = datedAhead }));
                                return;
                            }
                            // The leader's signed start replaces a session that a copy with other content opened first under the
                            // same leader, if nothing has been done in it yet. Only noted here: the held session is given up once
                            // every check below has passed (the leader's signature, the contract, the leader's limits and this
                            // validator's own place), and until then this start is judged as if the held one were gone.
                            var heldToReplace = leaderSignedStart ? FrostSessionStorage.SessionSignedStartReplaces(request.SessionId, startBodyHash, request.LeaderAddress) : null;
                            var replacesHeld = heldToReplace != null;
                            IEnumerable<DKGSession> DkgSessionsBesideHeld() => replacesHeld
                                ? FrostSessionStorage.DkgPlaceHolders().Where(s => !string.Equals(s.SessionId, request.SessionId, StringComparison.Ordinal))
                                : FrostSessionStorage.DkgPlaceHolders();

                            // The same start sent again (by anyone who received it) is answered as accepted: refusing it made
                            // the leader's own copy fail when another copy arrived first. Asked again wherever this start is
                            // refused below for having been seen: a copy sent at the same moment may have opened it meanwhile.
                            async Task<bool> AnsweredAsAlreadyOpen()
                            {
                                if (FrostSessionStorage.HeldDkg(request.SessionId) is not { } alreadyOpen || alreadyOpen.StartBodyHash != startBodyHash
                                    || alreadyOpen.IsAborted)
                                    return false;
                                // A copy without the leader's full signature may have opened it: the signed one makes it the
                                // leader's (its Round 2 set and shares then come from the leader only).
                                if (leaderSignedStart && !FrostSessionStorage.MakeLeaderSigned(alreadyOpen, contentSigner, TimeUtil.GetTime()))
                                {
                                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = LeaderPlacesFullReason }));
                                    return true;
                                }
                                // The coordinator's start may come here after a copy of it: the address it came from, its signature good, keeps
                                // a count of failed checks of its own (FrostSignatureChecks.NoteKeyEndpoint).
                                if (leaderSignedStart) FrostSignatureChecks.NoteKeyEndpoint(alreadyOpen, contentSigner, FrostSignatureChecks.Of(context), atStart: true);
                                context.Response.StatusCode = StatusCodes.Status200OK;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = true, Message = "DKG ceremony already started with this start", SessionId = request.SessionId,
                                    SmartContractUID = request.SmartContractUID, ParticipantCount = request.ParticipantAddresses.Count, Threshold = request.RequiredThreshold, CommitmentGenerated = true
                                }, Formatting.Indented));
                                return true;
                            }
                            // The fees of recent blocks say whether the place is kept for this leader's next start: read once a block, and here
                            // rather than while every other start waits for its place.
                            if (leaderSignedStart && string.IsNullOrEmpty(request.RekeyOf)) FrostSessionStorage.LeaderTicketNow(request.LeaderAddress);
                            if (await AnsweredAsAlreadyOpen()) return;
                            if (StartStepForTests is { } pastOpenCheck) await pastOpenCheck("past-open-check", request.SessionId);

                            // FIND-0013 Fix: Cryptographic signature verification using existing SignatureService
                            // Verify leader actually signed this request (message = SessionId.LeaderAddress.Timestamp)
                            if (string.IsNullOrEmpty(request.LeaderSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Leader signature required"
                                }));
                                return;
                            }

                            // A delegated start (its content signed by the coordinator, checked below) names the time the owner
                            // signed the session at beside its own; any other start is signed at its own time.
                            var ownerTime = FrostDkgLeaderAuth.LeaderSignedTime(request);
                            var leaderMessage = $"{request.SessionId}.{request.LeaderAddress}.{ownerTime}";
                            var leaderSigValid = CountedStartCheck(request.LeaderAddress, leaderMessage, request.LeaderSignature, ownerTime);
                            if (startChecksBusy)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostSignatureChecks.Busy }));
                                return;
                            }
                            if (!leaderSigValid)
                            {
                                ErrorLogUtility.LogError($"FIND-0013 Security: Invalid leader signature for DKG start. Leader: {request.LeaderAddress}, Session: {request.SessionId}", "FrostStartup.DKGStart");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid leader signature"
                                }));
                                return;
                            }

                            // Every participant is a validator the chain counts for a key ceremony judged in the next block:
                            // active, holding the validator balance and, from the bond height, with a stake locked for the
                            // minimum age (FrostDkgAttestation.EligibleAtTip, the list the contract's ceremony is checked
                            // against). The registry above also lists validators that are not; a ceremony with one of them
                            // ends in a key the chain refuses.
                            var eligibleAtTip = FrostDkgAttestation.EligibleAtTip().Where(v => v.IsActive).ToList();
                            var eligibleParticipants = new HashSet<string>(eligibleAtTip.Select(v => v.ValidatorAddress), StringComparer.Ordinal);
                            var notEligible = request.ParticipantAddresses.FirstOrDefault(a => !eligibleParticipants.Contains(a));
                            if (notEligible != null)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"Participant {notEligible} {FrostDkgAttestation.NotCountedRefusal} (active, funded and bonded for the minimum age)"
                                }));
                                return;
                            }

                            // And all of one class: the chain counts a participant only if it is of the vault's class, public
                            // or S3C, and judges a re-key's key as a public vault's. A ceremony that mixes the two, or a
                            // re-key's with an S3C validator, ends in a key the chain refuses.
                            var movesS3CVault = !string.IsNullOrEmpty(request.RekeyOf) && VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(request.RekeyOf)?.Feature.IsS3C == true;
                            if (FrostDkgAttestation.ParticipantClassRefusal(eligibleAtTip, request.ParticipantAddresses, !string.IsNullOrEmpty(request.RekeyOf), movesS3CVault) is { } classRefusal)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = classRefusal }));
                                return;
                            }

                            // SECURITY: never run a DKG for a contract that already has a vault key. A new
                            // group key would overwrite the real one (locally and in peer backups) and
                            // permanently lock the collateral.
                            var (dkgOk, dkgReason) = FrostDkgGuard.CanStartDkg(request.SmartContractUID, Globals.ValidatorAddress);
                            if (!dkgOk)
                            {
                                var dkgIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                                ErrorLogUtility.LogError($"FROST DKG start REFUSED from IP={dkgIp}, leader={request.LeaderAddress}, sc={request.SmartContractUID}: {dkgReason}", "FrostStartup.DKGStart");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = dkgReason
                                }));
                                return;
                            }

                            // The leader is known now: a start it already used, its own places, and its network's. A re-key's
                            // leader is an active vBTC validator (re-keys have places of their own, which nobody else may take).
                            // An S3C vault's move is led by its owner (BtcVaultKeys.MoveLeaderRefusal); any other re-key by a validator.
                            var dkgMayNotLead = string.IsNullOrEmpty(request.RekeyOf) ? FrostSessionStorage.LeaderBalanceRefusal(request.LeaderAddress)
                                : VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(request.RekeyOf)?.Feature.IsS3C == true
                                    ? VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MoveLeaderRefusal(request.RekeyOf, request.LeaderAddress, leaderSignedStart)
                                    : FrostSessionStorage.RekeyLeaderRefusal(request.LeaderAddress);
                            // A place its leader's last start took here with a paid fee, or a re-key's in its turn, is this start's: it needs no other, and no fee,
                            // also in a room that has fewer places by now (FrostSessionStorage.DkgPlaces). So is, for a re-key that finds no other, that of its
                            // leader's earlier attempt at the same vault.
                            var dkgOwnPlace = FrostSessionStorage.KeptPlaceFor(request.LeaderAddress, leaderSignedStart, request.RekeyOf, dkgNow)
                                ?? FrostSessionStorage.EarlierRekeyAttempt(request.RekeyOf, request.LeaderAddress, leaderSignedStart, ownerTime, request.Timestamp, request.SessionId, dkgNow);
                            var dkgLeaderRefusal = dkgMayNotLead
                                ?? FrostSessionStorage.DkgStartRefusal(DkgSessionsBesideHeld().Where(s => !ReferenceEquals(s, dkgOwnPlace)), dkgNow, request.SessionId, request.Timestamp, request.LeaderAddress, dkgSource, request.RekeyOf, leaderSignedStart, countRoom: dkgOwnPlace == null, replacesHeld: replacesHeld);
                            // Every creation's place taken: for a start its leader signed in full, its own limits as if there
                            // were room, then the place of the leader that holds least on chain for each place, if this leader
                            // holds more. Given up once this start's session is kept.
                            DKGSession? dkgPlaceTaken = null;
                            // What the owner is told with the refusal of a full room: the fee that would win a place here now.
                            decimal? feeThatWins = null;
                            string FullRoomRefusal()
                            {
                                (var why, feeThatWins) = FrostSessionStorage.DkgFullRoomRefusal(DkgSessionsBesideHeld(), dkgNow, request.LeaderAddress);
                                return why;
                            }
                            void NoteRefusedForRoom(string why)
                            {
                                // Not one that does not name this validator: it is never taken here, and somebody sending such starts
                                // on, of attempts this validator sat out, would use up the room its leader's own are kept in.
                                if (leaderSignedStart && request.ParticipantAddresses.Contains(Globals.ValidatorAddress ?? "") && why != FrostSessionStorage.DkgStartUsedReason && why != FrostSessionStorage.DkgStartsOfLeaderFullReason)
                                    FrostSessionStorage.NoteDkgStartAskedForFee(request.SessionId, dkgNow, request.LeaderAddress, contentSigner);
                            }
                            if (dkgLeaderRefusal == FrostSessionStorage.DkgRoomFullReason && leaderSignedStart)
                                dkgLeaderRefusal = FrostSessionStorage.DkgStartRefusal(DkgSessionsBesideHeld(), dkgNow, request.SessionId, request.Timestamp, request.LeaderAddress, dkgSource, request.RekeyOf, leaderSignedStart, countRoom: false, replacesHeld: replacesHeld)
                                    ?? ((dkgPlaceTaken = FrostSessionStorage.DkgPlaceToTake(DkgSessionsBesideHeld(), dkgNow, request.LeaderAddress)) == null ? FullRoomRefusal() : null);
                            // Every re-key's place taken: a start by the leader holding its vault's turn takes the place of a
                            // ceremony whose leader does not hold its own vault's turn, or else one of a leader that holds more of them.
                            else if (dkgLeaderRefusal == FrostSessionStorage.RekeyRoomFullReason && leaderSignedStart
                                && VerifiedXCore.Bitcoin.Attestation.BtcVaultKeyService.HoldsTurn(request.RekeyOf, request.LeaderAddress, Globals.LastBlock?.Height ?? 0))
                                dkgLeaderRefusal = FrostSessionStorage.DkgStartRefusal(DkgSessionsBesideHeld(), dkgNow, request.SessionId, request.Timestamp, request.LeaderAddress, dkgSource, request.RekeyOf, leaderSignedStart, countRoom: false, replacesHeld: replacesHeld)
                                    ?? ((dkgPlaceTaken = FrostSessionStorage.RekeyPlaceToTake(DkgSessionsBesideHeld(), dkgNow, request.LeaderAddress, request.RekeyOf)) == null ? FrostSessionStorage.RekeyRoomFullReason : null);
                            if (dkgLeaderRefusal != null)
                            {
                                // A copy of this very start, sent at the same moment, may have been opened since the check above.
                                if (await AnsweredAsAlreadyOpen()) return;
                                // Refused for want of the fee or of a place, its coordinator comes back here with a new start: this one is
                                // remembered, so that a copy of it does not take the place that one, and the fee, are for.
                                if (dkgMayNotLead == null) NoteRefusedForRoom(dkgLeaderRefusal);
                                LogUtility.Log($"[FROST] DKG start refused for leader {request.LeaderAddress} from {dkgSource}: {dkgLeaderRefusal}", "FrostStartup.DKGStart");
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = dkgLeaderRefusal,
                                    PriorityFeeThatWins = feeThatWins
                                }));
                                return;
                            }

                            // A start the leader did not sign in full is signed only over "{sessionId}.{leader}.{timestamp}", the form a
                            // signing start's signature also takes. Such a start is not taken under a session id this node holds for
                            // signing, nor for a UID under which the leader runs a ceremony it signed in full (its own node always
                            // signs in full): a holder could carry a signing start's signature here as the leader's key ceremony
                            // start and, through the replacement below, delete the ceremony the leader was running.
                            if (!leaderSignedStart && (FrostSessionStorage.SigningSessions.ContainsKey(request.SessionId)
                                || FrostSessionStorage.HasLeaderSignedDkgForContract(request.SmartContractUID, request.LeaderAddress, request.SessionId)))
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = FrostSessionStorage.SigningSessions.ContainsKey(request.SessionId)
                                        ? "This session id is a signing session's here; a key ceremony does not run under it."
                                        : "This leader runs a ceremony for this UID that it signed in full; a start for it without that signature is not the leader's."
                                }));
                                return;
                            }

                            // A re-key's ceremony (plan 8.8) is joined only for a vault whose key the chain says is due, and
                            // only at the share every re-key uses: a leader chooses neither the vault nor the threshold.
                            if (!string.IsNullOrEmpty(request.RekeyOf))
                            {
                                var rekeyRefusal = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.RekeyCeremonyRefusal(request.RekeyOf, request.RequiredThreshold, request.ParticipantAddresses)
                                    ?? VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeptShareRefusal(request.SmartContractUID, request.RekeyOf, request.LeaderAddress);
                                if (rekeyRefusal != null)
                                {
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = rekeyRefusal }));
                                    return;
                                }
                            }

                            // FIND-024 Fix: Determine this validator's participant index (1-based)
                            // CRITICAL: Use sorted order to match BuildAddressToIdentifierMap
                            var myAddress = Globals.ValidatorAddress;
                            var sortedParticipants = request.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
                            var participantIndex = sortedParticipants.IndexOf(myAddress);
                            if (participantIndex < 0)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "This validator is not in the participant list"
                                }));
                                return;
                            }

                            ushort myParticipantId = (ushort)(participantIndex + 1); // FROST uses 1-based IDs
                            ushort maxSigners = (ushort)request.ParticipantAddresses.Count;
                            ushort minSigners = (ushort)FrostDkgAttestation.CeremonyThreshold(maxSigners, request.RequiredThreshold, request.RekeyOf);

                            // Its coordinator, giving the start up while it is worked on here, finds it, and it is not kept then. Given up
                            // before this, it has a sender that waits for the answer no more. Kept all the same, either would hold its place
                            // for two minutes with nobody to go on with it.
                            using var inWork = leaderSignedStart ? FrostSessionStorage.WorkOnDkgStart(request.SessionId, request.LeaderAddress, contentSigner) : null;
                            if (leaderSignedStart && context.RequestAborted.IsCancellationRequested) return;

                            // FIND-024 Fix: Call FROST native library for DKG Round 1
                            var (commitment, secretPackage, errorCode) = FrostNative.DKGRound1Generate(
                                myParticipantId, maxSigners, minSigners);

                            if (errorCode != FrostNative.SUCCESS || string.IsNullOrEmpty(commitment))
                            {
                                ErrorLogUtility.LogError($"FROST DKG Round 1 generate failed. Error code: {errorCode}", "FrostStartup.DKGStart");
                                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"FROST DKG Round 1 generation failed (error: {errorCode})"
                                }));
                                return;
                            }

                            var turn = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeyService.TurnHeldSince(request.RekeyOf, request.LeaderAddress, Globals.LastBlock?.Height ?? 0);
                            // Create DKG session in memory with FROST state
                            var session = new DKGSession
                            {
                                SessionId = request.SessionId,
                                SmartContractUID = request.SmartContractUID,
                                LeaderAddress = request.LeaderAddress,
                                ParticipantAddresses = request.ParticipantAddresses,
                                RequiredThreshold = request.RequiredThreshold,
                                StartTimestamp = TimeUtil.GetTime(),
                                LastProgressTimestamp = TimeUtil.GetTime(),
                                SourceIp = dkgSource,
                                RekeyOf = string.IsNullOrEmpty(request.RekeyOf) ? null : request.RekeyOf,
                                TurnSince = turn?.Since, RekeyFloor = turn?.Floor ?? FrostDkgAttestation.RekeyParticipationShare,
                                LeaderSigned = leaderSignedStart,
                                ContentSigner = contentSigner,
                                StartRemoteIp = FrostSigningAuthorization.NormalizeRemoteIp(context.Connection.RemoteIpAddress),
                                StartBodyHash = startBodyHash,
                                StartNamesTime = request.Timestamp, LeaderSignedTime = ownerTime,
                                MyParticipantIndex = myParticipantId,
                                Round1SecretPackage = secretPackage,
                                ParticipantKeys = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(participantKeys, StringComparer.Ordinal),
                            };

                            // The address a start signed in full came from is kept as its key holder's (FrostSignatureChecks.NoteKeyEndpoint).
                            if (leaderSignedStart) FrostSignatureChecks.NoteKeyEndpoint(session, contentSigner, FrostSignatureChecks.Of(context), atStart: true);

                            // Auto-store this validator's commitment
                            session.Round1Commitments.TryAdd(myAddress, commitment);

                            // Only one DKG may be in flight per contract: two LEADERS racing would finalize
                            // into two different group keys and split the validators. The same leader
                            // restarting (the coordinator retries a start with a fresh session id when not
                            // every validator answered) supersedes its own stale sessions instead.
                            if (FrostSessionStorage.HasInProgressDkgForContractByOtherLeader(request.SmartContractUID, request.LeaderAddress, request.SessionId))
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "A DKG session for this contract is already in progress under a different leader"
                                }));
                                return;
                            }
                            // Kept in one step with everything that can still refuse it (starts at once each passed the checks
                            // above): its leader's record and places, its network's places, its room's, and the memory a place
                            // counts for. The same leader
                            // restarting supersedes its own stale sessions. A start refused here leaves nothing behind, so the
                            // leader's own copy of it is taken when another copy of it was not.
                            if (StartStepForTests is { } beforeNote) await beforeNote("before-note", request.SessionId);
                            string? takesThePlace = null;
                            bool Settles(DKGSession kept) => SettleDkgPlace(dkgPlaceTaken, kept, request.LeaderAddress, out takesThePlace);
                            var outcome = FrostSessionStorage.KeepDkgStart(session, Settles, dkgNow, out var superseded);
                            // A copy with other content, unsigned and under this leader, that got here first: the signed start,
                            // every check passed, takes its place.
                            if (outcome == FrostSessionStorage.DkgKeep.HeldAlready && leaderSignedStart
                                && FrostSessionStorage.ReplaceWithSignedStart(session, startBodyHash, Settles, dkgNow, out var replaced) != null)
                                outcome = replaced;
                            if (outcome != FrostSessionStorage.DkgKeep.Kept)
                            {
                                // The same start, a copy of which got here a moment earlier: answered as accepted.
                                if (outcome is FrostSessionStorage.DkgKeep.HeldAlready or FrostSessionStorage.DkgKeep.LeaderRecordFull && await AnsweredAsAlreadyOpen()) return;
                                var (status, reason) = outcome switch
                                {
                                    FrostSessionStorage.DkgKeep.UsedBefore => (StatusCodes.Status429TooManyRequests, FrostSessionStorage.DkgStartUsedReason),
                                    FrostSessionStorage.DkgKeep.LeaderRecordFull => (StatusCodes.Status429TooManyRequests, FrostSessionStorage.DkgStartsOfLeaderFullReason),
                                    FrostSessionStorage.DkgKeep.LeaderPlacesFull => (StatusCodes.Status429TooManyRequests, LeaderPlacesFullReason),
                                    FrostSessionStorage.DkgKeep.RoomFull => (StatusCodes.Status429TooManyRequests, !string.IsNullOrEmpty(request.RekeyOf) ? FrostSessionStorage.RekeyRoomFullReason
                                        // Its place went to another start meanwhile. Not where the places are there and the memory is not: no fee wins that.
                                        : leaderSignedStart && FrostSessionStorage.DkgStartRefusal(DkgSessionsBesideHeld(), dkgNow, request.SessionId, request.Timestamp, null, null) == FrostSessionStorage.DkgRoomFullReason
                                            ? FullRoomRefusal() : FrostSessionStorage.DkgRoomFullReason),
                                    FrostSessionStorage.DkgKeep.EarlierOneFinishes => (StatusCodes.Status409Conflict, "This leader's earlier ceremony for this UID has all its shares here: a new one needs a UID of its own."),
                                    FrostSessionStorage.DkgKeep.LeaderSignedOneRuns => (StatusCodes.Status409Conflict, "This leader runs a ceremony for this UID that it signed in full; a start for it without that signature is not the leader's."),
                                    _ => (StatusCodes.Status409Conflict, "Session already exists"),
                                };
                                if (outcome is FrostSessionStorage.DkgKeep.LeaderPlacesFull or FrostSessionStorage.DkgKeep.RoomFull) NoteRefusedForRoom(reason);
                                context.Response.StatusCode = status;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = reason, PriorityFeeThatWins = feeThatWins }));
                                return;
                            }
                            if (takesThePlace != null) LogUtility.Log(takesThePlace, "FrostStartup.DKGStart.Started");
                            if (superseded > 0)
                                LogUtility.Log($"[FROST] DKG start for {request.SmartContractUID}: leader {request.LeaderAddress} restarted; superseded {superseded} stale session(s).", "FrostStartup.DKGStart.Started");

                            LogUtility.Log($"[FROST] DKG ceremony started with real FROST crypto. Session: {request.SessionId}, " +
                                $"ParticipantId: {myParticipantId}/{maxSigners}, MinSigners: {minSigners}", "FrostStartup.DKGStart.Started");

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "DKG ceremony started with FROST Round 1 commitment generated",
                                SessionId = request.SessionId,
                                SmartContractUID = request.SmartContractUID,
                                ParticipantCount = request.ParticipantAddresses.Count,
                                Threshold = request.RequiredThreshold,
                                CommitmentGenerated = true
                            }, Formatting.Indented));
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG start error: {ex.Message}", "FrostStartup.DKGStart");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                /// <summary>
                /// POST /frost/dkg/round1 - Submit Round 1 commitment
                /// </summary>
                endpoints.MapPost("/frost/dkg/round1", async context =>
                {
                    // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                    if (!FrostLibraryGate.Ready)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                        return;
                    }

                    // Not used by any coordinator, and an open door: anyone could put a commitment, share or verification
                    // into a validator's session ahead of the leader's, and the validator was then dropped as failing while
                    // its sender was never named (fourth review, round 4). It changes no session.
                    if (DkgSideRoutesClosed)
                    {
                        context.Response.StatusCode = StatusCodes.Status410Gone;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Not used: commitments are taken from the leader's Round 2 set." }));
                        return;
                    }
                    try
                    {
                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var commitment = JsonConvert.DeserializeObject<FrostDKGRound1Message>(body);

                            if (commitment == null || string.IsNullOrEmpty(commitment.CommitmentData))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid commitment"
                                }));
                                return;
                            }

                            // FIND-014 Fix: Bound commitment data size before it can reach FFI boundary
                            if (commitment.CommitmentData.Length > FrostSessionStorage.MAX_COMMITMENT_DATA_LENGTH)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"CommitmentData exceeds maximum allowed size ({FrostSessionStorage.MAX_COMMITMENT_DATA_LENGTH} chars)"
                                }));
                                return;
                            }

                            // Get session
                            if (!FrostSessionStorage.DKGSessions.TryGetValue(commitment.SessionId, out var session))
                            {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Session not found"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Verify validator is a participant in this session
                            if (string.IsNullOrEmpty(commitment.ValidatorAddress) 
                                || !session.ParticipantAddresses.Contains(commitment.ValidatorAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Validator is not a participant in this session"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Cryptographic signature verification
                            if (string.IsNullOrEmpty(commitment.ValidatorSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Validator signature required"
                                }));
                                return;
                            }

                            var validatorMessage = $"{commitment.SessionId}.{commitment.ValidatorAddress}.{commitment.Timestamp}";
                            var sigValid = SignatureService.VerifySignature(commitment.ValidatorAddress, validatorMessage, commitment.ValidatorSignature);
                            if (!sigValid)
                            {
                                ErrorLogUtility.LogError($"FIND-0013 Security: Invalid validator signature for DKG Round 1. Validator: {commitment.ValidatorAddress}, Session: {commitment.SessionId}", "FrostStartup.DKGRound1");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid validator signature"
                                }));
                                return;
                            }

                            // A commitment kept is counted with every other ceremony's state here.
                            if (FrostSessionStorage.MakeRoomForDkgState(session, 2L * (commitment.CommitmentData?.Length ?? 0), TimeUtil.GetTime(), out var round1Taken) is { } round1Room)
                            {
                                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = round1Room }));
                                return;
                            }
                            using var round1Reserved = round1Taken; // held until the commitment is kept

                            // FIND-016 Fix: Prevent overwrite - each participant can only submit once per round
                            var round1Kept = session.Round1Commitments.TryAdd(commitment.ValidatorAddress, commitment.CommitmentData);
                            round1Reserved?.Dispose(); // kept or not, the room taken for it is given back: it is counted as kept now
                            if (!round1Kept)
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Commitment already submitted for this validator in this session"
                                }));
                                return;
                            }

                            var commitmentCount = session.Round1Commitments.Count;
                            var requiredCount = (int)Math.Ceiling(session.ParticipantAddresses.Count * (session.RequiredThreshold / 100.0));

                            LogUtility.Log($"[FROST] DKG Round 1 commitment received from {commitment.ValidatorAddress}. Count: {commitmentCount}/{requiredCount}", "FrostStartup.DKGRound1");

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Round 1 commitment received",
                                SessionId = commitment.SessionId,
                                ValidatorAddress = commitment.ValidatorAddress,
                                CommitmentCount = commitmentCount,
                                RequiredCount = requiredCount,
                                ThresholdReached = commitmentCount >= requiredCount
                            }, Formatting.Indented));
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG Round 1 error: {ex.Message}", "FrostStartup.DKGRound1");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                /// <summary>
                /// GET /frost/dkg/round1/{sessionId} - Get Round 1 commitments for coordinator polling
                /// </summary>
                endpoints.MapGet("/frost/dkg/round1/{sessionId}", async context =>
                {
                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;

                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = false,
                                Message = "Session ID required"
                            }));
                            return;
                        }

                        // Get session
                        if (!FrostSessionStorage.DKGSessions.TryGetValue(sessionId, out var session))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = false,
                                Message = "Session not found"
                            }));
                            return;
                        }

                        // TM-K2: a held session's round data only for its leader or a participant, signed; from the signed-start
                        // height a caller with neither is banned for good.
                        if (await ReadRefusedAsync(context, FrostReadAuth.DkgRound1, sessionId, DkgReaders(session), session.StartRemoteIp, session)) return;
                        // A read signed for this validator too (a coordinator on this build names the validator it asks): checked
                        // as a result read's is, so the address it came from is kept as the session's key holder's. A read
                        // without it (a coordinator on an earlier build) is answered as before.
                        if (FrostDkgLeaderAuth.StartSignedActive((Globals.LastBlock?.Height ?? 0) + 1) && context.Request.Headers.ContainsKey(FrostReadAuth.ReceiverSignatureHeader))
                            FrostReadAuth.SignedFor(context.Request.Headers, FrostReadAuth.DkgRound1, sessionId, Globals.ValidatorAddress,
                                FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session), session);

                        // Every participant's commitment is a few megabytes in all: read at a real pace, or the connection is closed.
                        PaceCeremonyAnswer(context);

                        // Return all commitments collected so far, or, to a participant pulling its Round 2 set
                        // (FrostRound2Delivery), this node's own alone: after its Round 2 it holds every participant's.
                        // The whole set goes to one reader at a time, over every ceremony held here: each answer holds the set
                        // again until it is read, so answers asked again and again, unread, held a validator's memory outside every
                        // room. Another reader meanwhile gets this node's own commitment, the one entry a coordinator takes from it.
                        var ownOnly = context.Request.Query.ContainsKey(FrostRound2Delivery.OwnOnlyQuery);
                        var answersWholeSet = !ownOnly && Interlocked.CompareExchange(ref FrostSessionStorage.WholeRound1SetAnswers, 1, 0) == 0;
                        // Given up, replaced, dropped or cleared meanwhile, the ceremony's answer ends with it: what it holds is
                        // counted in no room from then on.
                        using var endsWithCeremony = session.OnEnd(context.Abort);
                        try
                        {
                            var me = Globals.ValidatorAddress;
                            var commitments = !answersWholeSet
                                ? session.Round1Commitments.Where(kvp => kvp.Key == me).ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
                                : session.Round1Commitments.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                            var requiredCount = (int)Math.Ceiling(session.ParticipantAddresses.Count * (session.RequiredThreshold / 100.0));

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await WriteCeremonyAnswerAsync(context, JsonConvert.SerializeObject(new Dictionary<string, object>
                            {
                                ["Success"] = true,
                                ["Message"] = "Round 1 commitments retrieved",
                                ["SessionId"] = sessionId,
                                ["Commitments"] = commitments,
                                ["CommitmentCount"] = commitments.Count,
                                ["RequiredCount"] = requiredCount,
                                ["ThresholdReached"] = commitments.Count >= requiredCount,
                                [FrostRound2Delivery.CapabilityField] = true,
                            }, Formatting.Indented));
                        }
                        finally { if (answersWholeSet) Interlocked.Exchange(ref FrostSessionStorage.WholeRound1SetAnswers, 0); }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG Round 1 GET error: {ex.Message}", "FrostStartup.DKGRound1Get");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                /// <summary>
                /// FIND-015 Fix: POST /frost/dkg/round2/{sessionId} - Receive broadcast of all Round 1 commitments for share generation
                /// This endpoint was missing, causing CoordinateShareDistribution to always fail
                /// </summary>
                endpoints.MapPost("/frost/dkg/round2/{sessionId}", async context =>
                {
                    // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                    if (!FrostLibraryGate.Ready)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                        return;
                    }

                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;
                        
                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Session ID required" }));
                            return;
                        }

                        if (!FrostSessionStorage.DKGSessions.TryGetValue(sessionId, out var session) || session.IsAborted)
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Session not found" }));
                            return;
                        }
                        // What this Round 2 pulls and makes is the ceremony's: given up or replaced meanwhile, the request ends
                        // with it. Its answer, every share made here, is read at a real pace.
                        using var endsWithCeremony = session.OnEnd(context.Abort);
                        PaceCeremonyAnswer(context);

                        if (session.IsCompleted)
                        {
                            context.Response.StatusCode = StatusCodes.Status409Conflict;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostCeremonyPostAuth.Settled }));
                            return;
                        }

                        // Round 2 is made once. Its shares are answered again to a coordinator that asks again; nothing
                        // posted a second time is stored or counts as the ceremony going on.
                        if (session.GeneratedSharesJson is { Length: > 0 } madeBefore && !string.IsNullOrEmpty(session.Round2Secret))
                        {
                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await WriteCeremonyAnswerAsync(context, JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Round 2 shares were generated before",
                                SessionId = sessionId,
                                SharesGenerated = true,
                                GeneratedShares = madeBefore
                            }, Formatting.Indented));
                            return;
                        }

                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            // A manifest is signed under its own tag (FrostRound2Delivery), so neither form's signature passes for the other.
                            var asManifest = FrostRound2Delivery.IsManifest(context.Request.Headers);
                            // Checked within the sender's counts (FrostSignatureChecks): the address the session was started
                            // from has its own, and any other sender is counted by its network alone, never in the count other
                            // networks share. The session's start may have been kept from a copy sent from another address, so
                            // its leader's node can be any sender here: bad bodies from other networks never refuse it.
                            if (session.LeaderSigned && !FrostSignatureChecks.Checked(FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session), session.ContentSigner ?? session.LeaderAddress,
                                    FrostDkgLeaderAuth.ContentMessage(asManifest ? FrostRound2Delivery.ManifestTag : "ROUND2", sessionId, body), context.Request.Headers[FrostDkgLeaderAuth.ContentSignatureHeader].ToString(),
                                    out var round2SignatureRefusal, "This session's Round 2 set is signed by its leader.", session))
                            {
                                context.Response.StatusCode = round2SignatureRefusal == FrostSignatureChecks.Busy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = round2SignatureRefusal }));
                                return;
                            }
                            if (!FromStartEndpoint(session, context))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This session's Round 2 set comes from the endpoint that started it." }));
                                return;
                            }

                            // A manifest's set is assembled before the session's gate is taken, and the gate is held only to
                            // check and keep a set: a request waiting on slow origins with the gate held kept every other Round 2
                            // request for the session waiting too, the leader's whole set among them. Requests assembled at the
                            // same time share their origin reads (FrostRound2Delivery.SessionReads).
                            Dictionary<string, string>? assembledFromManifest = null;
                            if (asManifest)
                            {
                                if (string.IsNullOrEmpty(session.Round1SecretPackage))
                                {
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Round 1 secret package not found - DKG start may have failed" }));
                                    return;
                                }
                                // The set as the leader's hashes give it: carried, this node's own, or pulled from each origin.
                                var (manifest, manifestRefusal) = FrostRound2Delivery.Parse(body, session.ParticipantAddresses);
                                if (manifest == null)
                                {
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = manifestRefusal }));
                                    return;
                                }
                                Dictionary<string, string> assembled;
                                List<string> need;
                                using (session.Round2Reads.Assembling())
                                    (assembled, need) = await FrostRound2Delivery.AssembleAsync(manifest,
                                        member => member == Globals.ValidatorAddress && session.Round1Commitments.TryGetValue(member, out var own) ? own : null,
                                        (member, cancel) => session.Round2Reads.ReadAsync(member, manifest.Hashes[member],
                                            read => FrostRound2Delivery.PullDkgCommitmentAsync(member, sessionId, read), FrostRound2Delivery.PerOriginWait, cancel),
                                        context.RequestAborted);
                                if (context.RequestAborted.IsCancellationRequested) return;
                                if (need.Count > 0)
                                {
                                    // The ceremony can finish while its origins are being read.
                                    if (session.IsCompleted)
                                    {
                                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostCeremonyPostAuth.Settled }));
                                        return;
                                    }
                                    if (session.GeneratedSharesJson is { Length: > 0 } madeDuringRead && !string.IsNullOrEmpty(session.Round2Secret))
                                    {
                                        // Made meanwhile from another request: answered as every request after it is.
                                        context.Response.StatusCode = StatusCodes.Status200OK;
                                        await WriteCeremonyAnswerAsync(context, JsonConvert.SerializeObject(new
                                        {
                                            Success = true,
                                            Message = "Round 2 shares were generated before",
                                            SessionId = sessionId,
                                            SharesGenerated = true,
                                            GeneratedShares = madeDuringRead
                                        }, Formatting.Indented));
                                        return;
                                    }
                                    // Nothing is kept: the leader sends these, and the set is made again from the start.
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new Dictionary<string, object>
                                    {
                                        ["Success"] = false,
                                        ["Message"] = "Some commitments could not be got from their origins.",
                                        [FrostRound2Delivery.NeedField] = need,
                                    }));
                                    return;
                                }
                                assembledFromManifest = assembled;
                            }

                            // One Round 2 per session: two requests at once (the leader's signed request replayed by a
                            // participant) each sealed with their own one-time keys, the last one stored, and the leader
                            // relayed the other's ciphertext; a reveal then failed to open it and the dealer was dropped
                            // (fifth review, round 13). Held to the end of this request; asked again, the stored answer.
                            using var round2Hold = await HoldGate(session.Gate, TimeSpan.FromSeconds(30), context.RequestAborted);
                            if (round2Hold == null)
                            {
                                if (context.RequestAborted.IsCancellationRequested) return; // ended: nobody to answer
                                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Busy with this session; ask again." }));
                                return;
                            }
                            if (session.IsCompleted)
                            {
                                round2Hold.Dispose();
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostCeremonyPostAuth.Settled }));
                                return;
                            }
                            if (session.GeneratedSharesJson is { Length: > 0 } madeMeanwhile && !string.IsNullOrEmpty(session.Round2Secret))
                            {
                                round2Hold.Dispose(); // not held while a requester reads slowly (round 14)
                                context.Response.StatusCode = StatusCodes.Status200OK;
                                await WriteCeremonyAnswerAsync(context, JsonConvert.SerializeObject(new
                                {
                                    Success = true,
                                    Message = "Round 2 shares were generated before",
                                    SessionId = sessionId,
                                    SharesGenerated = true,
                                    GeneratedShares = madeMeanwhile
                                }, Formatting.Indented));
                                return;
                            }

                            // FIND-024 Fix: Parse all Round 1 commitments and call FROST native Round 2
                            if (string.IsNullOrEmpty(session.Round1SecretPackage))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Round 1 secret package not found - DKG start may have failed" }));
                                return;
                            }

                            // Build BTreeMap<Identifier, Package> JSON that FROST native expects.
                            // Each commitment is a serialized round1::Package containing its own FROST Identifier.
                            // We parse each as a JSON object, extract the identifier, and use it as the map key.
                            var addressCommitments = asManifest ? assembledFromManifest : JsonConvert.DeserializeObject<Dictionary<string, string>>(body);
                            if (FrostRequestBodyLimits.CommitmentSetRefusal(addressCommitments) is { } setRefusal)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = setRefusal }));
                                return;
                            }
                            // A participant's commitment is kept as sent until the session is removed: only the library's
                            // own form is taken, so what is kept is what the ceremony needs and no more.
                            var notCanonical = (addressCommitments ?? new Dictionary<string, string>())
                                .Where(kvp => session.ParticipantAddresses.Contains(kvp.Key) && FrostDkgBlame.CanonicalCommitment(kvp.Value) != kvp.Value)
                                .Select(kvp => kvp.Key).ToList();
                            if (notCanonical.Count > 0)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Round 1 commitments not in the library's own form: {string.Join(", ", notCanonical)}" }));
                                return;
                            }
                            // Room for what this Round 2 keeps (the participants' commitments, and the shares made from
                            // them) before any of the work: every ceremony here together holds a bounded amount.
                            var round2Bytes = 2L * (addressCommitments ?? new Dictionary<string, string>())
                                .Where(kvp => session.ParticipantAddresses.Contains(kvp.Key)).Sum(kvp => (long)(kvp.Value?.Length ?? 0))
                                + 2048L * session.ParticipantAddresses.Count;
                            if (FrostSessionStorage.MakeRoomForDkgState(session, round2Bytes, TimeUtil.GetTime(), out var round2Taken) is { } roomRefusal)
                            {
                                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = roomRefusal }));
                                return;
                            }
                            using var round2Reserved = round2Taken; // held until this Round 2's state is kept
                            var myAddress = Globals.ValidatorAddress;

                            // DEBUG: Log actual commitment data format to understand FROST serialization
                            if (addressCommitments != null && addressCommitments.Count > 0)
                            {
                                var sample = addressCommitments.First();
                                var valPreview = sample.Value?.Length > 500 ? sample.Value.Substring(0, 500) : sample.Value;
                                LogUtility.Log($"[FROST DEBUG] Round2 received {addressCommitments.Count} commitments. Sample key='{sample.Key}', value(first 500)='{valPreview}'", "FrostStartup.DKGRound2");
                            }
                            else
                            {
                                LogUtility.Log($"[FROST DEBUG] Round2 addressCommitments is null or empty. Body length={body?.Length ?? 0}, body(first 300)='{body?.Substring(0, Math.Min(300, body?.Length ?? 0))}'", "FrostStartup.DKGRound2");
                            }

                            // Build BTreeMap using computed FROST Identifiers from participant list ordering
                            // FROST Identifier = 64-char hex of 1-based participant index (big-endian scalar)
                            var addrToId = BuildAddressToIdentifierMap(session.ParticipantAddresses);
                            var btreeMap = new Newtonsoft.Json.Linq.JObject();
                            if (addressCommitments != null)
                            {
                                foreach (var kvp in addressCommitments)
                                {
                                    // FROST part2 expects packages from OTHER participants only (not self)
                                    if (kvp.Key == myAddress) continue;
                                    try
                                    {
                                        var packageJson = Newtonsoft.Json.Linq.JToken.Parse(kvp.Value);
                                        if (addrToId.TryGetValue(kvp.Key, out var frostId))
                                        {
                                            btreeMap[frostId] = packageJson;
                                        }
                                        else
                                        {
                                            LogUtility.Log($"[FROST] WARNING: Address '{kvp.Key}' not found in participant list, skipping", "FrostStartup.DKGRound2");
                                        }
                                    }
                                    catch (Exception parseEx)
                                    {
                                        LogUtility.Log($"[FROST] Failed to parse commitment for '{kvp.Key}': {parseEx.Message}", "FrostStartup.DKGRound2");
                                    }
                                }
                            }
                            var remappedCommitments = btreeMap.ToString(Newtonsoft.Json.Formatting.None);
                            LogUtility.Log($"[FROST] Round 2 BTreeMap built with {btreeMap.Count} entries for session {sessionId}", "FrostStartup.DKGRound2");

                            // Every dealer's commitment has exactly as many coefficients as the key's threshold: a higher-degree
                            // polynomial would make a key that needs more signers than attested (fourth review, round 6).
                            var expectedCoefficients = FrostDkgAttestation.CeremonyThreshold(session.ParticipantAddresses.Count, session.RequiredThreshold, session.RekeyOf);
                            var wrongDegree = (addressCommitments ?? new Dictionary<string, string>())
                                .Where(kvp => !FrostDkgBlame.CommitmentHasCoefficients(kvp.Value, expectedCoefficients)).Select(kvp => kvp.Key).ToList();
                            if (wrongDegree.Count > 0)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Round 1 commitments with other than {expectedCoefficients} coefficients: {string.Join(", ", wrongDegree)}" }));
                                return;
                            }

                            // Pre-validate: FROST part2() requires exactly (maxSigners - 1) other participants' commitments.
                            // If the count doesn't match, the FFI will return opaque error -4. Catch it early with a clear message.
                            var expectedCommitmentCount = session.ParticipantAddresses.Count - 1; // maxSigners minus self
                            if (btreeMap.Count != expectedCommitmentCount)
                            {
                                var errorMsg = $"FROST DKG Round 2 commitment count mismatch: expected {expectedCommitmentCount} " +
                                    $"(maxSigners={session.ParticipantAddresses.Count} minus self), got {btreeMap.Count}. " +
                                    $"This means {expectedCommitmentCount - btreeMap.Count} participant(s) did not complete Round 1. " +
                                    $"The coordinator should retry with only the confirmed participants.";
                                ErrorLogUtility.LogError(errorMsg, "FrostStartup.DKGRound2");
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = errorMsg }));
                                return;
                            }

                            // Call FROST native library to generate shares for other participants
                            var (sharesJson, round2Secret, errorCode) = FrostNative.DKGRound2GenerateShares(
                                session.Round1SecretPackage, remappedCommitments);

                            if (errorCode != FrostNative.SUCCESS || string.IsNullOrEmpty(sharesJson))
                            {
                                ErrorLogUtility.LogError($"FROST DKG Round 2 share generation failed. Error code: {errorCode}", "FrostStartup.DKGRound2");
                                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"FROST Round 2 share generation failed (error: {errorCode})" }));
                                return;
                            }

                            // NEW-19: seal every package (it carries the recipient's secret share in plaintext) to the
                            // recipient's registered validator key; the coordinator only ever relays ciphertext.
                            var idToAddress = BuildAddressToIdentifierMap(session.ParticipantAddresses).ToDictionary(kv => kv.Value, kv => kv.Key);
                            var sealEphemerals = new Dictionary<string, string>(StringComparer.Ordinal);
                            // To the keys taken at the start (round 14); a session from before them reads the registry.
                            var sealedShares = FrostShareCrypto.SealAll(sharesJson, sessionId, idToAddress,
                                a => session.ParticipantKeys.TryGetValue(a, out var k) ? k : FrostShareCrypto.VerifiedPublicKey(a), out var sealError, sealEphemerals);
                            if (sealedShares == null)
                            {
                                ErrorLogUtility.LogError($"FROST DKG Round 2: shares not released for session {sessionId}: {sealError}", "FrostStartup.DKGRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Round 2 shares cannot be sealed to every participant." }));
                                return;
                            }

                            // Store Round 2 state, and the participants' commitments it was made from (TryFinalizeDKG, Round 3).
                            // Only participants' commitments, and only now that they made a Round 2.
                            foreach (var kvp in addressCommitments!)
                                if (session.ParticipantAddresses.Contains(kvp.Key))
                                    session.Round1Commitments.TryAdd(kvp.Key, kvp.Value);
                            session.Round2Secret = round2Secret;
                            session.GeneratedSharesJson = sealedShares;
                            foreach (var (identifier, ephemeral) in sealEphemerals) session.SealEphemerals[identifier] = ephemeral;
                            FrostSessionStorage.MarkDkgStage(session, FrostSessionStorage.DkgStage.Round2);
                            round2Reserved?.Dispose(); // stored: it is counted as kept, not also as taken room
                            round2Hold.Dispose(); // stored: the answer is written without the lock (round 14)

                            LogUtility.Log($"[FROST] DKG Round 2 shares generated via native library for session {sessionId}", "FrostStartup.DKGRound2");

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await WriteCeremonyAnswerAsync(context, JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Round 2 shares generated via FROST native library",
                                SessionId = sessionId,
                                SharesGenerated = true,
                                GeneratedShares = sealedShares  // Coordinator collects and redistributes ciphertext only (NEW-19)
                            }, Formatting.Indented));
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG Round 2 error: {ex.Message}", "FrostStartup.DKGRound2");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// POST /frost/dkg/share - Receive encrypted share from another validator
                /// </summary>
                endpoints.MapPost("/frost/dkg/share", async context =>
                {
                    // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                    if (!FrostLibraryGate.Ready)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                        return;
                    }

                    // Not used by any coordinator, and an open door: anyone could put a commitment, share or verification
                    // into a validator's session ahead of the leader's, and the validator was then dropped as failing while
                    // its sender was never named (fourth review, round 4). It changes no session.
                    if (DkgSideRoutesClosed)
                    {
                        context.Response.StatusCode = StatusCodes.Status410Gone;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Not used: shares are taken from the leader's share batch." }));
                        return;
                    }
                    try
                    {
                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var share = JsonConvert.DeserializeObject<FrostDKGShareMessage>(body);

                            if (share == null)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid share"
                                }));
                                return;
                            }

                            // FIND-014 Fix: Bound encrypted share data size before it can reach FFI boundary
                            if (!string.IsNullOrEmpty(share.EncryptedShare) && share.EncryptedShare.Length > FrostSessionStorage.MAX_COMMITMENT_DATA_LENGTH)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"EncryptedShare exceeds maximum allowed size ({FrostSessionStorage.MAX_COMMITMENT_DATA_LENGTH} chars)"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Verify session exists
                            if (string.IsNullOrEmpty(share.SessionId) || !FrostSessionStorage.DKGSessions.TryGetValue(share.SessionId, out var session))
                            {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Session not found"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Verify sender is a participant in this session
                            if (string.IsNullOrEmpty(share.FromValidatorAddress) 
                                || !session.ParticipantAddresses.Contains(share.FromValidatorAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Sender is not a participant in this session"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Verify signature
                            if (string.IsNullOrEmpty(share.ValidatorSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Validator signature required"
                                }));
                                return;
                            }

                            var shareMessage = $"{share.SessionId}.{share.FromValidatorAddress}.{share.Timestamp}";
                            var sigValid = SignatureService.VerifySignature(share.FromValidatorAddress, shareMessage, share.ValidatorSignature);
                            if (!sigValid)
                            {
                                ErrorLogUtility.LogError($"FIND-0013 Security: Invalid validator signature for DKG share. Validator: {share.FromValidatorAddress}, Session: {share.SessionId}", "FrostStartup.DKGShare");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid validator signature"
                                }));
                                return;
                            }

                            // FIND-024 Fix: Persist the received share into the session
                            // NEW-19: only a share sealed to this validator is accepted; it is opened here.
                            if (!string.IsNullOrEmpty(share.EncryptedShare))
                            {
                                var myIdSingle = BuildAddressToIdentifierMap(session.ParticipantAddresses).TryGetValue(Globals.ValidatorAddress ?? "", out var mid) ? mid : null;
                                var myKeySingle = FrostShareCrypto.LocalValidatorPrivateKey();
                                if (myIdSingle != null && myKeySingle != null
                                    && FrostShareCrypto.TryOpen(share.EncryptedShare, myKeySingle, share.SessionId, myIdSingle, out var openedSingle))
                                    FrostSessionStorage.TakeDkgShare(session, share.FromValidatorAddress, openedSingle);
                                else
                                    LogUtility.Log($"[FROST] Refused a DKG share from {share.FromValidatorAddress} that is not sealed to this validator", "FrostStartup.DKGShare");
                            }

                            // FIND-024 Fix: Auto-trigger DKG finalization if all required shares received
                            var receivedCount = session.ReceivedSharesJson.Count;
                            var totalOtherParticipants = session.ParticipantAddresses.Count - 1;
                            if (receivedCount >= totalOtherParticipants) FrostSessionStorage.MarkDkgStage(session, FrostSessionStorage.DkgStage.SharesIn);
                            var dkgAutoFinalized = false;

                            if (receivedCount >= totalOtherParticipants && !session.IsCompleted 
                                && !string.IsNullOrEmpty(session.Round2Secret))
                            {
                                dkgAutoFinalized = TryFinalizeDKG(session);
                            }

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Share received and stored",
                                SessionId = share.SessionId,
                                FromValidator = share.FromValidatorAddress,
                                ReceivedShareCount = receivedCount,
                                RequiredShareCount = totalOtherParticipants,
                                DKGFinalized = dkgAutoFinalized
                            }, Formatting.Indented));
                        }
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                /// <summary>
                /// FIND-024 Fix: POST /frost/dkg/shares/{sessionId} - Batch receive all Round 2 generated shares from coordinator
                /// The coordinator collects each validator's generated shares from Round 2 and sends the full bundle
                /// to every validator. Each validator extracts the shares meant for them (by their participant ID)
                /// and stores them in ReceivedSharesJson. Once all required shares are received, DKG is auto-finalized
                /// via FrostNative.DKGRound3Finalize, producing the real group key, Taproot address, and key packages.
                /// </summary>
                endpoints.MapPost("/frost/dkg/shares/{sessionId}", async context =>
                {
                    // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                    if (!FrostLibraryGate.Ready)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                        return;
                    }

                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;

                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Session ID required" }));
                            return;
                        }

                        if (!FrostSessionStorage.DKGSessions.TryGetValue(sessionId, out var session))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Session not found" }));
                            return;
                        }

                        // The body is read before the session's lock is taken: a sender trickling its body held the lock, and
                        // the leader's batch to this validator timed out (fourth review, round 12).
                        string body;
                        using (var bodyReader = new StreamReader(context.Request.Body)) body = await bodyReader.ReadToEndAsync();
                        // The leader's signature is checked before the lock, and the lock is waited for a bounded time:
                        // unsigned bodies queued behind it were hashed one by one while the leader's batch waited (round 13).
                        // Within the sender's own counts, as Round 2's set is (FrostSignatureChecks).
                        if (session.LeaderSigned && !FrostSignatureChecks.Checked(FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session), session.ContentSigner ?? session.LeaderAddress,
                                FrostDkgLeaderAuth.ContentMessage("SHARES", sessionId, body), context.Request.Headers[FrostDkgLeaderAuth.ContentSignatureHeader].ToString(),
                                out var sharesSignatureRefusal, "This session's shares are sent by its leader, signed.", session))
                        {
                            context.Response.StatusCode = sharesSignatureRefusal == FrostSignatureChecks.Busy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = sharesSignatureRefusal }));
                            return;
                        }
                        if (!FromStartEndpoint(session, context))
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This session's shares come from the endpoint that started it." }));
                            return;
                        }
                        // A batch for another validator is refused before the lock: it reads only the body (round 16).
                        try
                        {
                            var addressed = Newtonsoft.Json.Linq.JObject.Parse(body);
                            var addressedTo = VerifiedXCore.Utilities.BoundedJson.TextOf(addressed["Recipient"], FrostRequestBodyLimits.NameBytes);
                            var myBatchId = !string.IsNullOrEmpty(Globals.ValidatorAddress) && BuildAddressToIdentifierMap(session.ParticipantAddresses).TryGetValue(Globals.ValidatorAddress, out var mine) ? mine : null;
                            if ((!string.IsNullOrEmpty(addressedTo) && addressedTo != Globals.ValidatorAddress)
                                || (myBatchId != null && addressed["AllGeneratedShares"] is Newtonsoft.Json.Linq.JObject batchShares && !BatchCarriesShareFor(batchShares, myBatchId, session.ParticipantAddresses)))
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This share batch is not addressed to this validator." }));
                                return;
                            }
                        }
                        catch (Newtonsoft.Json.JsonException) { } // judged under the lock as before
                        // One batch at a time per session, and none while it gives its attestation (round 11).
                        if (!await TakeGate(session.Gate, TimeSpan.FromSeconds(30), context.RequestAborted))
                        {
                            if (context.RequestAborted.IsCancellationRequested) return; // ended: nobody to answer
                            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Busy with this session; ask again." }));
                            return;
                        }
                        // The answer is made with the gate held and written once it is given back: a caller that does not read
                        // its answer would otherwise keep the gate, and the leader's request for this session's result would time out.
                        (int Status, string Answer) batchAnswer;
                        try
                        {
                            // The batch may settle the ceremony, which it does only with no other body being read for it.
                            using var reading = FrostCeremonyPostAuth.TakeReading(context, session);
                            batchAnswer = reading == null
                                ? (StatusCodes.Status503ServiceUnavailable, JsonConvert.SerializeObject(new { Success = false, Message = FrostCeremonyPostAuth.BeingRead }))
                                : ShareBatchAnswer(session, sessionId, body, FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session));
                        }
                        finally { session.Gate.Release(); }
                        context.Response.StatusCode = batchAnswer.Status;
                        await context.Response.WriteAsync(batchAnswer.Answer);
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG batch share distribution error: {ex.Message}", "FrostStartup.DKGSharesBatch");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// POST /frost/dkg/round3 - Submit Round 3 verification result
                /// </summary>
                endpoints.MapPost("/frost/dkg/round3", async context =>
                {
                    // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                    if (!FrostLibraryGate.Ready)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                        return;
                    }

                    // Not used by any coordinator, and an open door: anyone could put a commitment, share or verification
                    // into a validator's session ahead of the leader's, and the validator was then dropped as failing while
                    // its sender was never named (fourth review, round 4). It changes no session.
                    if (DkgSideRoutesClosed)
                    {
                        context.Response.StatusCode = StatusCodes.Status410Gone;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Not used: a ceremony finishes from its shares." }));
                        return;
                    }
                    try
                    {
                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var verification = JsonConvert.DeserializeObject<FrostDKGRound3Message>(body);

                            if (verification == null)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid verification"
                                }));
                                return;
                            }

                            // Get session
                            if (!FrostSessionStorage.DKGSessions.TryGetValue(verification.SessionId, out var session))
                            {
                                context.Response.StatusCode = StatusCodes.Status404NotFound;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Session not found"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Verify validator is a participant in this session
                            if (string.IsNullOrEmpty(verification.ValidatorAddress)
                                || !session.ParticipantAddresses.Contains(verification.ValidatorAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Validator is not a participant in this session"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Cryptographic signature verification
                            if (string.IsNullOrEmpty(verification.ValidatorSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Validator signature required"
                                }));
                                return;
                            }

                            var validatorMessage = $"{verification.SessionId}.{verification.ValidatorAddress}.{verification.Timestamp}";
                            var sigValid = SignatureService.VerifySignature(verification.ValidatorAddress, validatorMessage, verification.ValidatorSignature);
                            if (!sigValid)
                            {
                                ErrorLogUtility.LogError($"FIND-0013 Security: Invalid validator signature for DKG Round 3. Validator: {verification.ValidatorAddress}, Session: {verification.SessionId}", "FrostStartup.DKGRound3");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid validator signature"
                                }));
                                return;
                            }

                            // FIND-016 Fix: Prevent overwrite - each participant can only submit once per round
                            if (!session.Round3Verifications.TryAdd(verification.ValidatorAddress, verification.Verified))
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Verification already submitted for this validator in this session"
                                }));
                                return;
                            }

                            var verificationCount = session.Round3Verifications.Count;
                            var verifiedCount = session.Round3Verifications.Count(v => v.Value);
                            var requiredCount = (int)Math.Ceiling(session.ParticipantAddresses.Count * (session.RequiredThreshold / 100.0));

                            LogUtility.Log($"[FROST] DKG Round 3 verification from {verification.ValidatorAddress}: {verification.Verified}. Verified: {verifiedCount}/{requiredCount}", "FrostStartup.DKGRound3");

                            // FIND-024 Fix: If threshold reached, finalize DKG with real FROST native library
                            if (verifiedCount >= requiredCount && !session.IsCompleted)
                            {
                                if (!string.IsNullOrEmpty(session.Round2Secret))
                                {
                                    // Build BTreeMap JSON using FROST Identifiers from Package data (exclude self)
                                    var myAddrR3 = Globals.ValidatorAddress;
                                    var addrToIdR3 = BuildAddressToIdentifierMap(session.ParticipantAddresses);
                                    var r1Map = new Newtonsoft.Json.Linq.JObject();
                                    foreach (var c in session.Round1Commitments)
                                    {
                                        if (c.Key == myAddrR3) continue;
                                        try { var p = Newtonsoft.Json.Linq.JToken.Parse(c.Value); if (addrToIdR3.TryGetValue(c.Key, out var fid)) r1Map[fid] = p; } catch { }
                                    }
                                    var round1Json = r1Map.ToString(Newtonsoft.Json.Formatting.None);

                                    var s2Map = new Newtonsoft.Json.Linq.JObject();
                                    foreach (var s in session.ReceivedSharesJson)
                                    {
                                        try { var p = Newtonsoft.Json.Linq.JToken.Parse(s.Value); if (addrToIdR3.TryGetValue(s.Key, out var fid)) s2Map[fid] = p; } catch { }
                                    }
                                    var receivedSharesJsonStr = s2Map.ToString(Newtonsoft.Json.Formatting.None);

                                    var (groupPubkey, keyPackage, pubkeyPackage, finalizeError) = FrostNative.DKGRound3Finalize(
                                        session.Round2Secret, round1Json, receivedSharesJsonStr);

                                    if (finalizeError == FrostNative.SUCCESS && !string.IsNullOrEmpty(groupPubkey))
                                    {
                                        session.GroupPublicKey = groupPubkey;
                                        session.FinalKeyPackage = keyPackage;
                                        session.FinalPubkeyPackage = pubkeyPackage;

                                        // FIND-024 Fix: Derive Taproot address using NBitcoin (real Bech32m)
                                        session.TaprootAddress = DeriveTaprootAddress(groupPubkey);

                                        // Generate DKG proof with real data
                                        session.DKGProof = GenerateDKGProof(session.SessionId, groupPubkey, pubkeyPackage);
                                        var finishes = FrostSessionStorage.FinishDkg(session);

                                        // Persist key package for future signing, including sorted participant order
                                        var myAddr = Globals.ValidatorAddress;
                                        if (finishes && !string.IsNullOrEmpty(myAddr))
                                        {
                                            var sortedR3Order = session.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
                                            var dkgKeySaved = FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
                                            {
                                                SmartContractUID = session.SmartContractUID,
                                                ValidatorAddress = myAddr,
                                                KeyPackage = keyPackage,
                                                PubkeyPackage = pubkeyPackage,
                                                GroupPublicKey = groupPubkey,
                                                ParticipantOrderJson = JsonConvert.SerializeObject(sortedR3Order),
                                                CreatedTimestamp = TimeUtil.GetTime()
                                            });
                                            if (!dkgKeySaved)
                                            {
                                                // The key store refused (e.g. a different group key already exists for this contract) or
                                                // failed. A ceremony whose key was not persisted must not report success.
                                                session.IsCompleted = false;
                                                ErrorLogUtility.LogError($"FROST DKG finalize: key package for {session.SmartContractUID} was NOT persisted; ceremony marked incomplete.", "FrostStartup.DKGFinalize");
                                            }
                                        }

                                        if (finishes) LogUtility.Log($"[FROST] DKG ceremony completed with real crypto! Address: {session.TaprootAddress}", "FrostStartup.DKGRound3");
                                    }
                                    else
                                    {
                                        ErrorLogUtility.LogError($"FROST DKG Round 3 finalize failed. Error: {finalizeError}", "FrostStartup.DKGRound3");
                                    }
                                }
                                else
                                {
                                    ErrorLogUtility.LogError("DKG Round 3: Round2Secret is null - Round 2 may not have completed", "FrostStartup.DKGRound3");
                                }
                            }

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Verification received",
                                SessionId = verification.SessionId,
                                ValidatorAddress = verification.ValidatorAddress,
                                Verified = verification.Verified,
                                VerificationCount = verificationCount,
                                VerifiedCount = verifiedCount,
                                RequiredCount = requiredCount,
                                CeremonyCompleted = session.IsCompleted
                            }, Formatting.Indented));
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG Round 3 error: {ex.Message}", "FrostStartup.DKGRound3");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                /// <summary>
                /// GET /frost/dkg/round3/{sessionId} - Get Round 3 verifications for coordinator polling
                /// </summary>
                endpoints.MapGet("/frost/dkg/round3/{sessionId}", async context =>
                {
                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;

                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = false,
                                Message = "Session ID required"
                            }));
                            return;
                        }

                        // Get session
                        if (!FrostSessionStorage.DKGSessions.TryGetValue(sessionId, out var session))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = false,
                                Message = "Session not found"
                            }));
                            return;
                        }

                        // TM-K2: a held session's round data only for its leader or a participant, signed; from the signed-start
                        // height a caller with neither is banned for good.
                        if (await ReadRefusedAsync(context, FrostReadAuth.DkgRound3, sessionId, DkgReaders(session), session.StartRemoteIp, session)) return;

                        // Return all verifications collected so far
                        var verifications = session.Round3Verifications.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                        var verifiedCount = verifications.Count(v => v.Value);
                        var requiredCount = (int)Math.Ceiling(session.ParticipantAddresses.Count * (session.RequiredThreshold / 100.0));

                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = true,
                            Message = "Round 3 verifications retrieved",
                            SessionId = sessionId,
                            Verifications = verifications,
                            VerificationCount = verifications.Count,
                            VerifiedCount = verifiedCount,
                            RequiredCount = requiredCount,
                            ThresholdReached = verifiedCount >= requiredCount,
                            CeremonyCompleted = session.IsCompleted
                        }, Formatting.Indented));
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG Round 3 GET error: {ex.Message}", "FrostStartup.DKGRound3Get");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                /// <summary>
                /// POST /frost/dkg/abort - the ceremony's leader gives up a failed attempt: the session holds no place here
                /// from now on and its secrets are dropped (a later attempt runs under a new session and contract UID).
                /// Signed by the leader over "ABORT.{sessionId}.{leader}.{timestamp}", so no participant can end another's
                /// ceremony; a finished ceremony is not touched. Or, over "FINISHED." in its place and naming this validator, that the
                /// creation, or re-key, has its key: the place kept for its next attempt is free as well, also where the attempt was given up before.
                /// </summary>
                endpoints.MapPost("/frost/dkg/abort", async context =>
                {
                    try
                    {
                        using var reader = new StreamReader(context.Request.Body);
                        var request = JsonConvert.DeserializeObject<FrostDKGAbortRequest>(await reader.ReadToEndAsync());
                        if (request == null || string.IsNullOrEmpty(request.SessionId) || string.IsNullOrEmpty(request.LeaderAddress) || string.IsNullOrEmpty(request.LeaderSignature))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "SessionId, LeaderAddress and LeaderSignature are required" }));
                            return;
                        }
                        if (request.Finished) context.Response.Headers[KeptDkgPlace.FreedHeader] = "0";
                        // A start this validator refused for want of the priority fee holds nothing here, and is given up all the same:
                        // its coordinator comes back with a new one once the fee is paid, and no copy of this one is taken after that. So is
                        // one it still works on: looked for before the session, which is held by the time that ends.
                        var startSigners = FrostSessionStorage.SignersOfDkgStartAskedForFee(request.SessionId, request.LeaderAddress);
                        if (FrostSessionStorage.DKGSessions.TryGetValue(request.SessionId, out var session)
                            && !string.Equals(session.LeaderAddress, request.LeaderAddress, StringComparison.Ordinal)) session = null;
                        // The creation has its key: of an attempt given up here before, the place kept since is what is left.
                        var keptPlaceSigner = request.Finished ? FrostSessionStorage.SignerOfKeptDkgPlace(request.SessionId, request.LeaderAddress) : null;
                        var dkgAbortInDate = Math.Abs(TimeUtil.GetTime() - request.Timestamp) <= FrostSessionStorage.DKG_START_MAX_AGE_SECONDS;
                        var claimedSigner = VerifiedXCore.Services.SignatureService.ClaimedSigner(request.LeaderSignature, orOf: request.LeaderAddress);
                        // Nothing is known here of the start: remembered as given up where its leader says so, or the coordinator that the id names, with
                        // the owner's signature over that id (anybody can make an id that names a key of its own).
                        var startUnknown = session == null && startSigners.Count == 0 && keptPlaceSigner == null;
                        var ownersWord = !string.Equals(claimedSigner, request.LeaderAddress, StringComparison.Ordinal);
                        if (startUnknown && (!dkgAbortInDate || claimedSigner == null || !FrostSessionStorage.MayGiveUpUnknownDkgStart(request.SessionId, request.LeaderAddress, claimedSigner, request.RekeyOf)
                            || (ownersWord && (string.IsNullOrEmpty(request.OwnerSignature) || request.OwnerTimestamp is not { } ownerSignedAt || FrostSessionStorage.DelegatedOwnerTimeRefusal(ownerSignedAt, TimeUtil.GetTime()) != null))))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "No session of this leader" }));
                            return;
                        }
                        // Whoever has a refused start signs message after message to give it up, and each verifies, so none is counted: what the
                        // key that this one carries may give up is given up already, and it is answered without a check.
                        if (session == null && dkgAbortInDate && claimedSigner != null && FrostSessionStorage.GaveUpDkgStart(request.SessionId, request.LeaderAddress, claimedSigner)
                            && (keptPlaceSigner == null || !FrostSessionStorage.IsTheLeadersOr(keptPlaceSigner, claimedSigner, request.LeaderAddress)))
                        {
                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, Aborted = false }));
                            return;
                        }
                        // Signed by the leader, or by the coordinator a web wallet's owner delegated the ceremony to (the session's
                        // content signer, that of a start known here, or that of the start that took the place: a copy without the
                        // coordinator's signature may have opened the session since): that coordinator gives up its failed attempts as a leader does.
                        var abortMessage = FrostDKGAbortRequest.Message(request.SessionId, request.LeaderAddress, request.Timestamp, request.Finished ? Globals.ValidatorAddress ?? "" : null);
                        // Checked only while the sender's source has room, and counted there when it does not verify
                        // (FrostSignatureChecks).
                        // Every check is counted, a completed ceremony's too, and within the leader's count for the session; a copy
                        // of an abort that verified this minute is not checked again.
                        var dkgAbortSource = session != null ? FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session) : FrostSignatureChecks.OfStartOrBackup(context);
                        var dkgAbortVerified = false;
                        string dkgAbortRefusal = "";
                        string? dkgAbortSigner = null;
                        if (startUnknown)
                        {
                            // Counted for the leader, whoever of the two signed it: nothing else limits those that verify.
                            var countedIn = FrostSessionStorage.ChecksOfUnknownStarts(request.LeaderAddress);
                            bool Signs(string signer, string message, string signature) =>
                                FrostSignatureChecks.Checked(dkgAbortSource, signer, message, signature, out dkgAbortRefusal, "Invalid or old leader signature", countedIn, countAs: request.LeaderAddress);
                            dkgAbortVerified = (!ownersWord || Signs(request.LeaderAddress, $"{request.SessionId}.{request.LeaderAddress}.{request.OwnerTimestamp}", request.OwnerSignature!))
                                && Signs(claimedSigner!, abortMessage, request.LeaderSignature);
                            if (dkgAbortVerified) dkgAbortSigner = claimedSigner;
                        }
                        else if (dkgAbortInDate)
                        {
                            // The coordinator first when there is one (it is the one that gives up a delegated ceremony), and both
                            // under one place: an abort signed by the coordinator is never charged as a leader's that did not verify.
                            var abortSigners = startSigners.Concat(new[] { session?.ContentSigner, keptPlaceSigner, request.LeaderAddress })
                                .Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).Distinct(StringComparer.Ordinal).ToArray();
                            dkgAbortVerified = FrostSignatureChecks.CheckedByAny(dkgAbortSource, abortSigners, abortMessage, request.LeaderSignature, out dkgAbortSigner, out dkgAbortRefusal, "Invalid or old leader signature", session, ofFinished: request.Finished);
                        }
                        if (dkgAbortRefusal == FrostSignatureChecks.Busy)
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostSignatureChecks.Busy }));
                            return;
                        }
                        if (!dkgAbortVerified)
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid or old leader signature" }));
                            return;
                        }
                        // The session held now, not the one found above: the start may have been kept, or have taken the place of a copy's
                        // meanwhile. A copy of a message acted on before has nothing left to do.
                        var givenUp = dkgAbortSigner == null ? null : FrostSessionStorage.GiveUpDkgStartAskedForFee(request.SessionId, request.LeaderAddress, dkgAbortSigner, startUnknown);
                        var aborted = givenUp != null && FrostSessionStorage.AbortDkg(givenUp);
                        if (request.Finished && dkgAbortSigner != null && FrostSessionStorage.GiveBackDkgPlace(request.SessionId, request.LeaderAddress, dkgAbortSigner))
                            context.Response.Headers[KeptDkgPlace.FreedHeader] = "1";
                        if (aborted) LogUtility.Log($"[FROST] DKG session {request.SessionId} given up by its leader {request.LeaderAddress}.", "FrostStartup.DKGAbort");
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, Aborted = aborted }));
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG abort error: {ex.Message}", "FrostStartup.DKGAbort");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// POST /frost/dkg/reveal/{sessionId} - the one-time key this validator sealed its share for one recipient
                /// with, against that recipient's signed report that the share was bad. The coordinator opens the share
                /// it relayed and checks it against this validator's commitment, which settles the report (fourth review,
                /// round 9). Only for the reporting recipient's own share: it holds that share already.
                /// </summary>
                endpoints.MapPost("/frost/dkg/reveal/{sessionId}", async context =>
                {
                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;
                        string body;
                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var buffer = new char[4097];
                            var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                            if (read > 4096)
                            {
                                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                                return;
                            }
                            body = new string(buffer, 0, read);
                        }
                        var request = Newtonsoft.Json.Linq.JObject.Parse(body);
                        var accuser = request["Accuser"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string)request["Accuser"]! : null;
                        var signature = request["Signature"]?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string)request["Signature"]! : null;
                        var myAddress = Globals.ValidatorAddress;
                        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(accuser) || string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(myAddress)
                            || !FrostSessionStorage.DKGSessions.TryGetValue(sessionId, out var session)
                            || session.ParticipantAddresses == null || !session.ParticipantAddresses.Contains(accuser) || accuser == myAddress)
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "No such share" }));
                            return;
                        }
                        // By their hashes, which is all a finished ceremony keeps of the commitments.
                        var accuserCommitment = FrostSessionStorage.CommitmentHashOf(session, accuser);
                        var myCommitment = FrostSessionStorage.CommitmentHashOf(session, myAddress);
                        // The report's signature is checked within the sender's counts (FrostSignatureChecks): the accuser's key is public.
                        var revealRefusal = "Not a signed report of this share's recipient";
                        if (string.IsNullOrEmpty(accuserCommitment) || string.IsNullOrEmpty(myCommitment)
                            || !FrostSignatureChecks.Checked(FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session), accuser,
                                FrostDkgBlame.AccusationMessageOf(sessionId, session.StartBodyHash, accuser, myAddress, accuserCommitment, myCommitment), signature, out revealRefusal, revealRefusal, session))
                        {
                            context.Response.StatusCode = revealRefusal == FrostSignatureChecks.Busy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = revealRefusal }));
                            return;
                        }
                        if (!BuildAddressToIdentifierMap(session.ParticipantAddresses).TryGetValue(accuser, out var identifier)
                            || !session.SealEphemerals.TryGetValue(identifier, out var ephemeral))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "No such share" }));
                            return;
                        }
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, EphemeralKey = ephemeral }));
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG reveal error: {ex.Message}", "FrostStartup.DKGReveal");
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Unreadable request" }));
                    }
                });

                /// <summary>
                /// GET /frost/dkg/result/{sessionId} - Get DKG ceremony result
                /// </summary>
                endpoints.MapGet("/frost/dkg/result/{sessionId}", async context =>
                {
                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;

                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = false,
                                Message = "Session ID required"
                            }));
                            return;
                        }

                        // Get session
                        if (!FrostSessionStorage.DKGSessions.TryGetValue(sessionId, out var session))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = false,
                                Message = "Session not found"
                            }));
                            return;
                        }

                        // TM-K2: a held session's result only for its leader or a participant, signed; from the signed-start
                        // height a caller with neither is banned for good.
                        if (await ReadRefusedAsync(context, FrostReadAuth.DkgResult, sessionId, DkgReaders(session), session.StartRemoteIp, session)) return;

                        // One network's requests for a session's result, a few at a time: each takes the session's gate in turn.
                        // The endpoint that started the session (its coordinator) has places of its own: others in its
                        // network holding theirs with requests they do not read left the coordinator none.
                        var resultSource = ResultAskSource(session, context.Connection.RemoteIpAddress, context.Request.Headers, sessionId, FrostSignatureChecks.OfHeldSession(context, session.StartRemoteIp, session));
                        if (!session.EnterResultAsk(resultSource))
                        {
                            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This session's result is already being asked for; wait for that answer." }));
                            return;
                        }
                        // The request keeps its place until its answer is written: one that is not read still counts.
                        try
                        {
                        int resultStatus;
                        string resultAnswer;
                        if (!await TakeGate(session.Gate, TimeSpan.FromSeconds(30), context.RequestAborted)) // not while a share batch is being taken (round 11); bounded (round 12)
                        {
                            if (context.RequestAborted.IsCancellationRequested) return; // ended: nobody to answer
                            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Busy taking a share batch; ask again." }));
                            return;
                        }
                        // The answer is made with the gate held and written once it is given back: a caller that does not read
                        // its answer would otherwise keep the gate, and the share batch waiting for it would time out.
                        try { (resultStatus, resultAnswer) = DkgResultAnswer(session, sessionId); }
                        finally { session.Gate.Release(); }

                        context.Response.StatusCode = resultStatus;
                        await context.Response.WriteAsync(resultAnswer);
                        }
                        finally { session.LeaveResultAsk(resultSource); }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"DKG result GET error: {ex.Message}", "FrostStartup.DKGResult");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                #endregion

                #region Signing Endpoints (2-round ceremony)

                /// <summary>
                /// POST /frost/sign/start - Leader broadcasts signing ceremony initiation
                /// </summary>
                endpoints.MapPost("/frost/sign/start", async context =>
                {
                    try
                    {
                        // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                        if (!FrostLibraryGate.Ready)
                        {
                            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                            return;
                        }

                        // FIND-0013 Fix: Opportunistic cleanup
                        FrostSessionStorage.CleanupOldSessions();

                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var request = JsonConvert.DeserializeObject<FrostSigningStartRequest>(body);

                            if (request == null)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Invalid request body"
                                }));
                                return;
                            }

                            // A start found signed from its headers before its body was read names what they named.
                            if (FrostSigningPreAuth.StartBodyRefusal(context, request) is { } notAsHeaded)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = notAsHeaded }));
                                return;
                            }

                            // FIND-0013 Fix: Input validation bounds
                            if (string.IsNullOrEmpty(request.SessionId) || request.SessionId.Length > FrostSessionStorage.MAX_SESSION_ID_LENGTH)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"Invalid SessionId (max {FrostSessionStorage.MAX_SESSION_ID_LENGTH} characters)"
                                }));
                                return;
                            }

                            // A signing start is authorized by the same "{session}.{leader}.{timestamp}" signature a key
                            // ceremony's start and share batch carry: every participant of a leader's ceremony could start
                            // signing under that leader's name (fifth review, round 16). Key ceremonies' ids carry the
                            // leader's tag; signing ids never do.
                            if (FrostDkgLeaderAuth.IsTagged(request.SessionId))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "A key ceremony's session id is not a signing session's." }));
                                return;
                            }

                            if (request.SignerAddresses == null || request.SignerAddresses.Count == 0 
                                || request.SignerAddresses.Count > FrostSessionStorage.MAX_PARTICIPANTS)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"SignerAddresses must be 1-{FrostSessionStorage.MAX_PARTICIPANTS}"
                                }));
                                return;
                            }

                            if (request.RequiredThreshold < FrostSessionStorage.MIN_THRESHOLD 
                                || request.RequiredThreshold > FrostSessionStorage.MAX_THRESHOLD)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"RequiredThreshold must be {FrostSessionStorage.MIN_THRESHOLD}-{FrostSessionStorage.MAX_THRESHOLD}"
                                }));
                                return;
                            }

                            // FIND-0013 Fix: Enforce maximum concurrent session cap (in all, per leader, per vault, per input)
                            FrostSessionStorage.DropFinishedForRoom(); // finished sessions make way (round 35)
                            var noRoom = FrostSessionStorage.SigningStartRefusal(FrostSessionStorage.SigningSessions.Values.ToList(), null, null); // nothing to be had in any room; the leader's own room once it is known to be the leader
                            if (noRoom != null)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = noRoom
                                }));
                                return;
                            }

                            // The leader is who it says, and the start is recent, before any work is done for it: Authorize
                            // decompiles the vault's contract and the prior-transaction check asks Electrum, and anybody could
                            // make every validator do both with a start nobody signed (#274, C-224).
                            if (string.IsNullOrEmpty(request.LeaderAddress) || string.IsNullOrEmpty(request.LeaderSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "LeaderAddress and leader signature required" }));
                                return;
                            }
                            if (Math.Abs(TimeUtil.GetTime() - request.Timestamp) > FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "The signing start's timestamp is too far from this validator's clock." }));
                                return;
                            }
                            // A signature the leader gave for something else reads as a leader's signature under this id.
                            if (FrostDkgLeaderAuth.IsReserved(request.SessionId))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This session id is reserved." }));
                                return;
                            }
                            // Counted with the sender's own source; one found signed before its body was read (FrostSigningPreAuth),
                            // or by an earlier copy of this start, is not checked again.
                            var signingStartChecks = FrostSignatureChecks.OfStartOrBackup(context);
                            if (!FrostSignatureChecks.CheckedOnce(signingStartChecks, request.LeaderAddress, $"{request.SessionId}.{request.LeaderAddress}.{request.Timestamp}", request.LeaderSignature,
                                    request.Timestamp, FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS, out var signingStartBusy))
                            {
                                context.Response.StatusCode = signingStartBusy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = signingStartBusy ? FrostSignatureChecks.Busy : "Invalid leader signature" }));
                                return;
                            }

                            // A vault or a key is named by its UID as the chain records it. The look-ups below take other
                            // spellings of it for it, and what is recorded for a payment is filed under the UID as sent.
                            if (!FrostSigningAuthorization.IsUidAsRecorded(request.SmartContractUID))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "The vault's UID is not spelled as the chain records it." }));
                                return;
                            }

                            // SECURITY: a validator must never produce a share over a sighash it cannot
                            // tie to an authorized spend. Rebuild the sighash from the unsigned tx +
                            // prevouts, require the inputs to be the contract vault, the outputs to be
                            // the consensus-recorded destination (bounded) or vault change, and the
                            // leader to be the owner / a registered validator / a known caster.
                            // WithdrawalRequestHash (or the bridge-exit reference) is MANDATORY.
                            var (authOk, authReason) = FrostSigningAuthorization.Authorize(request);
                            if (!authOk)
                            {
                                var authIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                                ErrorLogUtility.LogError($"FROST sign/start REFUSED (unauthorized spend) from IP={authIp}, leader={request.LeaderAddress}, sc={request.SmartContractUID}, wrh={request.WithdrawalRequestHash}: {authReason}",
                                    "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"Unauthorized signing request: {authReason}"
                                }));
                                return;
                            }
                            if (FrostSigningAuthorization.NotReadyToStartSigning() is { } notReady)
                            {
                                LogUtility.Log($"[FROST] sign/start refused for {request.SmartContractUID} / {request.WithdrawalRequestHash}: {notReady}", "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = notReady }));
                                return;
                            }

                            // Durable double-payout guard: if THIS validator already signed a different
                            // transaction for this withdrawal, allow a new one only if the old one was
                            // conflicted away on-chain. If it confirmed, the withdrawal is already paid —
                            // refuse regardless of what the in-memory tracker remembers (it expires after 24h).
                            var (priorOk, priorReason) = await CheckPriorSignedTransactionAsync(request.SmartContractUID, request.WithdrawalRequestHash!, request.BtcTxId, request.TxInputOutpoints);
                            if (!priorOk)
                            {
                                LogUtility.Log($"[FROST Dedup] BLOCKED signing start for withdrawal {request.WithdrawalRequestHash}: {priorReason}", "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = priorReason }));
                                return;
                            }

                            // FIND-028: Validator-side withdrawal dedup check (per input, sighash-aware).
                            // Verify that we haven't already signed a DIFFERENT transaction for this
                            // withdrawal input, and that no other withdrawal's signed tx is outstanding
                            // for the contract unless this tx conflicts with it. This is the network-level
                            // defense against double-spend — even if the coordinator's code is modified.
                            ISet<string>? reclaimablePinsForStart = null; // fund-loss audit item 7: reused by the atomic record below
                            if (!string.IsNullOrEmpty(request.WithdrawalRequestHash))
                            {
                                var (blocked, reason) = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker
                                    .CheckWithdrawalSigning(request.SmartContractUID, request.WithdrawalRequestHash,
                                        request.InputIndex, request.MessageHash, request.AllInputSighashes, request.TxInputOutpoints,
                                        transactionScope: FrostSigningAuthorization.SigningScope(request.SmartContractUID, request.BtcTxId));

                                // If blocked by a contract outpoint pin, check on-chain whether the pinned
                                // tx(s) have since confirmed (or can no longer confirm) — released pins drop
                                // out and the check re-runs. Pins have no time expiry; observed on-chain
                                // resolution is the ONLY release. With withdrawal concurrency, a pin whose tx
                                // is being withheld may also be reclaimed (ResolveReclaimablePinsAsync).
                                if (blocked && reason.Contains(VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.PinMarker))
                                {
                                    ISet<string>? reclaimable = null;
                                    if (VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ConcurrencyMode && request.TxInputOutpoints != null)
                                    {
                                        await TryReleaseContractPinIfObservedOnChain(request.SmartContractUID, request.WithdrawalRequestHash, request.TxInputOutpoints);
                                        reclaimable = await ResolveReclaimablePinsAsync(request.SmartContractUID, request.WithdrawalRequestHash, request.TxInputOutpoints);
                                    }
                                    else
                                    {
                                        // Legacy: the blocking pin need not overlap (a disjoint tx is what it refuses).
                                        await TryReleaseContractPinIfObservedOnChain(request.SmartContractUID);
                                    }

                                    reclaimablePinsForStart = reclaimable;
                                    (blocked, reason) = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker
                                        .CheckWithdrawalSigning(request.SmartContractUID, request.WithdrawalRequestHash,
                                            request.InputIndex, request.MessageHash, request.AllInputSighashes, request.TxInputOutpoints, reclaimable,
                                            FrostSigningAuthorization.SigningScope(request.SmartContractUID, request.BtcTxId));
                                }

                                if (blocked)
                                {
                                    LogUtility.Log($"[FROST Dedup] BLOCKED signing start for withdrawal {request.WithdrawalRequestHash} input {request.InputIndex}: {reason}",
                                        "FrostStartup.SignStart");
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                    {
                                        Success = false,
                                        Message = $"FIND-028: {reason}"
                                    }));
                                    return;
                                }

                                // Verify the withdrawal request exists in local DB and is not completed
                                var withdrawalReq = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest
                                    .GetByTransactionHash(request.WithdrawalRequestHash, request.SmartContractUID);
                                if (withdrawalReq != null && withdrawalReq.IsCompleted)
                                {
                                    LogUtility.Log($"[FROST Dedup] BLOCKED: Withdrawal already completed on-chain: {request.WithdrawalRequestHash}",
                                        "FrostStartup.SignStart");
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                    {
                                        Success = false,
                                        Message = "Withdrawal request already completed on-chain"
                                    }));
                                    return;
                                }
                            }

                            // Unified MPC: Any VFX wallet owner can coordinate signing (not just validators).
                            if (string.IsNullOrEmpty(request.LeaderAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "LeaderAddress required"
                                }));
                                return;
                            }

                            // Cryptographic signature verification (any valid VFX address accepted)
                            if (string.IsNullOrEmpty(request.LeaderSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Leader signature required"
                                }));
                                return;
                            }

                            // A session id is opened once: an open one is not touched, and one this validator opened before
                            // (since finished, aborted or cleaned up) is not opened again under a signature still in date
                            // (fifth review, round 17).
                            // Matched on what was signed, not on the signature's spelling: one signature verifies under
                            // several encodings, and a copy re-encoded by a forwarder made the leader's own start a stranger
                            // (round 19).
                            if (FrostSessionStorage.SigningSessions.TryGetValue(request.SessionId, out var openSession)
                                && !string.IsNullOrEmpty(openSession.StartMessage)
                                && !string.IsNullOrEmpty(request.ContentSignature)
                                && string.Equals(openSession.StartMessage, FrostDkgLeaderAuth.SigningStartMessage(request), StringComparison.Ordinal)
                                && FrostSignatureChecks.CheckedOnce(signingStartChecks, openSession.LeaderAddress, openSession.StartMessage, request.ContentSignature,
                                    request.Timestamp, FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS, out var openCheckBusy) | openCheckBusy)
                            {
                                if (openCheckBusy)
                                {
                                    // Not checked: its sender's source used its checks. Asked again, not refused for good.
                                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostSignatureChecks.Busy }));
                                    return;
                                }
                                // The leader's own start, arriving after a copy of it opened the session: the same session (round 18), and the
                                // address it came from keeps a count of failed checks of its own (FrostSignatureChecks.NoteKeyEndpoint).
                                FrostSignatureChecks.NoteKeyEndpoint(openSession, openSession.LeaderAddress, FrostSignatureChecks.Of(context), atStart: true);
                                context.Response.StatusCode = StatusCodes.Status200OK;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, Message = "Signing ceremony already started", SessionId = request.SessionId, MessageHash = openSession.MessageHash, NonceGenerated = true }));
                                return;
                            }
                            if (FrostSessionStorage.SigningSessions.ContainsKey(request.SessionId) || FrostSessionStorage.SigningStartSeen(request.SessionId))
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Signing session already exists" }));
                                return;
                            }

                            // The leader's signature over this session, leader and time was checked above, before any work was done
                            // for the start: the request has not changed since, so it is not checked a second time.

                            // A vault the chain watches is signed only for a start its leader signed in full: the plain
                            // signature names no content, and any signer holding one of the leader's could open a session
                            // under it with content of its own and take the leader's places (fifth review, round 17).
                            // Such signings are led by validators, which sign their starts on their own nodes.
                            var contentCheckBusy = false;
                            if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(request.SmartContractUID) != null
                                && (string.IsNullOrEmpty(request.ContentSignature)
                                    || !FrostSignatureChecks.CheckedOnce(signingStartChecks, request.LeaderAddress, FrostDkgLeaderAuth.SigningStartMessage(request), request.ContentSignature,
                                        request.Timestamp, FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS, out contentCheckBusy)))
                            {
                                context.Response.StatusCode = contentCheckBusy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = contentCheckBusy ? FrostSignatureChecks.Busy : "A signing start for this vault is signed in full by its leader." }));
                                return;
                            }

                            // An older start of the leader's does not take the place of a newer one open here for the same
                            // input: a copy of an attempt this validator missed, sent while the leader's retry was under way,
                            // was recorded as the leader's session and the retry's Round 2 refused (round 19).
                            // And the newest start verified here for the input is remembered, so starts the leader gave up are
                            // refused even once the newer session has gone, and the older sessions it gave up free their
                            // places (round 20). So does one of the same timestamp: a leader has one session for an input here.
                            if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(request.SmartContractUID) != null)
                            {
                                if (!FrostSessionStorage.TakeStartOrder(request.LeaderAddress, request.SmartContractUID, request.WithdrawalRequestHash, request.InputIndex, request.Timestamp))
                                {
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "A newer start of this leader holds this input here." }));
                                    return;
                                }
                                FrostSessionStorage.DropSupersededSigningSessions(request.LeaderAddress, request.SmartContractUID, request.WithdrawalRequestHash, request.InputIndex, request.Timestamp, request.SessionId);
                            }
                            else
                            {
                                // A vault the chain does not watch: its start is not signed in full, so it gives up nothing
                                // that is still open. The leader's finished sessions for the input make way for the new one:
                                // kept beside it, one leader starting an input again and again filled what is kept.
                                FrostSessionStorage.DropSupersededSigningSessions(request.LeaderAddress, request.SmartContractUID, request.WithdrawalRequestHash, request.InputIndex, request.Timestamp, request.SessionId, finishedOnly: true);
                            }

                            // The leader is who it says: its room here, and a start that is not an old one sent again.
                            if (Math.Abs(TimeUtil.GetTime() - request.Timestamp) > FrostSessionStorage.SIGNING_START_MAX_AGE_SECONDS)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "The signing start's timestamp is too far from this validator's clock." }));
                                return;
                            }
                            // A requester's place is its vault's; a holder's or a caster's is its own, in the room that follows
                            // the validator set.
                            var ledByRequester = FrostSigningAuthorization.LedByRequester(request.LeaderAddress, request.SmartContractUID);
                            var signedForVault = FrostSigningAuthorization.VaultOf(request.SmartContractUID);
                            FrostSessionStorage.DropFinishedForRoom();
                            var noRoomForLeader = FrostSessionStorage.SigningStartRefusal(FrostSessionStorage.SigningSessions.Values.ToList(), request.LeaderAddress, request.MessageHash, ledByRequester, signedForVault);
                            if (noRoomForLeader != null)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = noRoomForLeader }));
                                return;
                            }

                            // Every input of a vault the chain does not watch spends a confirmed coin. Asked only for a start
                            // whose leader signed it, recently, with room here, so no caller (nor an old start sent again) makes
                            // this validator query Electrum. Nothing is recorded before this point for such a vault.
                            if (await FrostSigningAuthorization.UnconfirmedInputToSign(request.SmartContractUID, request.TxInputOutpoints) is { } unconfirmedInput)
                            {
                                LogUtility.Log($"[FROST] sign/start refused for {request.SmartContractUID} / {request.WithdrawalRequestHash}: {unconfirmedInput}", "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = unconfirmedInput }));
                                return;
                            }

                            // FIND-024 Fix: Load this validator's key package and generate nonces
                            // As the holder the leader named: a holder that has stopped validating still holds its share,
                            // filed under the address it validated as (FrostHolderIdentity).
                            var myAddr = FrostHolderIdentity.For(request.SmartContractUID, FrostDkgGuard.ResolveOnChainGroupPublicKey(request.SmartContractUID), request.SignerAddresses)
                                ?? Globals.ValidatorAddress;

                            // The contract's on-chain vault key. Any key package we use or relabel for this
                            // contract MUST carry this group key; otherwise a leader could steer us onto a
                            // junk DKG's key (or another contract's key) via the leader-supplied CeremonyId.
                            var expectedGroupKey = FrostDkgGuard.ResolveOnChainGroupPublicKey(request.SmartContractUID);
                            if (string.IsNullOrWhiteSpace(expectedGroupKey))
                            {
                                ErrorLogUtility.LogError($"FROST sign/start REFUSED for SC={request.SmartContractUID}: contract vault key could not be resolved from chain state.", "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Contract vault key could not be resolved from chain state" }));
                                return;
                            }

                            // 1. Direct SCUID lookup — but only if it IS the vault key (a shadowing record is ignored).
                            var keyStore = FrostValidatorKeyStore.GetKeyPackage(request.SmartContractUID, myAddr);
                            if (keyStore != null && !string.IsNullOrEmpty(keyStore.KeyPackage)
                                && !FrostDkgGuard.KeyPackageMatchesContract(keyStore.GroupPublicKey, expectedGroupKey))
                            {
                                ErrorLogUtility.LogError($"FROST sign/start: record labelled SC={request.SmartContractUID} carries group key {keyStore.GroupPublicKey} but the vault key is {expectedGroupKey}; ignoring it.", "FrostStartup.SignStart");
                                keyStore = null;
                            }

                            // 2. Authoritative fallback: the record whose group key IS the vault key (stored under
                            //    its ceremony id until first use). Relabel it to the real SCUID.
                            if (keyStore == null || string.IsNullOrEmpty(keyStore.KeyPackage))
                            {
                                keyStore = FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey(expectedGroupKey, myAddr);
                                if (keyStore != null && !string.IsNullOrEmpty(keyStore.KeyPackage)
                                    && !string.Equals(keyStore.SmartContractUID, request.SmartContractUID, StringComparison.Ordinal))
                                {
                                    // Fund-loss audit item 4: a record filed under ANOTHER on-chain contract is that
                                    // contract's share; a body copying its group key must not borrow (and relabel) it.
                                    if (!FrostDkgGuard.MayAdoptKeyRecord(keyStore.SmartContractUID, request.SmartContractUID, keyStore.GroupPublicKey, out var adoptReason))
                                    {
                                        ErrorLogUtility.LogError($"FROST sign/start REFUSED for SC={request.SmartContractUID}: {adoptReason}", "FrostStartup.SignStart");
                                        keyStore = null;
                                    }
                                    else
                                    {
                                        LogUtility.Log($"[FROST] Key found via vault group key for SC={request.SmartContractUID} (was stored as {keyStore.SmartContractUID}). Auto-updating.",
                                            "FrostStartup.SignStart");
                                        if (FrostValidatorKeyStore.UpdateSmartContractUID(keyStore.Id, request.SmartContractUID))
                                            keyStore.SmartContractUID = request.SmartContractUID;
                                    }
                                }
                            }

                            // 3. Leader-supplied CeremonyId — accepted ONLY if that record carries the vault key.
                            if ((keyStore == null || string.IsNullOrEmpty(keyStore.KeyPackage))
                                && !string.IsNullOrEmpty(request.CeremonyId))
                            {
                                keyStore = FrostValidatorKeyStore.GetKeyPackage(request.CeremonyId, myAddr);
                                if (keyStore != null && !string.IsNullOrEmpty(keyStore.KeyPackage))
                                {
                                    if (!FrostDkgGuard.KeyPackageMatchesContract(keyStore.GroupPublicKey, expectedGroupKey))
                                    {
                                        ErrorLogUtility.LogError($"FROST sign/start: CeremonyId fallback key for SC={request.SmartContractUID} has group key {keyStore.GroupPublicKey} but the vault key is {expectedGroupKey}; refusing to relabel or use it.",
                                            "FrostStartup.SignStart");
                                        keyStore = null;
                                    }
                                    else if (!FrostDkgGuard.MayAdoptKeyRecord(keyStore.SmartContractUID, request.SmartContractUID, keyStore.GroupPublicKey, out var adoptReason))
                                    {
                                        ErrorLogUtility.LogError($"FROST sign/start REFUSED for SC={request.SmartContractUID}: {adoptReason}", "FrostStartup.SignStart");
                                        keyStore = null;
                                    }
                                    else
                                    {
                                        LogUtility.Log($"[FROST] Key found via CeremonyId fallback for SC={request.SmartContractUID} (was {request.CeremonyId}). Auto-updating.",
                                            "FrostStartup.SignStart");
                                        if (FrostValidatorKeyStore.UpdateSmartContractUID(keyStore.Id, request.SmartContractUID))
                                            keyStore.SmartContractUID = request.SmartContractUID;
                                    }
                                }
                            }

                            // Fallback: look up via FrostGroupPublicKey from VBTCContractV2
                            if (keyStore == null || string.IsNullOrEmpty(keyStore.KeyPackage))
                            {
                                var vbtcContract = VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(request.SmartContractUID);
                                if (vbtcContract != null && !string.IsNullOrEmpty(vbtcContract.FrostGroupPublicKey))
                                {
                                    keyStore = FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey(vbtcContract.FrostGroupPublicKey, myAddr);
                                    if (keyStore != null && !string.IsNullOrEmpty(keyStore.KeyPackage)
                                        && FrostDkgGuard.KeyPackageMatchesContract(keyStore.GroupPublicKey, expectedGroupKey)
                                        && FrostDkgGuard.MayAdoptKeyRecord(keyStore.SmartContractUID, request.SmartContractUID, keyStore.GroupPublicKey, out _)) // fund-loss audit item 4
                                    {
                                        // Auto-fix: update the key store record to use the real SCUID
                                        LogUtility.Log($"[FROST] Key found via GroupPublicKey fallback for SC={request.SmartContractUID} (was stored as {keyStore.SmartContractUID}). Auto-updating.",
                                            "FrostStartup.SignStart");
                                        if (FrostValidatorKeyStore.UpdateSmartContractUID(keyStore.Id, request.SmartContractUID))
                                            keyStore.SmartContractUID = request.SmartContractUID;
                                    }
                                    else
                                    {
                                        keyStore = null;
                                    }
                                }
                            }

                            if (keyStore == null || string.IsNullOrEmpty(keyStore.KeyPackage))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "No FROST key package found for this contract. DKG may not have completed."
                                }));
                                return;
                            }

                            // Final gate: whichever path produced the key, it must be THIS contract's vault key.
                            if (!FrostDkgGuard.KeyPackageMatchesContract(keyStore.GroupPublicKey, expectedGroupKey))
                            {
                                ErrorLogUtility.LogError($"FROST sign/start REFUSED for SC={request.SmartContractUID}: key package group key {keyStore.GroupPublicKey} != contract vault key {expectedGroupKey}.",
                                    "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = "Key package does not belong to this contract's vault"
                                }));
                                return;
                            }

                            // The share chosen, whichever way it was found (a share restored under a ceremony id is relabeled
                            // above): one restored from peers gives no share for a payment opened before it was restored.
                            if (!string.IsNullOrEmpty(request.WithdrawalRequestHash)
                                && RestoredShareRefusal(keyStore, request.SmartContractUID, request.WithdrawalRequestHash) is { } restoredRefusal)
                            {
                                LogUtility.Log($"[FROST Dedup] BLOCKED signing start for {request.WithdrawalRequestHash}: {restoredRefusal}", "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = restoredRefusal }));
                                return;
                            }

                            // Call FROST native library to generate nonce commitment
                            var (nonceCommitment, nonceSecret, nonceError) = FrostNative.SignRound1Nonces(keyStore.KeyPackage);
                            if (nonceError != FrostNative.SUCCESS || string.IsNullOrEmpty(nonceCommitment))
                            {
                                System.Security.Cryptography.CryptographicOperations.ZeroMemory(nonceSecret);
                                ErrorLogUtility.LogError($"FROST Sign Round 1 nonce generation failed. Error: {nonceError}", "FrostStartup.SignStart");
                                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = $"FROST nonce generation failed (error: {nonceError})"
                                }));
                                return;
                            }

                            // Load stored participant order from DKG key store if available
                            List<string>? storedOrder = null;
                            if (!string.IsNullOrEmpty(keyStore.ParticipantOrderJson))
                            {
                                try
                                {
                                    storedOrder = JsonConvert.DeserializeObject<List<string>>(keyStore.ParticipantOrderJson);
                                    LogUtility.Log($"[FROST] Loaded stored participant order from DKG key store ({storedOrder?.Count ?? 0} entries)", "FrostStartup.SignStart");
                                }
                                catch (Exception orderEx)
                                {
                                    LogUtility.Log($"[FROST] WARNING: Failed to parse stored participant order: {orderEx.Message}. Will fall back to sorted order.", "FrostStartup.SignStart");
                                }
                            }

                            // The signers a start names are kept with its session: each is named once, and on a vault the
                            // chain watches each holds a share of its key.
                            if (FrostSigningAuthorization.SignerListRefusal(request.SignerAddresses, request.SmartContractUID, storedOrder) is { } signersRefused)
                            {
                                System.Security.Cryptography.CryptographicOperations.ZeroMemory(nonceSecret); // no session will hold it
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = signersRefused }));
                                return;
                            }

                            // Create signing session with FROST state
                            var signingSession = new SigningSession
                            {
                                SessionId = request.SessionId,
                                MessageHash = request.MessageHash,
                                SmartContractUID = request.SmartContractUID,
                                LeaderAddress = request.LeaderAddress,
                                LedByRequester = ledByRequester,
                                VaultUID = signedForVault,
                                LeaderStartTimestamp = request.Timestamp,
                                LeaderStartSignature = request.LeaderSignature,
                                LeaderRemoteIp = FrostSigningAuthorization.NormalizeRemoteIp(context.Connection.RemoteIpAddress),
                                StartContentSignature = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(request.SmartContractUID) != null ? request.ContentSignature : null,
                                StartMessage = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(request.SmartContractUID) != null ? FrostDkgLeaderAuth.SigningStartMessage(request) : null,
                                WithdrawalRequestHash = request.WithdrawalRequestHash,  // FIND-028
                                SignerAddresses = request.SignerAddresses,
                                HolderAddress = myAddr,
                                RequiredThreshold = request.RequiredThreshold,
                                StartTimestamp = TimeUtil.GetTime(),
                                MyKeyPackage = keyStore.KeyPackage,
                                NonceSecret = nonceSecret,
                                StoredParticipantOrder = storedOrder,
                                InputIndex = request.InputIndex,
                                TxInputOutpoints = request.TxInputOutpoints,
                                BtcTxId = request.BtcTxId
                            };

                            // Auto-store this validator's nonce commitment
                            signingSession.Round1Nonces.TryAdd(myAddr, nonceCommitment);

                            // Kept only if its room still has the place the check above saw: concurrent starts passed that
                            // check together and were all kept, past the room's bounds.
                            if (FrostSessionStorage.TryKeepSigningSession(signingSession, out var idTaken) is { } notKept)
                            {
                                // An id taken is someone else's session (the leader's own, a copy of its start sent again):
                                // nothing of it is touched. Recording a failure here under its id dropped the leader's open
                                // session from the tracker, and its Round 2 was refused (fifth review, round 17).
                                context.Response.StatusCode = idTaken ? StatusCodes.Status409Conflict : StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = false,
                                    Message = notKept
                                }));
                                return;
                            }

                            FrostSessionStorage.NoteSigningStart(request.SessionId);

                            // FIND-028: Record signing started for withdrawal dedup.
                            // Fund-loss audit item 7: check and record under one lock. The check at the top of this
                            // handler is a fast refusal; between it and here another start for the same input (a
                            // different sighash) could pass the same check, and both ceremonies then ran. The record
                            // is now the decision: the loser's session is dropped here and refused.
                            if (!string.IsNullOrEmpty(request.WithdrawalRequestHash))
                            {
                                var (beginBlocked, beginReason) = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker
                                    .TryBeginSigning(request.SmartContractUID, request.WithdrawalRequestHash, request.SessionId,
                                        request.InputIndex, request.MessageHash, request.AllInputSighashes, request.TxInputOutpoints, reclaimablePinsForStart,
                                        FrostSigningAuthorization.SigningScope(request.SmartContractUID, request.BtcTxId), request.LeaderAddress, request.BtcTxId);
                                if (beginBlocked)
                                {
                                    FrostSessionStorage.DropSigningSession(request.SessionId);
                                    LogUtility.Log($"[FROST Dedup] BLOCKED signing start (at record) for withdrawal {request.WithdrawalRequestHash} input {request.InputIndex}: {beginReason}",
                                        "FrostStartup.SignStart");
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                    {
                                        Success = false,
                                        Message = $"FIND-028: {beginReason}"
                                    }));
                                    return;
                                }
                            }

                            LogUtility.Log($"[FROST] Signing ceremony started with real nonce generation. Session: {request.SessionId}", "FrostStartup.SignStart.Started");

                            // Inputs of this transaction signed before (FrostKeptSignatures): those the leader holds are kept
                            // here once they sign their input of the transaction just authorized, and those held here are
                            // answered, so another leader or a restarted one does not sign them again.
                            VerifiedXCore.Bitcoin.Services.FrostKeptSignatures.TakeValid(expectedGroupKey, request.UnsignedTxHex, request.Prevouts, request.KeptSignatures);
                            var keptHere = VerifiedXCore.Bitcoin.Services.FrostKeptSignatures.Held(expectedGroupKey, request.UnsignedTxHex, request.Prevouts);

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Signing ceremony started with FROST nonce generated",
                                SessionId = request.SessionId,
                                MessageHash = request.MessageHash,
                                NonceGenerated = true,
                                KeptSignatures = keptHere
                            }, Formatting.Indented));
                        }
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = false,
                            Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}"
                        }));
                    }
                });

                /// <summary>
                /// FIND-015 Fix: GET /frost/sign/round1/{sessionId} - Get collected nonce commitments for coordinator polling
                /// This endpoint was missing, causing CollectSigningRound1Nonces to always fail
                /// </summary>
                endpoints.MapGet("/frost/sign/round1/{sessionId}", async context =>
                {
                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;
                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Session ID required" }));
                            return;
                        }

                        if (!FrostSessionStorage.SigningSessions.TryGetValue(sessionId, out var session))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Signing session not found" }));
                            return;
                        }

                        // TM-K2: a held session's round data only for its leader or a participant, signed; from the signed-start
                        // height a caller with neither is banned for good.
                        // A legacy vault's web-wallet withdrawal (its start not signed in full) holds no key on its coordinator
                        // to sign reads with: its coordinator reads from the exact endpoint that started the session, as its
                        // round messages come; anyone else signs as the leader or a signer, as for every other session.
                        var fromCoordinator = session.StartMessage == null
                            && FrostSigningAuthorization.SameLeaderEndpoint(session.LeaderRemoteIp, FrostSigningAuthorization.NormalizeRemoteIp(context.Connection.RemoteIpAddress));
                        if (!fromCoordinator && await ReadRefusedAsync(context, FrostReadAuth.SignRound1, sessionId, SigningReaders(session), session.LeaderRemoteIp, session)) return;

                        // All held, or to a signer pulling its Round 2 set (FrostRound2Delivery) this holder's own alone.
                        var ownNonceOnly = context.Request.Query.ContainsKey(FrostRound2Delivery.OwnOnlyQuery);
                        var heldAs = session.HolderAddress ?? Globals.ValidatorAddress;
                        var nonces = ownNonceOnly
                            ? session.Round1Nonces.Where(kvp => kvp.Key == heldAs).ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
                            : session.Round1Nonces.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                        var requiredCount = (int)Math.Ceiling(session.SignerAddresses.Count * (session.RequiredThreshold / 100.0));

                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new Dictionary<string, object>
                        {
                            ["Success"] = true,
                            ["Message"] = "Signing Round 1 nonces retrieved",
                            ["SessionId"] = sessionId,
                            ["Nonces"] = nonces,
                            ["NonceCount"] = nonces.Count,
                            ["RequiredCount"] = requiredCount,
                            ["ThresholdReached"] = nonces.Count >= requiredCount,
                            [FrostRound2Delivery.CapabilityField] = true,
                        }, Formatting.Indented));
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// FIND-015 Fix: POST /frost/sign/round2/{sessionId} - Receive broadcast of aggregated nonces for signature share generation
                /// This route with sessionId was missing, causing CollectSigningRound2Shares to always fail
                /// </summary>
                endpoints.MapPost("/frost/sign/round2/{sessionId}", async context =>
                {
                    // A node whose FROST library has not passed its check cannot take part (FrostLibraryGate).
                    if (!FrostLibraryGate.Ready)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostLibraryGate.Unavailable }));
                        return;
                    }

                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;
                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Session ID required" }));
                            return;
                        }

                        if (!FrostSessionStorage.SigningSessions.TryGetValue(sessionId, out var session))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Signing session not found" }));
                            return;
                        }

                        // Only the session leader (proven by replaying the start signature) may
                        // trigger share generation — this is the step that commits our key share.
                        // The body is read first: a watched vault's leader signs it (round 18).
                        // It is read only up to the longest set this session's signers can send.
                        string round2Body;
                        var round2Limit = session.MaxRound2BodyChars;
                        using (var round2Reader = new StreamReader(context.Request.Body))
                        {
                            var round2Text = new System.Text.StringBuilder();
                            var round2Chunk = new char[8192];
                            int round2Read;
                            while (round2Text.Length <= round2Limit && (round2Read = await round2Reader.ReadAsync(round2Chunk, 0, round2Chunk.Length)) > 0)
                                round2Text.Append(round2Chunk, 0, round2Read);
                            round2Body = round2Text.ToString();
                        }
                        if (round2Body.Length > round2Limit)
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Posted nonce set is larger than this session's signers can send" }));
                            return;
                        }
                        var round2Manifest = FrostRound2Delivery.IsManifest(context.Request.Headers);
                        if (!FrostSigningAuthorization.VerifyLeaderHeaders(context, session, out var r2AuthReason, round2Body, round2Manifest))
                        {
                            context.Response.StatusCode = r2AuthReason == FrostSignatureChecks.Busy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Leader auth failed: {r2AuthReason}" }));
                            return;
                        }

                        {
                            var body = round2Body; // read before the leader check (round 18)
                            
                            var myAddr = session.HolderAddress ?? Globals.ValidatorAddress ?? ""; // the holder the session was started as

                            // SINGLE-SHOT: a signature share is produced at most once per session. If we
                            // already produced one, return it (idempotent for coordinator retries) and
                            // NEVER run the signer again — re-signing with the same nonce leaks our key share.
                            if (session.Round2Shares.TryGetValue(myAddr, out var existingShare) && !string.IsNullOrEmpty(existingShare))
                            {
                                context.Response.StatusCode = StatusCodes.Status200OK;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                                {
                                    Success = true,
                                    Message = "Signature share already generated (idempotent)",
                                    SessionId = sessionId,
                                    ShareGenerated = true,
                                    SignatureShare = existingShare
                                }, Formatting.Indented));
                                return;
                            }

                            if (string.IsNullOrEmpty(session.MyKeyPackage))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Key package not found" }));
                                return;
                            }

                            // A cancellation of this withdrawal was mined after the ceremony started (sign/start
                            // checks it too): releasing a share now could produce a payable transaction for a
                            // withdrawal whose escrow validators - possibly this one - are voting to refund.
                            if (!string.IsNullOrEmpty(session.WithdrawalRequestHash)
                                && !session.WithdrawalRequestHash.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase)
                                && !VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.IsSweepReference(session.WithdrawalRequestHash)
                                && VerifiedXCore.Bitcoin.Models.VBTCWithdrawalCancellation.HasPendingCancellationOrUnreadable(
                                    session.WithdrawalRequestHash, TimeUtil.GetTime(), FrostSigningAuthorization.VaultOf(session.SmartContractUID ?? "")))
                            {
                                LogUtility.Log($"[FROST] Sign Round 2 REFUSED for session {sessionId}: a cancellation of withdrawal {session.WithdrawalRequestHash} is being voted on.", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "A cancellation of this withdrawal is being voted on; refusing to sign" }));
                                return;
                            }

                            // ... nor once it ended after the ceremony started: a cancellation approved (a session outlives
                            // the time a cancellation vote waits for its ceremony), its row closed, or the store being rebuilt.
                            if (!string.IsNullOrEmpty(session.WithdrawalRequestHash)
                                && !session.WithdrawalRequestHash.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase)
                                && !VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.IsSweepReference(session.WithdrawalRequestHash)
                                && FrostSigningAuthorization.WithdrawalNoLongerSignable(session.WithdrawalRequestHash, session.SmartContractUID ?? "") is { } ended)
                            {
                                LogUtility.Log($"[FROST] Sign Round 2 REFUSED for session {sessionId}: withdrawal {session.WithdrawalRequestHash}: {ended}", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = ended }));
                                return;
                            }
                            // ... nor a bridge exit that was completed or failed after the ceremony started (sign/start checks it).
                            if (!string.IsNullOrEmpty(session.WithdrawalRequestHash)
                                && session.WithdrawalRequestHash.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase)
                                && FrostSigningAuthorization.BridgeExitNoLongerSignable(session.WithdrawalRequestHash, session.SmartContractUID ?? "", session.BtcTxId) is { } exitEnded)
                            {
                                LogUtility.Log($"[FROST] Sign Round 2 REFUSED for session {sessionId}: bridge exit {session.WithdrawalRequestHash}: {exitEnded}", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = exitEnded }));
                                return;
                            }
                            // ... nor, on a vault the chain watches, once the payment or the transaction fixed for it is no
                            // longer in state: a rewind past the reorg bound took it away after the session opened.
                            if (!string.IsNullOrEmpty(session.WithdrawalRequestHash)
                                && FrostSigningAuthorization.WatchedPaymentNoLongerPinned(session.WithdrawalRequestHash, session.SmartContractUID ?? "", session.BtcTxId) is { } unpinned)
                            {
                                LogUtility.Log($"[FROST] Sign Round 2 REFUSED for session {sessionId}: {session.WithdrawalRequestHash}: {unpinned}", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = unpinned }));
                                return;
                            }
                            if (FrostSigningAuthorization.NotAtNetworkHeightToSign(session.SmartContractUID) is { } notReadyForShare)
                            {
                                LogUtility.Log($"[FROST] Sign Round 2 REFUSED for session {sessionId}: {notReadyForShare}", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = notReadyForShare }));
                                return;
                            }

                            if (session.NonceConsumed)
                            {
                                ErrorLogUtility.LogError($"FROST Sign Round 2 REFUSED for session {sessionId}: nonce already consumed (re-sign attempt).", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Nonce already consumed for this session; refusing to sign again" }));
                                return;
                            }

                            // FIND-026 Fix: Remap nonce commitments from VFX addresses to FROST Identifiers.
                            // The coordinator sends nonces keyed by VFX addresses, but the FROST native library
                            // expects nonce commitments keyed by FROST Identifiers (64-char hex scalars).
                            // Unlike DKG Round 2, signing Round 2 expects ALL participants' nonces (including self).
                            // A set wider than the session's signers, or an entry longer than a commitment, is refused before
                            // any entry is parsed (a wide entry parses into a large object graph). The nonce stays unconsumed.
                            Dictionary<string, string>? addressNonces;
                            if (round2Manifest)
                            {
                                // The set as the leader's hashes give it: carried, this holder's own, or pulled from each
                                // signer's own read (FrostRound2Delivery). Nothing is consumed until the set is whole.
                                var (manifest, manifestRefusal) = FrostRound2Delivery.Parse(body, session.SignerAddresses ?? new List<string>(), everyMember: false);
                                if (manifest == null)
                                {
                                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = manifestRefusal }));
                                    return;
                                }
                                var (assembled, need) = await FrostRound2Delivery.AssembleAsync(manifest,
                                    member => member == myAddr && session.Round1Nonces.TryGetValue(member, out var own) ? own : null,
                                    (member, cancel) => FrostRound2Delivery.PullSigningNonceAsync(member, sessionId, myAddr, cancel), context.RequestAborted,
                                    FrostRound2Delivery.SigningPullBudget, FrostRound2Delivery.SigningPerOriginWait);
                                if (need.Count > 0)
                                {
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new Dictionary<string, object>
                                    {
                                        ["Success"] = false,
                                        ["Message"] = "Some nonce commitments could not be got from their signers.",
                                        [FrostRound2Delivery.NeedField] = need,
                                    }));
                                    return;
                                }
                                addressNonces = assembled;
                            }
                            else addressNonces = JsonConvert.DeserializeObject<Dictionary<string, string>>(body);
                            if (session.PostedNoncesShapeRefusal(addressNonces) is { } shapeRefusal)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = shapeRefusal }));
                                return;
                            }
                            string remappedNoncesJson;

                            // The posted nonce set must contain OUR round-1 commitment exactly as we produced it.
                            if (!session.OwnCommitmentMatches(myAddr, addressNonces))
                            {
                                ErrorLogUtility.LogError($"FROST Sign Round 2 REFUSED for session {sessionId}: posted nonce set does not carry this validator's own commitment unchanged.", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Posted nonce set does not contain this validator's own commitment unchanged" }));
                                return;
                            }

                            // Use stored participant order from DKG if available, otherwise fall back to sorted order
                            var addressListForMapping = session.StoredParticipantOrder ?? session.SignerAddresses;
                            var signerAddrToId = BuildAddressToIdentifierMap(addressListForMapping);
                            var noncesBTreeMap = new Newtonsoft.Json.Linq.JObject();

                            // RFC 9591 section 5.2: the share is made over the set the leader sent or not at all. An entry
                            // that does not map, or a set smaller than the key's threshold, is refused with the nonce kept.
                            string? setRefusal = null;
                            foreach (var kvp in addressNonces!)
                            {
                                if (!signerAddrToId.TryGetValue(kvp.Key, out var frostId))
                                {
                                    setRefusal = $"Posted nonce set names {kvp.Key}, which has no identifier in this key's participant order";
                                    break;
                                }
                                noncesBTreeMap[frostId] = Newtonsoft.Json.Linq.JToken.Parse(kvp.Value);
                            }
                            var keyMinSigners = session.KeyMinSigners();
                            if (setRefusal == null && keyMinSigners <= 0)
                                setRefusal = "This validator's key package does not say how many signers its key needs";
                            if (setRefusal == null && noncesBTreeMap.Count < keyMinSigners)
                                setRefusal = $"Posted nonce set has {noncesBTreeMap.Count} commitments for a key that needs {keyMinSigners} signers";
                            if (setRefusal != null)
                            {
                                ErrorLogUtility.LogError($"FROST Sign Round 2 REFUSED for session {sessionId}: {setRefusal}", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = setRefusal }));
                                return;
                            }

                            remappedNoncesJson = noncesBTreeMap.ToString(Newtonsoft.Json.Formatting.None);
                            LogUtility.Log($"[FROST] Sign Round 2: Remapped {noncesBTreeMap.Count} nonces from VFX addresses to FROST Identifiers for session {sessionId}", "FrostStartup.SignRound2");

                            // Fund-loss audit item 7: the share is produced here, so the tracker's decision is re-checked
                            // here - this session must be the ceremony this validator accepted for the withdrawal input,
                            // signing the sighash it announced.
                            if (!string.IsNullOrEmpty(session.WithdrawalRequestHash)
                                && !session.WithdrawalRequestHash.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                var (holds, holdReason) = VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker
                                    .ConfirmSessionHoldsInput(session.SmartContractUID, session.WithdrawalRequestHash, session.InputIndex, sessionId, session.MessageHash,
                                        FrostSigningAuthorization.SigningScope(session.SmartContractUID, session.BtcTxId));
                                if (!holds)
                                {
                                    ErrorLogUtility.LogError($"FROST Sign Round 2 REFUSED for session {sessionId}: {holdReason}", "FrostStartup.SignRound2");
                                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = holdReason }));
                                    return;
                                }
                            }
                            // Consume the secret nonce atomically: it is wiped here and can never be used again,
                            // even if share generation below fails (fail closed; the coordinator starts a new session).
                            if (!session.TryConsumeNonceSecret(out var nonceSecretOnce) || nonceSecretOnce == null)
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Nonce already consumed for this session; refusing to sign again" }));
                                return;
                            }
                            // This session is a finished one from here on. What the finished sessions hold is held to its
                            // bound now too, not only when the next start arrives; the one whose share is being given stays.
                            FrostSessionStorage.DropFinishedForRoom(keep: sessionId);

                            var (signatureShare, sigShareError) = FrostNative.SignRound2Signature(
                                session.MyKeyPackage, nonceSecretOnce, remappedNoncesJson, session.MessageHash);

                            if (sigShareError != FrostNative.SUCCESS || string.IsNullOrEmpty(signatureShare))
                            {
                                ErrorLogUtility.LogError($"FROST Sign Round 2 signature share generation failed. Error: {sigShareError}", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Signature share generation failed (error: {sigShareError})" }));
                                return;
                            }

                            // FIND-028: Record signing completed for withdrawal dedup tracking.
                            // After generating a signature share, this validator has committed its key
                            // share to THIS transaction for this withdrawal input. Re-signing the same
                            // sighash stays allowed (idempotent); a different transaction is refused,
                            // and the tx's input outpoints are pinned contract-wide so a different
                            // withdrawal can only sign a CONFLICTING tx until this one is observed
                            // on-chain.
                            // The share leaves only with its durable record written: without it nothing here would refuse a
                            // second transaction for the payment after a restart, the in-memory expiry or a rollback.
                            if (!string.IsNullOrEmpty(session.WithdrawalRequestHash)
                                && !VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker
                                    .RecordSigningCompleted(session.SmartContractUID, session.WithdrawalRequestHash, sessionId,
                                        session.InputIndex, session.MessageHash, session.TxInputOutpoints, session.BtcTxId,
                                        FrostSigningAuthorization.SigningScope(session.SmartContractUID, session.BtcTxId)))
                            {
                                ErrorLogUtility.LogError($"FROST Sign Round 2 REFUSED for session {sessionId}: the signing record could not be written; no share is given.", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This validator could not record the signing; no share is given" }));
                                return;
                            }
                            // A restore that began since the checks above has marked the records of what it takes away, and may have read them before
                            // this one was written: this transaction would be one signed on a chain that was left, and nothing would say so.
                            if (!string.IsNullOrEmpty(session.WithdrawalRequestHash)
                                && FrostSigningAuthorization.RewoundWhileSigning(session.WithdrawalRequestHash, session.SmartContractUID ?? "", session.BtcTxId) is { } rewound)
                            {
                                LogUtility.Log($"[FROST] Sign Round 2 REFUSED for session {sessionId}: {session.WithdrawalRequestHash}: {rewound}", "FrostStartup.SignRound2");
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = rewound }));
                                return;
                            }

                            // Store this validator's signature share
                            session.Round2Shares.TryAdd(myAddr, signatureShare);

                            LogUtility.Log($"[FROST] Signing Round 2 signature share generated via native library for session {sessionId}", "FrostStartup.SignRound2.Signed");

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Signature share generated via FROST native library",
                                SessionId = sessionId,
                                ShareGenerated = true,
                                SignatureShare = signatureShare
                            }, Formatting.Indented));
                        }
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// FIND-015 Fix: GET /frost/sign/share/{sessionId} - Get collected signature shares for coordinator polling
                /// This endpoint was missing, causing CollectSigningRound2Shares to always fail
                /// </summary>
                endpoints.MapGet("/frost/sign/share/{sessionId}", async context =>
                {
                    try
                    {
                        var sessionId = context.Request.RouteValues["sessionId"] as string;
                        if (string.IsNullOrEmpty(sessionId))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Session ID required" }));
                            return;
                        }

                        if (!FrostSessionStorage.SigningSessions.TryGetValue(sessionId, out var session))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Signing session not found" }));
                            return;
                        }

                        if (!FrostSigningAuthorization.VerifyLeaderHeaders(context, session, out var shareAuthReason))
                        {
                            context.Response.StatusCode = shareAuthReason == FrostSignatureChecks.Busy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Leader auth failed: {shareAuthReason}" }));
                            return;
                        }

                        var shares = session.Round2Shares.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                        var requiredCount = (int)Math.Ceiling(session.SignerAddresses.Count * (session.RequiredThreshold / 100.0));

                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                        {
                            Success = true,
                            Message = "Signature shares retrieved",
                            SessionId = sessionId,
                            Shares = shares,
                            ShareCount = shares.Count,
                            RequiredCount = requiredCount,
                            ThresholdReached = shares.Count >= requiredCount
                        }, Formatting.Indented));
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// POST /frost/sign/abort — coordinator notifies validators that a signing ceremony
                /// died (insufficient nonces/shares, aggregation failure, exception). Before this
                /// endpoint existed, a failed ceremony left validator-side sessions and tracker state
                /// dangling until TTLs expired, which is what made failures unretryable in practice.
                ///
                /// Auth: a REPLAY of the session's original start signature — the leader signs
                /// "{sessionId}.{leaderAddress}.{timestamp}" at start time, and the web-wallet flow
                /// cannot mint fresh signatures, so replaying the start auth is the only universally
                /// available proof. Session ids are single-use GUIDs, so a replayed abort can only
                /// target the session it started.
                ///
                /// Effect: the session is dropped. If this validator has NOT generated its Round 2
                /// share, the tracker input is marked Failed (60s cooldown, then retryable). If a
                /// share WAS generated, the tracker stays Signed — the idempotent same-sighash rule
                /// still allows the retry.
                /// </summary>
                endpoints.MapPost("/frost/sign/abort", async context =>
                {
                    try
                    {
                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var request = JsonConvert.DeserializeObject<FrostSigningAbortRequest>(body);

                            if (request == null || string.IsNullOrEmpty(request.SessionId) ||
                                string.IsNullOrEmpty(request.LeaderAddress) || string.IsNullOrEmpty(request.LeaderSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "SessionId, LeaderAddress and LeaderSignature required" }));
                                return;
                            }

                            if (!FrostSessionStorage.SigningSessions.TryGetValue(request.SessionId, out var session))
                            {
                                // Nothing to abort — treat as success so the coordinator's fire-and-forget stays simple.
                                context.Response.StatusCode = StatusCodes.Status200OK;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = true, Message = "No such session" }));
                                return;
                            }

                            if (!string.Equals(session.LeaderAddress, request.LeaderAddress, StringComparison.OrdinalIgnoreCase))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Abort must come from the session leader" }));
                                return;
                            }

                            // The start signature is known to every signer; only the endpoint that started
                            // the session may abort it (a peer signer could otherwise kill every ceremony). A watched
                            // vault's session is aborted by its leader's own signature instead, from any address (round 18).
                            // Both are judged before any signature is checked, and a signature is checked only while its
                            // source has room (FrostSignatureChecks): the start signature, which an abort may carry, is
                            // matched as the session holds it, checked when the session was opened.
                            var watchedAbort = !string.IsNullOrEmpty(session.StartContentSignature);
                            if (watchedAbort && string.IsNullOrEmpty(request.ContentSignature))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This session is aborted by its leader's signature" }));
                                return;
                            }
                            if (!watchedAbort && !FrostSigningAuthorization.SameLeaderEndpoint(session.LeaderRemoteIp, FrostSigningAuthorization.NormalizeRemoteIp(context.Connection.RemoteIpAddress)))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Abort must come from the endpoint that started the session" }));
                                return;
                            }
                            var abortSource = FrostSignatureChecks.OfHeldSession(context, session.LeaderRemoteIp, session);
                            var abortMessage = $"{request.SessionId}.{request.LeaderAddress}.{request.Timestamp}";
                            var startSignatureCarried = string.Equals(request.LeaderSignature, session.LeaderStartSignature, StringComparison.Ordinal)
                                && string.Equals(abortMessage, $"{session.SessionId}.{session.LeaderAddress}.{session.LeaderStartTimestamp}", StringComparison.Ordinal);
                            if ((!startSignatureCarried && !FrostSigningAuthorization.Checked(abortSource, request.LeaderAddress, abortMessage, request.LeaderSignature, out var abortRefusal, "Invalid abort signature", session))
                                || (watchedAbort && !FrostSigningAuthorization.Checked(abortSource, session.LeaderAddress, FrostDkgLeaderAuth.SigningAbortMessage(request.SessionId), request.ContentSignature!, out abortRefusal, "This session is aborted by its leader's signature", session)))
                            {
                                context.Response.StatusCode = abortRefusal == FrostSignatureChecks.Busy ? StatusCodes.Status429TooManyRequests : StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = abortRefusal }));
                                return;
                            }

                            var myAddr = session.HolderAddress ?? Globals.ValidatorAddress ?? ""; // the holder the session was started as
                            var shareGenerated = session.Round2Shares.ContainsKey(myAddr);

                            FrostSessionStorage.DropSigningSession(request.SessionId);

                            if (!shareGenerated && !string.IsNullOrEmpty(session.WithdrawalRequestHash))
                            {
                                VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker
                                    .RecordSigningFailed(session.SmartContractUID, session.WithdrawalRequestHash, request.SessionId, session.InputIndex,
                                        FrostSigningAuthorization.SigningScope(session.SmartContractUID, session.BtcTxId));
                            }

                            LogUtility.Log($"[FROST] Signing session {request.SessionId} aborted by leader {request.LeaderAddress}. ShareGenerated: {shareGenerated}",
                                "FrostStartup.SignAbort");

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                Message = "Session aborted",
                                ShareGenerated = shareGenerated
                            }));
                        }
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                #endregion

                #region Key Backup Endpoints

                /// <summary>
                /// POST /frost/backup/store — Store a peer's encrypted FROST key backup.
                /// Called by the validator that just completed DKG (broadcasts to all peers).
                /// </summary>
                endpoints.MapPost("/frost/backup/store", async context =>
                {
                    try
                    {
                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var request = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(body);

                            if (request == null)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid request body" }));
                                return;
                            }

                            var ownerAddress = VerifiedXCore.Utilities.BoundedJson.TextOf(request["OwnerAddress"], FrostPeerKeyBackup.MaxIdChars);
                            var smartContractUID = VerifiedXCore.Utilities.BoundedJson.TextOf(request["SmartContractUID"], FrostPeerKeyBackup.MaxIdChars);
                            var encryptedBlob = VerifiedXCore.Utilities.BoundedJson.TextOf(request["EncryptedBlob"], FrostPeerKeyBackup.MaxBlobChars);
                            var plaintextHash = VerifiedXCore.Utilities.BoundedJson.TextOf(request["PlaintextHash"], FrostPeerKeyBackup.PlaintextHashChars);
                            var version = request["Version"]?.ToObject<int>() ?? 1;
                            var timestamp = request["Timestamp"]?.ToObject<long>() ?? 0;
                            var signature = VerifiedXCore.Utilities.BoundedJson.TextOf(request["Signature"], FrostRequestBodyLimits.SignatureBytes);
                            // A field sent as a list is read no further than the field may be long, and then refused as too long.
                            var groupPublicKey = VerifiedXCore.Utilities.BoundedJson.TextOf(request["GroupPublicKey"], FrostPeerKeyBackup.MaxGroupKeyChars);
                            // The leader of the share's ceremony, when the owner's node names it: an address, signed with the rest.
                            var namedLeader = VerifiedXCore.Utilities.BoundedJson.TextOf(request["CeremonyLeader"], FrostPeerKeyBackup.MaxIdChars);

                            // Validate required fields
                            if (string.IsNullOrEmpty(ownerAddress) || string.IsNullOrEmpty(smartContractUID) ||
                                string.IsNullOrEmpty(encryptedBlob) || string.IsNullOrEmpty(signature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Missing required fields" }));
                                return;
                            }

                            // Each field is held to what the owner's node writes, before anything is looked up: what is
                            // stored, logged and later sent back is then no longer than a backup of the largest key, whoever sent it.
                            if ((FrostPeerKeyBackup.FieldRefusal(ownerAddress, smartContractUID, encryptedBlob, plaintextHash, groupPublicKey)
                                ?? FrostPeerKeyBackup.LeaderRefusal(namedLeader)) is { } fieldRefusal)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = fieldRefusal }));
                                return;
                            }

                            // Verify timestamp is within ±5 minutes (replay protection)
                            var now = TimeUtil.GetTime();
                            if (Math.Abs(now - timestamp) > 300)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Timestamp outside ±5 minute window" }));
                                return;
                            }

                            // Verify owner is a registered active validator, or such a seat (UnlistedSeats), or holds a share of a recorded key that still
                            // holds coins (a holder that has stopped validating must still keep its share backed up).
                            var ownerValidator = UnlistedSeats.Find(ownerAddress);
                            if ((ownerValidator == null || !ownerValidator.IsActive) && !FrostHolderIdentity.HoldsLiveKey(ownerAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Owner is not a registered active validator" }));
                                return;
                            }

                            // Verify signature: message = "{OwnerAddress}.{SmartContractUID}.{Timestamp}"
                            // Signature must cover the blob (see FrostKeyBackupService.BuildStoreSignMessage).
                            // Checked before the contract is read below: reading a contract's snapshot runs its body.
                            var signMessage = VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.BuildStoreSignMessage(
                                ownerAddress, smartContractUID, timestamp, version, groupPublicKey, plaintextHash, encryptedBlob, namedLeader);
                            // Counted with the sender's own source (FrostSignatureChecks.OfStartOrBackup).
                            var sigValid = FrostSignatureChecks.CheckedOnce(FrostSignatureChecks.OfStartOrBackup(context), ownerAddress, signMessage, signature, timestamp, 300, out var storeBusy);
                            if (storeBusy)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostSignatureChecks.Busy }));
                                return;
                            }
                            if (!sigValid)
                            {
                                ErrorLogUtility.LogError($"Invalid signature for backup store from {ownerAddress}", "FrostStartup.BackupStore");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid signature" }));
                                return;
                            }

                            // A signed request is taken once: sent again, by its owner or by anyone it passed, it is refused
                            // before the contract's snapshot is read (that runs the contract).
                            if (!FrostPeerKeyBackup.NoteStoreRequest(signMessage, timestamp, now))
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This store request was already received." }));
                                return;
                            }

                            // An owner's requests go on to the contract a bounded number of times a minute, counted once
                            // the request is known to be the owner's own and new: nobody else can use up its count.
                            if (!FrostPeerKeyBackup.TakeStoreRequest(ownerAddress, now))
                            {
                                // Not taken: the same request sent again once the owner has room is judged anew.
                                FrostPeerKeyBackup.ForgetStoreRequest(signMessage);
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Too many store requests from this owner; send it again later." }));
                                return;
                            }

                            // S3C §8: residency — this node stores a backup ONLY for a contract whose
                            // DKG snapshot it belongs to. Enforces "S3C key material lives only on S3C
                            // infra" regardless of who broadcasts. Legacy no-snapshot contracts: accept.
                            var storeSnapshot = Services.VBTCService.ResolveContractSnapshot(smartContractUID);
                            if (storeSnapshot.Count > 0 && !storeSnapshot.Contains(FrostHolderIdentity.Current))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This node is not in the contract's DKG snapshot; refusing to store backup." }));
                                return;
                            }
                            // And only for an owner that holds a share of that contract's key (#274, C-162).
                            if (storeSnapshot.Count > 0 && !storeSnapshot.Contains(ownerAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "The owner is not in the contract's DKG snapshot; refusing to store backup." }));
                                return;
                            }

                            // Store the backup
                            var backup = new FrostPeerKeyBackup
                            {
                                OwnerAddress = ownerAddress,
                                SmartContractUID = smartContractUID,
                                EncryptedBlob = encryptedBlob,
                                PlaintextHash = plaintextHash ?? "",
                                Version = version,
                                GroupPublicKey = groupPublicKey ?? "",
                                StoredTimestamp = now,
                                // An id that names no contract on chain (nor a later key of a watched vault): counted per owner (#274, C-162).
                                Unbound = string.IsNullOrEmpty(FrostDkgGuard.ResolveOnChainGroupPublicKey(smartContractUID)),
                                // The ceremony this node finished itself, then the leader the owner named, then a session this node holds unfinished.
                                CeremonyLeader = FrostSessionStorage.CeremonyLeaderOf(smartContractUID, ownerAddress, groupPublicKey, finishedOnly: true)
                                    ?? (string.IsNullOrEmpty(namedLeader) ? null : namedLeader)
                                    ?? FrostSessionStorage.CeremonyLeaderOf(smartContractUID, ownerAddress, groupPublicKey) ?? "",
                            };

                            if (!FrostPeerKeyBackup.SaveBackup(backup))
                            {
                                context.Response.StatusCode = StatusCodes.Status409Conflict;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Refusing to overwrite an existing backup for a different group key" }));
                                return;
                            }
                            if (backup.Unbound)
                            {
                                // Each id is read from chain once at a tip: the owner's other backups are looked up again on every store.
                                FrostPeerKeyBackup.TrimUnbound(ownerAddress, uid => !string.IsNullOrEmpty(FrostDkgGuard.ResolveOnChainGroupPublicKeyAtTip(uid)));
                                // The owner already has as many recent backups awaiting a contract as are kept: this one was not.
                                if (!FrostPeerKeyBackup.HasBackup(ownerAddress, smartContractUID))
                                {
                                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Too many recent backups of this owner await a contract; not stored. Send it again later, or once its contract is on chain." }));
                                    return;
                                }
                            }

                            // Compute hash of stored blob for verification by sender
                            var storedHash = Convert.ToHexString(
                                SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(encryptedBlob))).ToLower();

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            await context.Response.WriteAsync(JsonConvert.SerializeObject(new
                            {
                                Success = true,
                                StoredHash = storedHash
                            }));
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Backup store error: {ex.Message}", "FrostStartup.BackupStore");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// POST /frost/backup/recover — Return stored encrypted backups to an authenticated requester.
                /// Called by a wiped validator requesting its own backups.
                /// </summary>
                endpoints.MapPost("/frost/backup/recover", async context =>
                {
                    try
                    {
                        using (var reader = new StreamReader(context.Request.Body))
                        {
                            var body = await reader.ReadToEndAsync();
                            var request = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(body);

                            if (request == null)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid request body" }));
                                return;
                            }

                            var requesterAddress = VerifiedXCore.Utilities.BoundedJson.TextOf(request["RequesterAddress"], FrostRequestBodyLimits.NameBytes);
                            var peerAddress = VerifiedXCore.Utilities.BoundedJson.TextOf(request["PeerAddress"], FrostRequestBodyLimits.NameBytes);
                            var timestamp = request["Timestamp"]?.ToObject<long>() ?? 0;
                            var signature = VerifiedXCore.Utilities.BoundedJson.TextOf(request["Signature"], FrostRequestBodyLimits.SignatureBytes);
                            // A request's own nonce, under its signature. A requester on a build before nonces sends none.
                            var nonce = VerifiedXCore.Utilities.BoundedJson.TextOf(request["Nonce"], FrostPeerKeyBackup.RecoveryNonceChars);

                            if (string.IsNullOrEmpty(requesterAddress) || string.IsNullOrEmpty(signature))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Missing required fields" }));
                                return;
                            }
                            // Held to the form a requester's node writes before it is used in anything.
                            if (!string.IsNullOrEmpty(nonce) && !FrostPeerKeyBackup.IsRecoveryNonce(nonce))
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "The nonce is not 32 lower-case hex characters" }));
                                return;
                            }

                            // Verify timestamp is within ±5 minutes
                            var now = TimeUtil.GetTime();
                            if (Math.Abs(now - timestamp) > 300)
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Timestamp outside ±5 minute window" }));
                                return;
                            }

                            // Verify requester is a registered active validator, or such a seat (UnlistedSeats), or a holder of a recorded key that still
                            // holds coins (it must be able to get its share back after it has stopped validating).
                            var requesterValidator = UnlistedSeats.Find(requesterAddress);
                            if ((requesterValidator == null || !requesterValidator.IsActive) && !FrostHolderIdentity.HoldsLiveKey(requesterAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Requester is not a registered active validator" }));
                                return;
                            }

                            // A request names the peer it is for, under a message of its own: one for another peer, or one
                            // that names none (signed by an earlier build for every peer alike), is not answered here.
                            if (string.IsNullOrEmpty(peerAddress) || !string.Equals(peerAddress, FrostHolderIdentity.Current, StringComparison.Ordinal))
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "This request is not for this validator" }));
                                return;
                            }
                            var signMessage = VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.BuildRecoverySignMessage(requesterAddress, peerAddress, timestamp, nonce);
                            // Counted with the sender's own source (FrostSignatureChecks.OfStartOrBackup).
                            var sigValid = FrostSignatureChecks.CheckedOnce(FrostSignatureChecks.OfStartOrBackup(context), requesterAddress, signMessage, signature, timestamp, 300, out var recoverBusy);
                            if (recoverBusy)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = FrostSignatureChecks.Busy }));
                                return;
                            }
                            if (!sigValid)
                            {
                                ErrorLogUtility.LogError($"Invalid signature for backup recovery from {requesterAddress}", "FrostStartup.BackupRecover");
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Invalid signature" }));
                                return;
                            }

                            // A request is answered once. Its signature has just been checked, so only the requester's own
                            // requests are remembered; the same one sent again is refused here, before it takes a place or
                            // counts as one of the requester's answers. A request is known by its nonce, which its signature
                            // covers; one without a nonce (a requester on an earlier build) by its timestamp, which is all
                            // that tells two of its requests to this peer apart.
                            {
                                var noted = FrostPeerKeyBackup.NoteRecoveryRequest(requesterAddress, string.IsNullOrEmpty(nonce) ? FrostPeerKeyBackup.NoNonceRequest(timestamp) : nonce, timestamp, now);
                                if (noted != FrostPeerKeyBackup.RecoveryRequestNote.New)
                                {
                                    var again = noted == FrostPeerKeyBackup.RecoveryRequestNote.SeenBefore;
                                    context.Response.StatusCode = again ? StatusCodes.Status409Conflict : StatusCodes.Status429TooManyRequests;
                                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = again ? "This recovery request was already received." : "Too many recovery requests from this validator; ask again later." }));
                                    return;
                                }
                            }

                            // Retrieve all stored backups for this owner
                            // Room for the answer is taken before anything is read for it. The answer is read and written a
                            // batch at a time, so it holds one batch however many backups the owner has. The room is the
                            // requesting validator's own, whose signature has just been checked: counted by the network a
                            // request came from, one validator asking from several networks held every validator's room.
                            // Only a requester that holds a locked validator bond has its first place beyond the room's total.
                            using var answerPlace = FrostPeerKeyBackup.AnswersInProgress.Hold(requesterAddress, FrostPeerKeyBackup.AnswerBatchBytes, null,
                                firstPlaceBeyondTotal: FrostConnectionLimits.HoldsLockedBondOrFalse(requesterAddress));
                            if (!answerPlace.Granted)
                            {
                                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Busy with other requests; ask again." }));
                                return;
                            }

                            // The place is held only while the answer is being read at a real pace, and never past the
                            // limit: a reader slower than that has its connection closed, and the place is given back.
                            if (context.Features.Get<Microsoft.AspNetCore.Server.Kestrel.Core.Features.IHttpMinResponseDataRateFeature>() is { } answerPace)
                                answerPace.MinDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(FrostPeerKeyBackup.MinAnswerBytesPerSecond, FrostPeerKeyBackup.AnswerStallGrace);
                            using var heldTooLong = new CancellationTokenSource(FrostPeerKeyBackup.AnswerHoldLimit);
                            using var closeAtLimit = heldTooLong.Token.Register(() => { try { context.Abort(); } catch { } });

                            // A requester starts a bounded number of answers in a window, counted once its signature is
                            // checked and its place taken: an answer that is not started uses none of its count.
                            if (!FrostPeerKeyBackup.TakeRecoveryAnswer(requesterAddress, now))
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = "Too many recovery requests from this validator; ask again later." }));
                                return;
                            }

                            context.Response.StatusCode = StatusCodes.Status200OK;
                            context.Response.ContentType = "application/json";
                            int sent;
                            try { sent = await FrostPeerKeyBackup.WriteRecoveryAnswerAsync(context.Response.Body, requesterAddress, context.RequestAborted); }
                            catch (Exception ex) when (context.Response.HasStarted)
                            {
                                // Part of the answer is sent: it cannot be turned into an error, so the connection is closed.
                                ErrorLogUtility.LogError($"Backup recover answer to {requesterAddress} ended early: {ex.Message}", "FrostStartup.BackupRecover");
                                context.Abort();
                                return;
                            }
                            LogUtility.Log($"[FROST Backup] Recovery: returned {sent} backup(s) to {requesterAddress}", "FrostStartup.BackupRecover");
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Backup recover error: {ex.Message}", "FrostStartup.BackupRecover");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {VerifiedXCore.ApiErrorText.Generic(ex)}" }));
                    }
                });

                /// <summary>
                /// POST /frost/backup/check — answers every caller that it holds no backup. Owners on older builds ask here
                /// before their periodic re-broadcast and send the backup itself on this answer, so their copy is replaced
                /// as before; owners on this build never ask. The route takes no signature, so it says nothing about what
                /// this node keeps for whom.
                /// </summary>
                endpoints.MapPost("/frost/backup/check", async context =>
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(JsonConvert.SerializeObject(new { HasBackup = false, HashMatch = false }));
                });

                #endregion

                // Unified MPC: Delegation endpoints removed — wallet owners coordinate directly.
            });
        }

        #region DKG Finalization Helper

        /// <summary>
        /// Socket-level gate for the operator endpoints: true only when the request originates from
        /// this machine (loopback source address). Checked against the actual connection address —
        /// not headers — so it cannot be spoofed remotely.
        /// </summary>
        /// <summary>
        /// Durable evidence check for a new signing request. Same txid as the recorded one: allowed
        /// (idempotent multi-input / retry). Different txid: allowed only when the recorded tx is
        /// provably dead (one of its inputs spent by another transaction proven CONFIRMED against the
        /// attested headers); refused when it confirmed (already paid), while it can still confirm, or when
        /// the chain could not be consulted. "All inputs missing from listunspent" is not proof: a
        /// mempool spend can be evicted or replaced, after which the first tx can still confirm, and a
        /// second signed tx for the same withdrawal would then pay it twice.
        /// </summary>
        /// <summary>
        /// A key ceremony its leader did not sign in full (a web wallet's vault creation: the wallet signs only the start)
        /// takes its Round 2 set and share batches from the endpoint its start came from, as a signing session does. Those
        /// bodies were authenticated by nothing but the start's own signature, which every participant holds: one could fix
        /// another's Round 2 set, or send it a garbage batch that made it report and refuse the leader's real one.
        /// </summary>
        /// <summary>Who may read a key ceremony's round data: its leader, the coordinator its owner delegated to, and its participants.</summary>
        internal static IEnumerable<string?> DkgReaders(DKGSession session) =>
            new[] { session.LeaderAddress, session.ContentSigner }.Concat(session.ParticipantAddresses ?? new List<string>());

        /// <summary>Who may read a signing session's round data: its leader and its signers.</summary>
        internal static IEnumerable<string?> SigningReaders(SigningSession session) =>
            new[] { session.LeaderAddress }.Concat(session.SignerAddresses ?? new List<string>());

        /// <summary>
        /// Asks an answer carrying a key ceremony's data to be read at the pace a recovery answer is
        /// (<see cref="FrostPeerKeyBackup.MinAnswerBytesPerSecond"/>), or its connection is closed. The server's own minimum, a few
        /// hundred bytes a second, gives an answer of a few megabytes written at once hours, and a caller that does not read it
        /// held a place and the answer's memory for all of them. Validators read it in seconds.
        /// </summary>
        internal static void PaceCeremonyAnswer(HttpContext context)
        {
            if (context.Features.Get<Microsoft.AspNetCore.Server.Kestrel.Core.Features.IHttpMinResponseDataRateFeature>() is { } answerPace)
                answerPace.MinDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(FrostPeerKeyBackup.MinAnswerBytesPerSecond, FrostPeerKeyBackup.AnswerStallGrace);
        }

        /// <summary>
        /// The longest an answer of <paramref name="bytes"/> carrying a key ceremony's data is held, however it is read: twice what
        /// the pace asked of it gives (<see cref="PaceCeremonyAnswer"/>), and its grace. The server times a connection's writes
        /// together, so answers sent on the same connection before this one gave it their time too; this limit is its own.
        /// </summary>
        internal static TimeSpan CeremonyAnswerHoldLimit(long bytes) =>
            FrostPeerKeyBackup.AnswerStallGrace + TimeSpan.FromSeconds(2.0 * bytes / Math.Max(1, FrostPeerKeyBackup.MinAnswerBytesPerSecond));

        /// <summary>Writes an answer carrying a key ceremony's data, paced, and closes the connection if it is not read within its hold limit.</summary>
        internal static async Task WriteCeremonyAnswerAsync(HttpContext context, string answer)
        {
            PaceCeremonyAnswer(context);
            using var heldTooLong = new CancellationTokenSource(CeremonyAnswerHoldLimit(System.Text.Encoding.UTF8.GetByteCount(answer)));
            using var closeAtLimit = heldTooLong.Token.Register(() => { try { context.Abort(); } catch { } });
            await context.Response.WriteAsync(answer);
        }

        /// <summary>
        /// TM-K2: whether a read of a held session's round data is refused (and answered 403). From the signed-start height it
        /// must be signed by one of <paramref name="allowed"/> (FrostReadAuth); a caller with no such signature is banned for
        /// good, which leaves validator and caster addresses alone. Below the height every read is answered, as before.
        /// </summary>
        /// <summary>Whether a request carries a browser's fetch metadata (Sec-Fetch-*, Origin or Referer).</summary>
        internal static bool FromABrowser(IHeaderDictionary headers) =>
            headers.ContainsKey("Sec-Fetch-Site") || headers.ContainsKey("Sec-Fetch-Mode") || headers.ContainsKey("Sec-Fetch-Dest")
            || headers.ContainsKey("Origin") || headers.ContainsKey("Referer");

        internal static async Task<bool> ReadRefusedAsync(HttpContext context, string op, string sessionId, IEnumerable<string?> allowed, string? startEndpoint = null, object? session = null)
        {
            if (!FrostDkgLeaderAuth.StartSignedActive((Globals.LastBlock?.Height ?? 0) + 1)) return false;
            // A read is checked only while its source has room (FrostSignatureChecks), whatever headers it carries: the ban
            // below applies to the node's other ports, not this one.
            var source = FrostSignatureChecks.OfHeldSession(context, startEndpoint, session);
            // With the held session, each caller's checks for it are counted in the session's own count too, those that verify included.
            if (FrostReadAuth.Refusal(context.Request.Headers, op, sessionId, allowed, TimeUtil.GetTime(), source, session) is not { } refusal) return false;
            if (refusal == FrostSignatureChecks.Busy)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"Not read: {refusal}." }));
                return true;
            }
            var ip = VerifiedXCore.Utilities.RemoteIp.Text(context.Connection.RemoteIpAddress);
            // A browser made to fetch the route by a page it visited (an image, a link) did not choose to: it is refused, not
            // banned. A node's own calls carry none of a browser's fetch headers. Nor is an allowed caller's signed read banned
            // for its time alone: that is a wrong clock (a web wallet's node reading for its ceremony), not a forged read.
            if (!string.IsNullOrEmpty(ip) && !FromABrowser(context.Request.Headers) && refusal != FrostReadAuth.TimeTooFar)
                BanService.PermaBanPeer(ip, $"FROST {op} read of held session {sessionId}: {refusal}", "FrostStartup.ReadRefusedAsync");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = $"This session's round data is read only by its leader or a participant, signed: {refusal}." }));
            return true;
        }

        /// From Globals.CeremonyStartSignedHeight every start is signed in full (TM-K1): no session takes its content by endpoint.
        internal static bool FromStartEndpoint(DKGSession session, HttpContext context) =>
            session.LeaderSigned
            || (!FrostDkgLeaderAuth.StartSignedActive((Globals.LastBlock?.Height ?? 0) + 1)
                && FrostSigningAuthorization.SameLeaderEndpoint(session.StartRemoteIp, FrostSigningAuthorization.NormalizeRemoteIp(context.Connection.RemoteIpAddress)));

        /// <summary>
        /// Why this validator gives no share from <paramref name="share"/> for a payment on <paramref name="scUID"/>, or
        /// null. On a vault the chain does not watch, this validator's records are all that stop a second transaction; a
        /// share restored from peers (<see cref="FrostValidatorKeyStore.RestoredFromPeersAt"/>) came without them, so it
        /// signs no payment opened before the restore, or one whose opening is not known, until it holds a record of its
        /// own for the payment. Judged on the share the signing uses, however it was found.
        /// </summary>
        internal static string? RestoredShareRefusal(FrostValidatorKeyStore? share, string scUID, string paymentReference)
        {
            if (share == null || share.RestoredFromPeersAt <= 0) return null;
            if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID) != null) return null; // its transactions are fixed in state
            if (VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.ForPayment(scUID, paymentReference, throwIfUnreadable: true).Any(e => !string.IsNullOrEmpty(e.BtcTxId)))
                return null; // it has signed for this payment since, and its records say what
            var opened = PaymentOpenedAt(scUID, paymentReference);
            if (opened.HasValue && opened.Value >= share.RestoredFromPeersAt) return null;
            return "This validator's share for this vault was restored from peers after the payment was opened, and its records of what it signed did not come with it: it gives no share for this payment.";
        }

        /// <summary>When the block that opened a payment (a withdrawal request, or a bridge exit) was made, or null when not known.</summary>
        private static long? PaymentOpenedAt(string scUID, string paymentReference)
        {
            long height = 0;
            if (paymentReference.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase))
                height = FrostSigningAuthorization.ResolveBtcExitForContract(paymentReference, scUID).Exit?.ExitVfxHeight ?? 0;
            else
                height = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetByTransactionHash(paymentReference, scUID)?.RequestBlockHeight ?? 0;
            if (height <= 0) return null;
            return VerifiedXCore.Data.BlockchainData.StoredBlockTimeAt(height);
        }

        internal static async Task<(bool Ok, string Reason)> CheckPriorSignedTransactionAsync(string scUID, string withdrawalRequestHash, string? requestedTxId, IEnumerable<string>? requestedOutpoints = null)
        {
            try
            {
                // Every record for this payment, under whatever spelling of its reference it was signed under (several
                // can share one stored reference). A new transaction is signed only once every other one can never confirm.
                var allRecords = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.ForPayment(scUID, withdrawalRequestHash, throwIfUnreadable: true);
                // A bridge exit's reference keeps a prefix of its burn, and burns can share one: a record of a transaction
                // state holds for another of those exits is that exit's, and is not judged against this payment. A record
                // from before exact spellings stays until its operator releases it: it may be the only trace of a second
                // transaction, signed under another spelling and recorded over, and that one may be this payment's.
                var exactSince = VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.ExactSpellingSince();
                if (withdrawalRequestHash.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase)
                    && FrostSigningAuthorization.TxidsOfOtherExits(withdrawalRequestHash, scUID, requestedTxId) is { Count: > 0 } ofOtherExits)
                    allRecords = allRecords.Where(e => string.IsNullOrEmpty(e.BtcTxId) || e.NeedsOperatorRelease(exactSince) || !ofOtherExits.Contains(e.BtcTxId.Trim())).ToList();
                // A record from before exact spellings, not released, may be the only trace of two transactions (one signed
                // under another spelling was recorded over): no share is given for this payment at all, not even for the
                // transaction it names (its missing inputs would complete it while the other can still pay). Asked before a
                // watched vault's records are narrowed to the ones state does not explain, which passed over such a record
                // when it named no transaction, the requested one, one state fixes, or one spending a requested coin.
                if (allRecords.FirstOrDefault(e => e.NeedsOperatorRelease(exactSince)) is { } unreleased)
                    return (false, $"This validator signed {(string.IsNullOrEmpty(unreleased.BtcTxId) ? "a transaction" : $"transaction {unreleased.BtcTxId}")} for this withdrawal before exact spellings; a transaction signed then under another spelling may have been recorded over it. " +
                        "An operator confirms none can pay and releases it (POST /frost/evidence/release/{scUID}?withdrawal=...&confirm=true on this node).");
                var records = allRecords.Where(e => !string.IsNullOrEmpty(e.BtcTxId)).ToList();
                bool IsRequested(VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence e) =>
                    string.Equals(e.BtcTxId, (requestedTxId ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

                // A vault the chain watches: which transactions may be signed for a withdrawal is fixed in state
                // (FrostSigningAuthorization has just checked this one against it). Those that spend a common coin cannot both
                // confirm; a replacement at a higher fee is one of them and must be signable. Nor can one confirm that state knows to have
                // lost a coin. But one on other coins may: a payment signed for an equal withdrawal settled this one, and Bitcoin
                // then dropped both. One this validator signed that state does not hold for the payment was
                // signed on a chain this node has left: a rewind took the request with its fixed transaction, and the
                // request was mined again and fixed on what coins were free then. Unless the two spend a common coin, both
                // could confirm, so that one is judged as on a vault the chain does not watch: no second transaction while
                // the first can still pay. Nor is one judged, from the height at which every signer runs this rule, that the chain took for
                // an equal payment of the vault: what was signed for that one may pay this one instead, and then its signers, whatever they
                // signed for this one, sign nothing for it.
                if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID) != null)
                {
                    if (SignedRequestCarry.OwedAnothersPayment(scUID, requestedTxId) is { } owedAlready)
                        return (false, $"Transaction {owedAlready}, which this validator signed for an equal payment of this vault that another transaction settled, can still confirm or has, and pays this one then; refusing to sign another");
                    var fixedInState = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.TxidsFixedFor(scUID, withdrawalRequestHash, requestedTxId)
                        .Where(VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.CanNeverConfirm).ToList();
                    var requestedCoins = (requestedOutpoints ?? Enumerable.Empty<string>()).Select(o => (o ?? "").Trim().ToLowerInvariant()).Where(o => o.Length > 0).ToHashSet(StringComparer.Ordinal);
                    records = records.Where(e => !IsRequested(e)
                        && !fixedInState.Contains(e.BtcTxId, StringComparer.OrdinalIgnoreCase)
                        && !e.Outpoints.Any(requestedCoins.Contains)
                        && !SignedRequestCarry.IsSpentOnAnother(scUID, e.BtcTxId, withdrawalRequestHash)).ToList();
                    if (records.Count == 0)
                        return (true, "");
                    allRecords = records;
                }
                var dead = new List<(VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence Record, string Detail)>();
                foreach (var evidence in records.Where(e => !IsRequested(e)))
                {
                    var (ok, reason, detail) = await CheckPriorSignedRecordAsync(scUID, evidence);
                    if (!ok) return (false, reason);
                    dead.Add((evidence, detail));
                }

                // Conflicted away: retire each dead transaction's own record, and what this node holds in memory for it.
                var requestedIsHeld = records.Any(IsRequested);
                foreach (var (evidence, detail) in dead)
                {
                    VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.DeleteRecord(evidence.Id);
                    // What is held in memory for it is under the UID it was signed with, as its record is.
                    foreach (var uid in new[] { scUID, evidence.ScUID }.Where(u => !string.IsNullOrEmpty(u)).Distinct(StringComparer.Ordinal))
                        foreach (var spelling in new[] { withdrawalRequestHash, evidence.WithdrawalRequestHash }.Distinct(StringComparer.Ordinal))
                            VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ForgetDeadTransaction(uid, spelling, evidence.BtcTxId,
                                keepSigningRecord: requestedIsHeld, $"signed tx {evidence.BtcTxId} can never confirm ({detail})");
                    LogUtility.Log($"[FROST Dedup] Previously signed tx {evidence.BtcTxId} for {withdrawalRequestHash} was conflicted away on-chain; allowing a new transaction.", "FrostStartup.SignStart");
                }
                return (true, "");
            }
            catch (Exception ex)
            {
                return (false, $"Error checking previously signed transaction: {ApiErrorText.For(ex)}");
            }
        }

        /// <summary>
        /// The address the coins of a recorded transaction were held at: that of the key it was signed under, which for a
        /// record found under another key of the vault is not the key now asked with.
        /// </summary>
        internal static string? DepositAddressOfRecord(string scUID, VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence evidence) =>
            FrostSigningAuthorization.ResolveDepositAddressForContract(string.IsNullOrEmpty(evidence.ScUID) ? scUID : evidence.ScUID);

        /// <summary>
        /// One recorded signed transaction for the payment: refused while it can pay; Ok (with why) once proven dead. Dead
        /// means one of its inputs is spent by another transaction, proven confirmed against the attested, buried Bitcoin
        /// headers. What an Electrum server says of the transaction itself (confirmed, in a mempool, unknown) is not asked:
        /// one server's answer would decide either way. The transaction confirmed or still in a mempool leaves no other
        /// confirmed spender of its inputs, so it is refused as before.
        /// </summary>
        private static async Task<(bool Ok, string Reason, string DeadDetail)> CheckPriorSignedRecordAsync(string scUID, VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence evidence)
        {
            try
            {
                var depositAddress = DepositAddressOfRecord(scUID, evidence);
                if (string.IsNullOrEmpty(depositAddress))
                    return (false, "Contract deposit address could not be resolved to check the previously signed transaction", "");

                var (spendVerdict, spendDetail) = await VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.GetOutpointSpendVerdict(depositAddress, evidence.Outpoints, evidence.BtcTxId);
                if (spendVerdict == VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.OutpointSpendVerdict.Inconclusive)
                    return (false, $"Could not establish whether previously signed transaction {evidence.BtcTxId} can still confirm ({spendDetail}); refusing to sign another", "");
                if (spendVerdict != VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.OutpointSpendVerdict.SpentByConfirmed)
                    return (false, $"Previously signed transaction {evidence.BtcTxId} for this withdrawal has confirmed or can still confirm ({spendDetail}); refusing to sign a second one", "");

                // Conflicted away: a confirmed transaction spent one of its inputs, so it can never confirm.
                return (true, "", spendDetail);
            }
            catch (Exception ex)
            {
                return (false, $"Error checking previously signed transaction: {ApiErrorText.For(ex)}", "");
            }
        }

        /// <summary>
        /// FIND-024 Fix: Shared helper to finalize DKG when all required shares have been received.
        /// Calls FrostNative.DKGRound3Finalize, derives the Taproot address via NBitcoin,
        /// <summary>
        /// Checks on-chain whether a contract's pinned (signed-but-outstanding) withdrawal txs have
        /// been resolved, and releases each pin that is. Resolution means either:
        ///  - the pinned txid itself confirmed (its withdrawal should then complete normally) — and
        ///    every other pin sharing an input with it is released too (it can never confirm), or
        ///  - one of the pinned inputs is spent by a CONFIRMED transaction (the pinned tx can never
        ///    confirm). A mempool spend is not enough; see GetOutpointSpendVerdict.
        /// Uses the resilient Electrum lookups; on any inconclusive answer the pin is KEPT —
        /// releasing it early would reopen the double-payout window this pin exists to close.
        /// Returns true when no pin remains on the contract.
        /// </summary>
        internal static async Task<bool> TryReleaseContractPinIfObservedOnChain(string scUID,
            string? forWithdrawalRequestHash = null, IEnumerable<string>? onlyOverlapping = null)
        {
            // A blocked signing only needs the pins its tx overlaps checked (a busy contract can hold many).
            var pins = onlyOverlapping != null && forWithdrawalRequestHash != null
                ? VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetOverlappingPins(scUID, forWithdrawalRequestHash, onlyOverlapping)
                : VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetContractPins(scUID);
            foreach (var pin in pins)
            {
                try
                {
                    await TryReleaseOnePinAsync(scUID, pin);
                }
                catch (Exception ex)
                {
                    VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.NotePinReleaseCheck(scUID, pin.WithdrawalRequestHash, $"kept: check threw {ex.Message}");
                    LogUtility.Log($"[FROST Dedup] Pin release check failed for {scUID}/{pin.WithdrawalRequestHash} (keeping pin): {ex.Message}", "FrostStartup.TryReleaseContractPinIfObservedOnChain");
                }
            }
            return VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetContractPins(scUID).Count == 0;
        }

        private static async Task TryReleaseOnePinAsync(string scUID, VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ContractPinInfo pin)
        {
            string txCheckDetail;

            // 1) The pinned tx's own confirmation is not asked of Electrum: its hosts are not authenticated (certificates
            // are not checked), so a path to them could speak for any of them and free the pin, and its rivals', while the
            // pinned tx was unconfirmed. Step 2 releases it instead: the pinned tx is itself the confirmed spender of its
            // inputs, proven by Merkle branches to attested, buried headers, and so are its rivals. Before the validators
            // attest Bitcoin's headers step 2 proves nothing and the pin stays: under withdrawal concurrency a pin holds
            // only its own coins, which its confirmed tx has spent, so nothing else waits on it.
            txCheckDetail = string.IsNullOrEmpty(pin.BtcTxId)
                ? "txlookup=skipped (no BtcTxId on pin)"
                : "txlookup=not asked (released only on a proven confirmed spend)";

            // 2) One of the pinned inputs spent by a confirmed tx?
            string utxoCheckDetail;
            var depositAddress = FrostSigningAuthorization.ResolveDepositAddressForContract(scUID);
            if (!string.IsNullOrEmpty(depositAddress))
            {
                var (verdict, detail) = await VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.GetOutpointSpendVerdict(depositAddress, pin.Outpoints);
                if (verdict == VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.OutpointSpendVerdict.SpentByConfirmed)
                {
                    VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker
                        .ReleaseObservedPin(pin, $"a pinned input is spent by a confirmed tx ({detail}); the pinned tx can never confirm");
                    return;
                }
                utxoCheckDetail = $"spendcheck={verdict} ({detail})";
            }
            else
            {
                utxoCheckDetail = "spendcheck=skipped (deposit address unresolved)";
            }

            // Keep the pin — but never silently: stamp and log WHY, so a stuck pin is diagnosable
            // from /frost/status and the logs instead of invisible until the next blocked withdrawal.
            var outcome = $"kept: {txCheckDetail}; {utxoCheckDetail}";
            VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.NotePinReleaseCheck(scUID, pin.WithdrawalRequestHash, outcome);
            LogUtility.Log($"[FROST Dedup] Pin release check for {scUID} (tx {pin.BtcTxId}) — {outcome}", "FrostStartup.TryReleaseContractPinIfObservedOnChain");
        }

        /// <summary>
        /// How long after signing a withdrawal's transaction must go unseen before its coins may be reclaimed. An
        /// honest coordinator broadcasts and completes within a minute of signing; half an hour means the tx is
        /// being withheld (or its coordinator died before broadcasting).
        /// </summary>
        internal const long RECLAIM_GRACE_SECONDS = 1800;

        /// <summary>
        /// Chain-state part of the reclaim rule (pure). A pin may be reclaimed when its withdrawal has a consensus
        /// row that is still open and the grace period since signing has passed, or - at once - when the withdrawal
        /// was CANCELLED: its escrow was refunded, so its transaction must never pay, and the next withdrawal that
        /// spends those coins makes sure it cannot (a signer that was offline during the vote could not reject).
        /// A completed withdrawal's payout must stand (knocking out its tx after COMPLETE would leave it paid in
        /// vBTC terms but not in BTC); bridge exits have no row and are never reclaimed. FrostStartup adds the
        /// Bitcoin part: fewer than two Electrum hosts know the tx (in a mempool or a block).
        /// </summary>
        public static (bool Eligible, string Reason) IsPinReclaimEligible(VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest? row, long pinnedAt, long now)
        {
            if (row == null)
                return (false, "no consensus withdrawal row (bridge exit or unknown withdrawal)");
            if (row.Status == VerifiedXCore.Bitcoin.Models.VBTCWithdrawalStatus.Cancelled)
                return (true, "withdrawal cancelled and refunded; its transaction must not pay");
            if (row.IsCompleted || row.Status == VerifiedXCore.Bitcoin.Models.VBTCWithdrawalStatus.Completed)
                return (false, "withdrawal completed; its transaction must stand");
            var age = now - pinnedAt;
            if (age < RECLAIM_GRACE_SECONDS)
                return (false, $"signed {age}s ago (grace {RECLAIM_GRACE_SECONDS}s)");
            return (true, $"open withdrawal, signed {age}s ago");
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long At, bool Reclaimable, string Reason)> _reclaimCache = new();
        private const long RECLAIM_CACHE_SECONDS = 60;
        /// <summary>The reclaim checks under way, one a pin: a request that arrives meanwhile waits for that one's answer.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<(bool Reclaimable, string Reason)>>> _reclaimChecks = new();
        /// <summary>
        /// Asks the Electrum servers, one answer per host, whether Bitcoin knows a transaction, until
        /// <see cref="VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.ConfirmationAgreementRequired"/> hosts do. Replaceable for tests.
        /// </summary>
        internal static Func<string, Task<VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.TxSightings>> ReclaimTxLookup =
            txid => VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.GetTransactionConfirmationsCorroborated(txid, stopWhenKnown: true);

        /// <summary>
        /// Full reclaim rule for one pin. The answer is kept briefly, and while it is being worked out every other
        /// request for the same pin waits for it: the public /frost/pins endpoint calls this too, and each check may ask
        /// the Electrum servers.
        /// </summary>
        internal static async Task<(bool Reclaimable, string Reason)> IsPinReclaimableAsync(VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ContractPinInfo pin)
        {
            var cacheKey = $"{pin.ScUID}:{pin.WithdrawalRequestHash}:{pin.BtcTxId}";
            if (_reclaimCache.TryGetValue(cacheKey, out var cached) && TimeUtil.GetTime() - cached.At < RECLAIM_CACHE_SECONDS)
                return (cached.Reclaimable, cached.Reason);

            var check = _reclaimChecks.GetOrAdd(cacheKey, key => new Lazy<Task<(bool Reclaimable, string Reason)>>(async () =>
            {
                try
                {
                    // A check that ended between this request's look at the kept answers and its turn here left its answer.
                    if (_reclaimCache.TryGetValue(cacheKey, out var kept) && TimeUtil.GetTime() - kept.At < RECLAIM_CACHE_SECONDS)
                        return (kept.Reclaimable, kept.Reason);
                    return await CheckPinReclaimableAsync(pin, cacheKey);
                }
                finally { _reclaimChecks.TryRemove(cacheKey, out _); }
            }));
            return await check.Value;
        }

        private static async Task<(bool Reclaimable, string Reason)> CheckPinReclaimableAsync(VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.ContractPinInfo pin, string cacheKey)
        {
            var now = TimeUtil.GetTime();
            (bool, string) result;
            var row = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetByTransactionHash(pin.WithdrawalRequestHash, pin.ScUID);
            var (eligible, why) = IsPinReclaimEligible(row, pin.PinnedAt, now);
            if (!eligible)
                result = (false, why);
            else if (string.IsNullOrEmpty(pin.BtcTxId))
                result = (false, "pin has no txid to look up");
            else
            {
                // Kept while Bitcoin knows the transaction (in a block or a mempool), as two hosts must say: one server's
                // answer alone held the coins of a withheld transaction. Reclaiming early does not pay twice: the reclaim
                // spends at least one of the same coins, so at most one of the two confirms, and the reclaiming withdrawal
                // is completed only once its own transaction has.
                var seen = await ReclaimTxLookup(pin.BtcTxId);
                var required = VerifiedXCore.Bitcoin.Services.BitcoinTransactionService.ConfirmationAgreementRequired;
                result = seen.Known >= required
                    ? (false, $"tx {pin.BtcTxId} is {(seen.Confirmed >= required ? "confirmed" : "known")} to {seen.Known} Electrum hosts ({seen.Detail})")
                    : (true, $"{why}; tx {pin.BtcTxId} known to {seen.Known} Electrum host(s), fewer than {required} — withheld ({seen.Detail})");
            }

            _reclaimCache[cacheKey] = (now, result.Item1, result.Item2);
            // Past the mark, the old answers are swept at most once a cache period: while every answer held is still
            // fresh a sweep finds nothing, and running one on every answer would scan the whole cache each time.
            if (_reclaimCache.Count > ReclaimCacheSweepAt && now - Interlocked.Read(ref _lastReclaimSweep) >= RECLAIM_CACHE_SECONDS)
            {
                Interlocked.Exchange(ref _lastReclaimSweep, now);
                PruneReclaimCache(now);
            }
            return result;
        }

        /// <summary>Past this many answers the old ones are swept at once, not only by the cleanup loop.</summary>
        private const int ReclaimCacheSweepAt = 1_024;
        private static long _lastReclaimSweep;

        /// <summary>
        /// Drops the answers too old to be used (a read takes one only within <see cref="RECLAIM_CACHE_SECONDS"/>), so no
        /// decision changes. One answer was kept for every pin ever looked at, for as long as the node ran.
        /// </summary>
        internal static int PruneReclaimCache(long now)
        {
            var dropped = 0;
            foreach (var (key, entry) in _reclaimCache.ToArray())
                if (now - entry.At >= RECLAIM_CACHE_SECONDS && _reclaimCache.TryRemove(new KeyValuePair<string, (long, bool, string)>(key, entry))) dropped++;
            return dropped;
        }

        internal static int ReclaimCacheCount => _reclaimCache.Count;

        /// <summary>
        /// Other withdrawals' pins that the transaction being signed overlaps AND that may be reclaimed. The
        /// coordinator of a reclaiming withdrawal completes only after its tx confirms (VBTCService).
        /// </summary>
        internal static async Task<ISet<string>> ResolveReclaimablePinsAsync(string scUID, string withdrawalRequestHash, List<string>? txInputOutpoints)
        {
            var reclaimable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pin in VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetOverlappingPins(scUID, withdrawalRequestHash, txInputOutpoints))
            {
                var (ok, reason) = await IsPinReclaimableAsync(pin);
                LogUtility.Log($"[FROST Dedup] Reclaim check for {scUID}: pin of {pin.WithdrawalRequestHash} (tx {pin.BtcTxId}) requested by {withdrawalRequestHash} — {(ok ? "RECLAIMABLE" : "live")}: {reason}",
                    "FrostStartup.ResolveReclaimablePinsAsync");
                if (ok)
                    reclaimable.Add(pin.WithdrawalRequestHash);
            }
            return reclaimable;
        }

        /// <summary>
        /// Re-creates pins from durable evidence after a restart; the in-memory pins do not survive one and a signed
        /// transaction stays broadcastable. Payments already completed on chain are skipped (a withdrawal by its request
        /// row, a bridge exit by its exit record), and so are records whose pin the reconciler released on proof that
        /// their transaction can never confirm; the reconciler releases the rest once their transactions resolve. No pin
        /// is made for a vault the chain watches, as none is when its transaction is signed: its coins are held in
        /// consensus state. That includes every sweep, which is signed only for a watched vault. Exits and sweeps used to
        /// be made pins again at every restart, all of them ever signed, each checked against Electrum every five
        /// minutes.
        /// </summary>
        internal static int RestorePinsFromEvidence()
        {
            var restored = 0;
            foreach (var ev in VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.GetAll())
            {
                try
                {
                    if (ev.PinReleasedAt > 0)
                        continue;
                    if (VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.IsSweepReference(ev.WithdrawalRequestHash))
                        continue;
                    // Where the chain's record of the vault cannot be read, the pin is made: one too many holds nothing up.
                    bool watched;
                    try { watched = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(ev.ScUID) != null; }
                    catch { watched = false; }
                    if (watched)
                        continue;
                    if (ev.WithdrawalRequestHash.StartsWith(FrostSigningAuthorization.BtcExitPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (BridgeExitCompletedOnChain(ev.WithdrawalRequestHash, ev.ScUID))
                            continue;
                    }
                    else
                    {
                        var row = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetByTransactionHash(ev.WithdrawalRequestHash, ev.ScUID);
                        if (row != null && row.IsCompleted)
                            continue;
                    }
                    if (VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.RestorePin(ev.ScUID, ev.WithdrawalRequestHash, ev.BtcTxId, ev.Outpoints, ev.Timestamp))
                        restored++;
                }
                catch { }
            }
            if (restored > 0)
                LogUtility.Log($"[FROST Dedup] Restored {restored} outpoint pin(s) from signed evidence after startup", "FrostStartup.RestorePinsFromEvidence");
            return restored;
        }

        /// <summary>
        /// Whether every exit a bridge exit's signing reference can name on this vault is completed on chain: paid on
        /// Bitcoin and closed, not failed (a failed exit paid nothing, and a transaction signed for it may still pay).
        /// False when none is found or the records cannot be read: the pin is then made.
        /// </summary>
        internal static bool BridgeExitCompletedOnChain(string reference, string scUID)
        {
            try
            {
                var parts = reference.Substring(FrostSigningAuthorization.BtcExitPrefix.Length).Split('_');
                if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0])) return false;
                var vault = FrostSigningAuthorization.VaultOf(scUID);
                // Every exit of the burn part that names the vault, by its own contract or a part of its plan (the cap a
                // signing is held to is not asked: it reads the locks, which a completed exit may no longer hold).
                bool NamesVault(VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState e)
                {
                    if (string.Equals(e.SmartContractUID, vault, StringComparison.Ordinal)) return true;
                    return VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.AllocationsOf(e).Any(a => a != null && string.Equals(a.SmartContractUID, vault, StringComparison.Ordinal));
                }
                var exits = VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.FindByBurnHashPrefix(parts[0]).Where(NamesVault).ToList();
                return exits.Count > 0 && exits.All(e => e.IsComplete && !e.IsFailedRecord);
            }
            catch { return false; }
        }

        /// persists the key package, and marks the session as completed.
        /// Returns true if finalization succeeded.
        /// </summary>
        /// <summary>
        /// What POST /frost/dkg/shares answers for a share batch, and its status: called with the session's gate held, and
        /// written by the caller after the gate is given back, as <see cref="DkgResultAnswer"/> is.
        /// </summary>
        internal static (int Status, string Answer) ShareBatchAnswer(DKGSession session, string sessionId, string body, FrostSignatureChecks.Source? checks = null)
        {
            // A finished session takes no more shares, and one that reported takes none either: reports (which
            // a dealer answers with a share's sealing key) come only from a session that will never attest a
            // key (fourth review, round 10). Judged first: a finished session's Round 2 secret is gone.
            if (session.IsCompleted || session.Reported)
            {
                return (StatusCodes.Status409Conflict, JsonConvert.SerializeObject(new { Success = false, Message = FrostCeremonyPostAuth.Settled }));
            }
            // Shares are taken only once this validator has made its Round 2 (it then holds every dealer's
            // commitment, and each share is checked against its dealer's before it is kept): one sent earlier
            // was kept unchecked and the real one dropped (fourth review, round 4).
            if (string.IsNullOrEmpty(session.Round2Secret))
            {
                return (StatusCodes.Status409Conflict, JsonConvert.SerializeObject(new { Success = false, Message = "Shares are taken after this validator's Round 2." }));
            }
            var json = Newtonsoft.Json.Linq.JObject.Parse(body);

            // Verify the leader signature
            var leaderAddr = VerifiedXCore.Utilities.BoundedJson.TextOf(json["LeaderAddress"], FrostRequestBodyLimits.NameBytes);
            var timestamp = (long)(json["Timestamp"] ?? 0);
            var leaderSig = VerifiedXCore.Utilities.BoundedJson.TextOf(json["LeaderSignature"], FrostRequestBodyLimits.SignatureBytes);

            if (string.IsNullOrEmpty(leaderAddr) || leaderAddr != session.LeaderAddress)
            {
                return (StatusCodes.Status403Forbidden, JsonConvert.SerializeObject(new { Success = false, Message = "Only the session leader can distribute shares" }));
            }

            if (string.IsNullOrEmpty(leaderSig))
            {
                return (StatusCodes.Status400BadRequest, JsonConvert.SerializeObject(new { Success = false, Message = "Leader signature required" }));
            }

            var leaderMessage = $"{sessionId}.{leaderAddr}.{timestamp}";
            // With the request's source, checked within its counts (FrostSignatureChecks), as the batch's content signature is.
            var leaderSigRefusal = "Invalid leader signature";
            var sigValid = checks is { } source
                // A delegated ceremony's batch carries its owner's signature, sent by its coordinator: counted as the coordinator's.
                ? FrostSignatureChecks.Checked(source, leaderAddr, leaderMessage, leaderSig, out leaderSigRefusal, leaderSigRefusal, session,
                    countAs: !string.IsNullOrEmpty(session.ContentSigner) && session.ContentSigner != session.LeaderAddress ? session.ContentSigner : null)
                : SignatureService.VerifySignature(leaderAddr, leaderMessage, leaderSig);
            if (!sigValid)
            {
                if (leaderSigRefusal == FrostSignatureChecks.Busy)
                    return (StatusCodes.Status429TooManyRequests, JsonConvert.SerializeObject(new { Success = false, Message = leaderSigRefusal }));
                ErrorLogUtility.LogError($"FIND-024 Security: Invalid leader signature for share distribution. Leader: {leaderAddr}, Session: {sessionId}", "FrostStartup.DKGSharesBatch");
                return (StatusCodes.Status403Forbidden, JsonConvert.SerializeObject(new { Success = false, Message = leaderSigRefusal }));
            }

            // Parse the bundled shares: { "senderAddr": "generatedSharesJson", ... }
            var allSharesToken = json["AllGeneratedShares"] as Newtonsoft.Json.Linq.JObject;
            if (allSharesToken == null || !allSharesToken.HasValues)
            {
                return (StatusCodes.Status400BadRequest, JsonConvert.SerializeObject(new { Success = false, Message = "No shares data provided" }));
            }

            var myAddress = Globals.ValidatorAddress;
            var sharesExtracted = 0;

            // Compute this validator's FROST Identifier from the participant list ordering
            var sharesAddrToId = BuildAddressToIdentifierMap(session.ParticipantAddresses);
            string myFrostIdentifier = null;
            if (!string.IsNullOrEmpty(myAddress) && sharesAddrToId.TryGetValue(myAddress, out var myId))
            {
                myFrostIdentifier = myId;
            }

            // A batch made for another validator is refused, and so is one carrying no share for this one:
            // a participant replaying its own batch here had this validator report every dealer (to the
            // replayer) and refuse the leader's real batch, and it was dropped (fifth review, round 15).
            // Neither reports anybody.
            var batchRecipient = VerifiedXCore.Utilities.BoundedJson.TextOf(json["Recipient"], FrostRequestBodyLimits.NameBytes);
            if (!string.IsNullOrEmpty(batchRecipient) && batchRecipient != myAddress)
            {
                return (StatusCodes.Status409Conflict, JsonConvert.SerializeObject(new { Success = false, Message = "This share batch is addressed to another validator." }));
            }
            if (!string.IsNullOrEmpty(myFrostIdentifier) && !BatchCarriesShareFor(allSharesToken, myFrostIdentifier, session.ParticipantAddresses))
            {
                return (StatusCodes.Status409Conflict, JsonConvert.SerializeObject(new { Success = false, Message = "No share in this batch is addressed to this validator." }));
            }

            if (string.IsNullOrEmpty(myFrostIdentifier))
            {
                LogUtility.Log($"[FROST] WARNING: Could not determine own FROST Identifier for share extraction. MyAddress={myAddress}", "FrostStartup.DKGSharesBatch");
            }

            // Senders whose share would not open or does not match their Round 1 commitment. Reported to the
            // coordinator, which drops the culprit and reruns the ceremony (the native finalize only fails,
            // without naming the sender).
            var accusations = new Dictionary<string, string>(StringComparer.Ordinal);

            // For each sender's generated shares, extract the share meant for this validator
            foreach (var kvp in allSharesToken)
            {
                var senderAddr = kvp.Key;
                if (senderAddr == myAddress) continue; // Skip our own shares
                // Only participants deal shares: any other name is neither read nor reported (each report is signed).
                if (!session.ParticipantAddresses.Contains(senderAddr)) continue;

                // A dealer's entry is its shares' JSON as a string; one sent as anything else is not written out, and cannot be opened.
                var senderSharesStr = kvp.Value?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)kvp.Value : null;
                if (string.IsNullOrEmpty(senderSharesStr))
                {
                    if (session.ParticipantAddresses.Contains(senderAddr)) accusations[senderAddr] = FrostDkgBlame.AccusationUnopenable;
                    continue;
                }

                // Bound data size
                if (senderSharesStr.Length > FrostDkgBlame.MaxDealerEntryLength)
                {
                    if (session.ParticipantAddresses.Contains(senderAddr)) accusations[senderAddr] = FrostDkgBlame.AccusationUnopenable;
                    LogUtility.Log($"[FROST] Share data from {senderAddr} exceeds size limit, skipping", "FrostStartup.DKGSharesBatch");
                    continue;
                }

                try
                {
                    // The generated shares JSON from FROST native is a BTreeMap<Identifier, round2::Package>
                    // Keys are FROST Identifier hex strings, not simple participant IDs
                    var senderShares = VerifiedXCore.Utilities.BoundedJson.Parse(senderSharesStr, FrostRequestBodyLimits.PackageMapShape) as Newtonsoft.Json.Linq.JObject
                        ?? throw new Newtonsoft.Json.JsonReaderException("A dealer's shares are not an object.");
                    
                    // Look up using our FROST Identifier
                    // NEW-19: the package must be sealed to this validator; plaintext packages are refused.
                    string shareForMe = null;
                    if (!string.IsNullOrEmpty(myFrostIdentifier))
                    {
                        var shareToken = senderShares[myFrostIdentifier];
                        var myKeyBatch = FrostShareCrypto.LocalValidatorPrivateKey();
                        if (shareToken?.Type == Newtonsoft.Json.Linq.JTokenType.String && myKeyBatch != null
                            && FrostShareCrypto.TryOpen((string?)shareToken, myKeyBatch, sessionId, myFrostIdentifier, out var opened))
                            shareForMe = opened;
                    }

                    // Only the signing share, in the library's own form, is kept (round 12).
                    if (!string.IsNullOrEmpty(shareForMe)) shareForMe = FrostDkgBlame.CanonicalShare(shareForMe) ?? "";
                    if (!string.IsNullOrEmpty(shareForMe))
                    {
                        if (!session.Round1Commitments.TryGetValue(senderAddr, out var senderCommitment)
                            || !FrostDkgBlame.ShareMatchesCommitment(shareForMe, senderCommitment, myFrostIdentifier!))
                        {
                            accusations[senderAddr] = FrostDkgBlame.AccusationInvalidShare;
                            LogUtility.Log($"[FROST] Share from {senderAddr} does not match its Round 1 commitment.", "FrostStartup.DKGSharesBatch");
                            continue;
                        }
                        if (FrostSessionStorage.TakeDkgShare(session, senderAddr, shareForMe)) sharesExtracted++;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(myFrostIdentifier))
                            accusations[senderAddr] = FrostDkgBlame.AccusationUnopenable;
                        LogUtility.Log($"[FROST] No share found for identifier '{myFrostIdentifier}' from {senderAddr}. Available keys: {string.Join(",", senderShares.Properties().Select(p => p.Name))}", "FrostStartup.DKGSharesBatch");
                    }
                }
                catch (Exception parseEx)
                {
                    if (session.ParticipantAddresses.Contains(senderAddr)) accusations[senderAddr] = FrostDkgBlame.AccusationUnopenable;
                    LogUtility.Log($"[FROST] Failed to parse shares from {senderAddr}: {parseEx.Message}", "FrostStartup.DKGSharesBatch");
                }
            }

            // A report is made once and for good: this session will not finish, and gives no attestation (round 10).
            if (accusations.Count > 0) session.Reported = true;

            var receivedCount = session.ReceivedSharesJson.Count;
            var totalOtherParticipants = session.ParticipantAddresses.Count - 1;
            if (accusations.Count == 0 && receivedCount >= totalOtherParticipants) FrostSessionStorage.MarkDkgStage(session, FrostSessionStorage.DkgStage.SharesIn);

            LogUtility.Log($"[FROST] Batch share distribution: extracted {sharesExtracted} new shares, total received: {receivedCount}/{totalOtherParticipants}", 
                "FrostStartup.DKGSharesBatch");

            // Auto-trigger DKG finalization if all required shares are now received
            var dkgFinalized = false;
            if (accusations.Count == 0 && receivedCount >= totalOtherParticipants && !session.IsCompleted
                && !string.IsNullOrEmpty(session.Round2Secret))
            {
                dkgFinalized = TryFinalizeDKG(session);
            }

            return (StatusCodes.Status200OK, JsonConvert.SerializeObject(new
            {
                Success = true,
                Message = dkgFinalized ? "Shares received and DKG finalized" : "Shares received and stored",
                SessionId = sessionId,
                SharesExtracted = sharesExtracted,
                TotalReceivedShares = receivedCount,
                RequiredShares = totalOtherParticipants,
                DKGFinalized = dkgFinalized,
                TaprootAddress = session.TaprootAddress ?? "",
                Accusations = accusations,
                // Each report signed, so the dealer reveals that share's key for it and for nothing else (round 9).
                AccusationSignatures = accusations.Keys.ToDictionary(accused => accused, accused => SignedReport(myAddress, session, accused))
            }, Formatting.Indented));
        }

        /// <summary>
        /// Whose places among a session's result requests a request takes: the endpoint that started the session has its
        /// own, and every other request counts with its network (<see cref="VerifiedXCore.Utilities.RemoteIp.Group"/>).
        /// </summary>
        /// <remarks>
        /// A request signed by the session's leader (or its delegated coordinator) for this validator has places of its own,
        /// keyed by that signer, wherever it comes from: a leader's request leaving from another address than its start (a
        /// proxy, or a start a participant relayed and that arrived first) was counted with its network, and a host there
        /// holding unread requests had it refused and the validator left out. It must name this validator under the
        /// signer's second signature (<see cref="FrostReadAuth.SignedFor"/>): the read signature alone names no receiver, so
        /// copies of the read the leader sent another participant held the leader's places here. Each read is counted so
        /// once, by the nonce it is signed with (<see cref="FrostReadAuth.FirstUse"/>): a copy of the leader's own read of
        /// this validator, sent again, is not. A leader-signed read that does not name this validator, or that this node has
        /// seen before (a copy, or a leader on an earlier build), is counted as any other request.
        /// </remarks>
        internal static string? ResultAskSource(DKGSession session, System.Net.IPAddress? remote, IHeaderDictionary? headers = null, string? sessionId = null, FrostSignatureChecks.Source? checks = null)
        {
            if (headers != null && sessionId != null && FrostDkgLeaderAuth.StartSignedActive((Globals.LastBlock?.Height ?? 0) + 1))
            {
                var leaders = new[] { session.LeaderAddress, session.ContentSigner }.Where(a => !string.IsNullOrEmpty(a)).ToList();
                if (leaders.Count > 0 && FrostReadAuth.Refusal(headers, FrostReadAuth.DkgResult, sessionId, leaders, TimeUtil.GetTime(), checks, session) == null
                    && FrostReadAuth.SignedFor(headers, FrostReadAuth.DkgResult, sessionId, Globals.ValidatorAddress, checks, session)
                    && FrostReadAuth.FirstUse(headers, FrostReadAuth.DkgResult, sessionId, TimeUtil.GetTime()))
                    return "leader:" + headers[FrostReadAuth.CallerHeader].ToString();
            }
            var endpoint = FrostSigningAuthorization.NormalizeRemoteIp(remote);
            if (!string.IsNullOrEmpty(session.StartRemoteIp) && FrostSigningAuthorization.SameLeaderEndpoint(session.StartRemoteIp, endpoint))
                return "start:" + endpoint;
            return VerifiedXCore.Utilities.RemoteIp.Group(remote);
        }

        /// <summary>
        /// What GET /frost/dkg/result answers for a session, and its status: called with the session's gate held, and
        /// written by the caller after the gate is given back.
        /// </summary>
        internal static (int Status, string Answer) DkgResultAnswer(DKGSession session, string sessionId)
        {
            // A session that reported a share attests nothing (round 10).
            if (session.Reported)
                return (StatusCodes.Status409Conflict, JsonConvert.SerializeObject(new { Success = false, Message = "This validator reported a share in this session; it attests no key from it.", SessionId = sessionId, IsCompleted = false }));

            // Check if ceremony is completed
            if (!session.IsCompleted)
                return (StatusCodes.Status202Accepted, JsonConvert.SerializeObject(new
                {
                    Success = false,
                    Message = "DKG ceremony not yet completed",
                    SessionId = sessionId,
                    IsCompleted = false
                }));

            // NEW-26: this validator's attestation that the key is one it holds a share of, for this contract.
            // NEW-26 (follow-up): the attestation also binds the owner (the authenticated leader), the signing
            // threshold and the participant list of this validator's own session.
            // It also binds the public key package this validator finished with: a leader that gave participants
            // different commitments leaves them with different packages, and no proof (fourth review, round 3).
            // Only where consensus asks for it (a re-key, a creation from the rules' height): before, a validator
            // signing it while others did not failed honest creations during a rolling upgrade (round 4).
            var withKeyPackageHash = !string.IsNullOrEmpty(session.RekeyOf) || (Globals.LastBlock?.Height ?? -1) + 1 >= Globals.PathAuditRulesHeight;
            // Made once for a finished session and given again: nothing it says changes, and making it signs twice.
            if (session.ResultAnswer is { } given && given.WithKeyPackageHash == withKeyPackageHash)
                return (StatusCodes.Status200OK, given.Answer);
            var keyPackageHash = withKeyPackageHash ? FrostDkgAttestation.KeyPackageHash(session.FinalPubkeyPackage) : null;
            var attestation = FrostDkgAttestation.SignLocal(session.SmartContractUID, session.GroupPublicKey, session.TaprootAddress,
                session.LeaderAddress, FrostDkgAttestation.CeremonyThreshold(session.ParticipantAddresses?.Count ?? 0, session.RequiredThreshold, session.RekeyOf),
                session.ParticipantAddresses, session.RekeyOf, keyPackageHash);

            // A creation's proof that this validator holds its part of the key, signed for this vault (round 12), and an S3C
            // vault's move's (FrostDkgAttestation.PossessionRequired).
            var possession = string.IsNullOrEmpty(session.RekeyOf) || VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(session.RekeyOf)?.Feature.IsS3C == true
                ? FrostDkgAttestation.SignPossession(session.Round1SecretPackage, session.SmartContractUID, session.LeaderAddress, session.GroupPublicKey ?? "") : null;

            var answer = JsonConvert.SerializeObject(new
            {
                Success = true,
                Message = "DKG result retrieved",
                SessionId = sessionId,
                SmartContractUID = session.SmartContractUID,
                GroupPublicKey = session.GroupPublicKey,
                TaprootAddress = session.TaprootAddress,
                DKGProof = session.DKGProof,
                Attestation = attestation,
                PublicKeyPackageHash = keyPackageHash,
                Possession = possession,
                IsCompleted = session.IsCompleted
            }, Formatting.Indented);
            // Kept only when it is whole: an answer without the attestation (the key not in the store yet) or without a
            // creation's possession proof is made again when next asked for.
            if (attestation != null && (possession != null || !string.IsNullOrEmpty(session.RekeyOf)))
                session.ResultAnswer = (withKeyPackageHash, answer);
            return (StatusCodes.Status200OK, answer);
        }

        /// <summary>
        /// Settles the place a kept start took in a full room of creations or re-keys (FrostSessionStorage.SettleDkgPlace), and gives what is to be
        /// said of it once the start is kept (<paramref name="takes"/>). False when there was none to take after all: the start's session is given up and the start refused.
        /// </summary>
        /// <summary>The refusal of a start whose leader or network holds as many places as its cap, counted once it is kept.</summary>
        /// <summary>
        /// Tests only: awaited at steps of a key ceremony start ("past-open-check", "before-note"), with its session id, so two
        /// starts of one ceremony can be run in a chosen order.
        /// </summary>
        internal static Func<string, string, Task>? StartStepForTests;

        internal const string LeaderPlacesFullReason = FrostSessionStorage.LeaderOrNetworkHasAsManyAsItMay + ". Finish or abandon them first.";

        private static bool SettleDkgPlace(DKGSession? chosen, DKGSession kept, string leaderAddress, out string? takes)
        {
            takes = null;
            var settled = FrostSessionStorage.SettleDkgPlace(chosen, kept, TimeUtil.GetTime(), out var gaveUp);
            var room = string.IsNullOrEmpty(kept.RekeyOf) ? "creation's" : "re-key's";
            var why = string.IsNullOrEmpty(kept.RekeyOf) ? "which holds less on chain for each place" : "whose leader does not hold its vault's turn";
            if (gaveUp != null)
                takes = $"[FROST] Every {room} place was taken: start {kept.SessionId} of {leaderAddress} takes the place " +
                    (gaveUp is KeptDkgPlace place ? $"kept for {place.KeptFor}, whose fees count no more or which runs no ceremony in it." : $"of {gaveUp.SessionId} of {gaveUp.LeaderAddress}, {why}.");
            else if (!settled)
                LogUtility.Log($"[FROST] Every {room} place was taken: start {kept.SessionId} of {leaderAddress} found none left to take and is refused.", "FrostStartup.DKGStart");
            return settled;
        }

        /// <summary>This validator's signature on its report about a dealer's share; null when it cannot sign (the report then drops nobody).</summary>
        private static string? SignedReport(string? myAddress, DKGSession session, string accused)
        {
            try
            {
                if (string.IsNullOrEmpty(myAddress)) return null;
                session.Round1Commitments.TryGetValue(myAddress, out var mine);
                session.Round1Commitments.TryGetValue(accused, out var theirs);
                var signature = SignatureService.AddressSignature(myAddress, FrostDkgBlame.AccusationMessage(session.SessionId, session.StartBodyHash, myAddress, accused, mine, theirs));
                return string.IsNullOrEmpty(signature) || signature == "ERROR" ? null : signature;
            }
            catch { return null; }
        }

        private static bool TryFinalizeDKG(DKGSession session)
        {
            try
            {
                if (session.Reported) return false; // a session that reported a share never finishes (round 10)
                if (session.IsCompleted) return true;
                if (string.IsNullOrEmpty(session.Round2Secret))
                {
                    ErrorLogUtility.LogError("DKG finalize: Round2Secret is null - Round 2 may not have completed", "FrostStartup.TryFinalizeDKG");
                    return false;
                }

                // Build BTreeMap<Identifier, round1::Package> from commitments (exclude self)
                // FROST part3 expects only OTHER participants' round1 packages
                var myAddr2 = Globals.ValidatorAddress;
                var sortedParticipantOrder = session.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
                var addrToIdMap = BuildAddressToIdentifierMap(session.ParticipantAddresses);
                var round1BTreeMap = new Newtonsoft.Json.Linq.JObject();
                foreach (var kvp in session.Round1Commitments)
                {
                    if (kvp.Key == myAddr2) continue; // Exclude self
                    try
                    {
                        var pkg = VerifiedXCore.Utilities.BoundedJson.Parse(kvp.Value, FrostRequestBodyLimits.PackageShape);
                        if (addrToIdMap.TryGetValue(kvp.Key, out var frostId))
                            round1BTreeMap[frostId] = pkg;
                    }
                    catch { }
                }
                var round1Json = round1BTreeMap.ToString(Newtonsoft.Json.Formatting.None);

                // Build BTreeMap<Identifier, round2::Package> from received shares
                // ReceivedSharesJson is keyed by sender VFX address
                var sharesBTreeMap = new Newtonsoft.Json.Linq.JObject();
                foreach (var kvp in session.ReceivedSharesJson)
                {
                    try
                    {
                        var pkg = VerifiedXCore.Utilities.BoundedJson.Parse(kvp.Value, FrostRequestBodyLimits.PackageShape);
                        if (addrToIdMap.TryGetValue(kvp.Key, out var frostId))
                            sharesBTreeMap[frostId] = pkg;
                    }
                    catch { }
                }
                var receivedSharesJsonStr = sharesBTreeMap.ToString(Newtonsoft.Json.Formatting.None);

                LogUtility.Log($"[FROST] TryFinalizeDKG: Round1 entries={round1BTreeMap.Count}, Shares entries={sharesBTreeMap.Count}", "FrostStartup.TryFinalizeDKG");

                var (groupPubkey, keyPackage, pubkeyPackage, finalizeError) = FrostNative.DKGRound3Finalize(
                    session.Round2Secret, round1Json, receivedSharesJsonStr);

                if (finalizeError != FrostNative.SUCCESS || string.IsNullOrEmpty(groupPubkey))
                {
                    session.CouldNotFinish = true;
                    ErrorLogUtility.LogError($"FROST DKG Round 3 finalize failed. Error: {finalizeError}", "FrostStartup.TryFinalizeDKG");
                    return false;
                }

                session.GroupPublicKey = groupPubkey;
                session.FinalKeyPackage = keyPackage;
                session.FinalPubkeyPackage = pubkeyPackage;

                // Derive Taproot address using NBitcoin (real Bech32m)
                session.TaprootAddress = DeriveTaprootAddress(groupPubkey);

                // Generate DKG proof with real data
                session.DKGProof = GenerateDKGProof(session.SessionId, groupPubkey, pubkeyPackage);
                if (!FrostSessionStorage.FinishDkg(session)) return false;

                // Auto-add this validator's verification
                var myAddr = Globals.ValidatorAddress;
                if (!string.IsNullOrEmpty(myAddr))
                {
                    session.Round3Verifications.TryAdd(myAddr, true);

                    // Persist key package for future signing, including the sorted participant order
                    var dkgKeySaved = FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
                    {
                        SmartContractUID = session.SmartContractUID,
                        ValidatorAddress = myAddr,
                        KeyPackage = keyPackage,
                        PubkeyPackage = pubkeyPackage,
                        GroupPublicKey = groupPubkey,
                        ParticipantOrderJson = Newtonsoft.Json.JsonConvert.SerializeObject(sortedParticipantOrder),
                        CreatedTimestamp = TimeUtil.GetTime()
                    });
                    if (!dkgKeySaved)
                    {
                        // The key store refused (e.g. a different group key already exists for this contract) or
                        // failed. A ceremony whose key was not persisted must not report success.
                        session.IsCompleted = false;
                        ErrorLogUtility.LogError($"FROST DKG finalize: key package for {session.SmartContractUID} was NOT persisted; ceremony marked incomplete.", "FrostStartup.DKGFinalize");
                    }
                }

                if (session.CouldNotFinish = !session.IsCompleted) return false;
                FrostSessionStorage.KeepOnlyTheResult(session, myAddr);
                LogUtility.Log($"[FROST] DKG auto-finalized with real crypto! Address: {session.TaprootAddress}", "FrostStartup.TryFinalizeDKG");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"DKG finalize error: {ex.Message}", "FrostStartup.TryFinalizeDKG");
                return false;
            }
        }

        #endregion

        #region FROST Identifier Helper

        /// <summary>
        /// Convert a 1-based participant index to a FROST Identifier hex string.
        /// FROST Identifier is a secp256k1 Scalar serialized as 32 bytes big-endian (64 hex chars).
        /// Participant 1 → "0000000000000000000000000000000000000000000000000000000000000001"
        /// Participant 2 → "0000000000000000000000000000000000000000000000000000000000000002"
        /// </summary>
        private static string ParticipantIndexToFrostIdentifier(int participantIndex)
        {
            // 32-byte big-endian scalar, zero-padded
            return participantIndex.ToString("x").PadLeft(64, '0');
        }

        /// <summary>
        /// Build a lookup from VFX address to FROST Identifier hex string using participant list ordering.
        /// </summary>
        /// <summary>
        /// Build a deterministic mapping from participant addresses to FROST Identifiers.
        /// CRITICAL: Addresses are sorted alphabetically before assigning identifiers so that
        /// the same set of addresses ALWAYS produces the same identifier mapping, regardless
        /// of the order they were returned by GetActiveValidators() or any other source.
        /// This ensures DKG and signing ceremonies use consistent identifiers even when
        /// the validator list grows, shrinks, or the dictionary iteration order changes.
        /// </summary>
        /// <summary>Whether any sender's entry in a share batch holds a share under <paramref name="identifier"/>.</summary>
        internal static bool BatchCarriesShareFor(Newtonsoft.Json.Linq.JObject batch, string identifier, ICollection<string> participants)
        {
            foreach (var entry in batch.Properties())
            {
                // Only participants deal shares, and an entry is read only within the size a dealer's can be.
                if (!participants.Contains(entry.Name)) continue;
                // A dealer's entry is its shares' JSON as a string: one sent as anything else is not written out to be read.
                if (entry.Value.Type != Newtonsoft.Json.Linq.JTokenType.String) continue;
                var entryText = (string?)entry.Value;
                if ((entryText?.Length ?? 0) > FrostDkgBlame.MaxDealerEntryLength) continue;
                try
                {
                    // Held to the shape the entry is opened with under the lock, so this read builds no more than that one does.
                    if (VerifiedXCore.Utilities.BoundedJson.Parse(entryText ?? "", FrostRequestBodyLimits.PackageMapShape) is Newtonsoft.Json.Linq.JObject shares
                        && shares[identifier] != null) return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>The gate, taken within <paramref name="wait"/> and released when the result is disposed; null when not taken.</summary>
        internal static async Task<IDisposable?> HoldGate(SemaphoreSlim gate, TimeSpan wait, CancellationToken ended = default) =>
            await TakeGate(gate, wait, ended) ? new GateRelease(gate) : null;

        /// <summary>
        /// Whether <paramref name="gate"/> was taken within <paramref name="wait"/>; false at once when <paramref name="ended"/> fires
        /// (the request was ended, by its caller or with its ceremony): it does not wait on, holding what it read.
        /// </summary>
        internal static async Task<bool> TakeGate(SemaphoreSlim gate, TimeSpan wait, CancellationToken ended)
        {
            try { return await gate.WaitAsync(wait, ended); }
            catch (OperationCanceledException) when (ended.IsCancellationRequested) { return false; }
        }

        private sealed class GateRelease : IDisposable
        {
            private SemaphoreSlim? _gate;
            public GateRelease(SemaphoreSlim gate) { _gate = gate; }
            public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
        }

        internal static Dictionary<string, string> BuildAddressToIdentifierMap(List<string> participantAddresses)
        {
            var sorted = participantAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var map = new Dictionary<string, string>();
            for (int i = 0; i < sorted.Count; i++)
            {
                map[sorted[i]] = ParticipantIndexToFrostIdentifier(i + 1); // 1-based
            }
            return map;
        }

        #endregion

        #region FROST Cryptographic Operations (FIND-024 Fix: Real implementations)

        /// <summary>
        /// FIND-024 Fix: Derive a real Taproot address from the FROST group public key using NBitcoin.
        /// The group public key is a 32-byte x-only public key from FROST DKG.
        /// We use NBitcoin's TaprootPubKey to produce a proper Bech32m-encoded address per BIP340/BIP341/BIP350.
        /// </summary>
        private static string DeriveTaprootAddress(string groupPublicKeyHex)
        {
            // NEW-26: consensus derives the address with FrostDkgAttestation.DeriveTaprootAddress; this must agree with it.
            try
            {
                // The FROST group public key may be either:
                // - 32 bytes (64 hex chars): x-only public key (BIP340)
                // - 33 bytes (66 hex chars): compressed public key with 02/03 prefix
                var pubkeyBytes = Convert.FromHexString(groupPublicKeyHex);
                byte[] xOnlyBytes;
                if (pubkeyBytes.Length == 32)
                {
                    xOnlyBytes = pubkeyBytes;
                }
                else if (pubkeyBytes.Length == 33 && (pubkeyBytes[0] == 0x02 || pubkeyBytes[0] == 0x03))
                {
                    // Strip the prefix byte to get the 32-byte x-only key
                    xOnlyBytes = pubkeyBytes[1..];
                    LogUtility.Log($"[FROST] Converted 33-byte compressed pubkey to 32-byte x-only (stripped 0x{pubkeyBytes[0]:x2} prefix)", "FrostStartup.DeriveTaprootAddress");
                }
                else
                {
                    ErrorLogUtility.LogError($"FROST group public key unexpected length: {pubkeyBytes.Length} bytes (expected 32 or 33)", "FrostStartup.DeriveTaprootAddress");
                    return string.Empty;
                }

                // The FROST FFI (frost-secp256k1-tr) signs against the RAW group key — it does NOT
                // apply the BIP341 Taproot key tweak internally. Therefore the Taproot address must
                // encode the raw x-only group key so that Bitcoin key-path spending validates the
                // FROST signature against the same key.
                var taprootPubKey = new TaprootPubKey(xOnlyBytes);
                var taprootAddress = taprootPubKey.GetAddress(Globals.BTCNetwork);

                var addressStr = taprootAddress.ToString();
                LogUtility.Log($"[FROST] Real Taproot address derived via NBitcoin (raw key, no tweak): {addressStr}", "FrostStartup.DeriveTaprootAddress");
                return addressStr;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Taproot address derivation error: {ex.Message}", "FrostStartup.DeriveTaprootAddress");
                return string.Empty;
            }
        }

        /// <summary>
        /// Generate DKG completion proof containing the real FROST artifacts.
        /// </summary>
        private static string GenerateDKGProof(string sessionId, string groupPublicKey, string pubkeyPackage)
        {
            try
            {
                var proofData = new
                {
                    SessionId = sessionId,
                    GroupPublicKey = groupPublicKey,
                    PubkeyPackageHash = Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(pubkeyPackage))),
                    Timestamp = TimeUtil.GetTime(),
                    FrostVersion = FrostNative.GetVersion(),
                    ProofType = "DKG_COMPLETION_FROST_NATIVE"
                };

                var proofJson = JsonConvert.SerializeObject(proofData);
                var proof = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(proofJson));
                
                LogUtility.Log($"[FROST] DKG proof generated with real FROST data for session {sessionId}", "FrostStartup.GenerateDKGProof");
                return proof;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"DKG proof generation error: {ex.Message}", "FrostStartup.GenerateDKGProof");
                return string.Empty;
            }
        }

        #endregion
    }
}
