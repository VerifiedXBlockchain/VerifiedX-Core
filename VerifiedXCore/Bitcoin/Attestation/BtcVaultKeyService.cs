using System.Collections.Concurrent;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Validators replace a vault's key on their own when the chain says it is due (docs/PLAN-vBTC-Bitcoin-Attestation.md,
    /// 8.8): one of them leads a key ceremony among the validators of the day, exactly as a vault's creation does, and
    /// submits the result. Nobody is appointed: each eligible validator works out its place in an order that depends on
    /// the key and on its own address, and leads only after that many turns have passed without a re-key appearing.
    /// Two leading at once is harmless: the first re-key mined is the vault's new key, and the other is refused.
    ///
    /// What this does is not consensus. A leader chooses nothing the chain does not check (the participants, their
    /// attestations, the new key's address), and if no validator leads, the key stays due and anyone may lead it, the
    /// vault's owner included.
    /// </summary>
    public static class BtcVaultKeyService
    {
        /// <summary>VFX blocks one validator is given before the next in line also leads (about six minutes).</summary>
        public const int TurnBlocks = 30;
        private const int LoopSeconds = 60;

        /// <summary>When this node last led a re-key for a key (its script), so a failure is not retried at once.</summary>
        private static readonly ConcurrentDictionary<string, DateTime> Attempts = new(StringComparer.Ordinal);

        /// <summary>The turn window (<see cref="HoldsTurn"/>) in which this node last led a re-key for a key it held the turn of.</summary>
        private static readonly ConcurrentDictionary<string, long> TurnAttempts = new(StringComparer.Ordinal);

        /// <summary>Runs one key ceremony for a vault and submits the re-key. Replaceable for tests.</summary>
        internal static Func<string, VaultDepositScriptRow, string, Task<(bool Ok, string Detail)>> LeadRekey = LeadRekeyWithFrostAsync;

        /// <summary>The validators counted for a ceremony judged in the next block, as a vault's creation counts them. Replaceable for tests.</summary>
        internal static Func<long, List<string>> Eligible = tip =>
            FrostDkgAttestation.EligibleAt(tip)
                .Where(v => v.IsActive && !v.IsS3C && !string.IsNullOrEmpty(v.ValidatorAddress))
                .Select(v => v.ValidatorAddress).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();

        public static async Task RunLoop(CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(4), ct); } catch { return; }
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!string.IsNullOrEmpty(Globals.ValidatorAddress)
                        && (Globals.LastBlock?.Height ?? 0) + 1 >= Globals.BitcoinAttestationRecordHeight
                        && VBTCCancellationVoteService.NodeIsAtNetworkHeight().Ready)
                        await TickAsync(Globals.ValidatorAddress, Globals.LastBlock!.Height);
                }
                catch (Exception ex) { ErrorLogUtility.LogError($"Vault key loop: {ex}", "BtcVaultKeyService.RunLoop()"); }
                try { await Task.Delay(TimeSpan.FromSeconds(LoopSeconds), ct); } catch { return; }
            }
        }

        /// <summary>
        /// One pass: the keys that are due, those a departed holder still has a share of long after its exit first
        /// (Globals.UnsweptResponseHeight), then the vaults holding the most Bitcoin; this validator leads at most one
        /// ceremony, for the first whose turn has come to it. Returns the vaults it led a re-key for.
        /// </summary>
        internal static async Task<List<string>> TickAsync(string me, long tipHeight)
        {
            var led = new List<string>();
            var eligible = Eligible(tipHeight);
            if (!eligible.Contains(me, StringComparer.Ordinal)) return led;

            // From Globals.UnsweptResponseHeight a key a departed holder still has a share of, long after its exit, goes first.
            var pastExit = BtcVaultKeys.HeldPastExit(tipHeight + 1).Where(k => !k.Retired).Select(k => k.ScriptHex).ToHashSet(StringComparer.Ordinal);
            var due = BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts)
                .Find(x => x.RetiredAtVfxHeight == 0 && x.RekeyDueSinceVfxHeight > 0).ToList()
                .Where(k => VBTCChainView.GetVault(k.SmartContractUID) is { } v && !v.Feature.IsS3C)
                .OrderByDescending(k => pastExit.Contains(k.ScriptHex))
                .ThenByDescending(k => BtcAttestStore.Total(k.SmartContractUID).HeldSats).ThenBy(k => k.ScriptHex, StringComparer.Ordinal)
                .ToList();
            foreach (var key in due)
            {
                try
                {
                    // In its own turn window (the one in which a full re-key room gives it a place) a validator leads once,
                    // whatever it tried before; otherwise once its turn has come, then not again for half an hour.
                    var holdsTurn = string.Equals(TurnHolder(key, tipHeight, eligible), me, StringComparison.Ordinal);
                    var window = (tipHeight - key.RekeyDueSinceVfxHeight) / TurnBlocks;
                    if (!holdsTurn && tipHeight < key.RekeyDueSinceVfxHeight + (long)Turn(key, me, eligible) * TurnBlocks) continue;
                    if (BtcAttestTxValidator.RekeyInMempool(key.SmartContractUID, tipHeight + 1)) continue;
                    if (holdsTurn ? TurnAttempts.TryGetValue(key.ScriptHex, out var tried) && tried == window
                                  : Attempts.TryGetValue(key.ScriptHex, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(30)) continue;
                    Attempts[key.ScriptHex] = DateTime.UtcNow;
                    if (holdsTurn) TurnAttempts[key.ScriptHex] = window;

                    var (ok, detail) = await LeadRekey(key.SmartContractUID, key, me);
                    led.Add(key.SmartContractUID);
                    if (ok)
                        LogUtility.Log($"Vault {key.SmartContractUID}: this validator led a key ceremony for its new key and submitted re-key {detail}.", "BtcVaultKeyService.TickAsync()");
                    else
                        ErrorLogUtility.LogError($"Vault {key.SmartContractUID}: the key ceremony for its new key did not complete: {detail}", "BtcVaultKeyService.TickAsync()");
                    break; // one ceremony at a time
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Vault {key.SmartContractUID}: leading its re-key failed: {ex.Message}", "BtcVaultKeyService.TickAsync()");
                }
            }
            foreach (var old in Attempts.Where(a => DateTime.UtcNow - a.Value > TimeSpan.FromHours(6)).ToList())
                Attempts.TryRemove(old.Key, out _);
            return led;
        }

        /// <summary>A validator's place in line for one key: the eligible validators sorted by a hash of the key, the block it fell due and their address.</summary>
        public static int Turn(VaultDepositScriptRow key, string validator, IReadOnlyCollection<string> eligible) =>
            BtcWithdrawalSigner.Turn($"{key.ScriptHex}|{key.RekeyDueSinceVfxHeight}", validator, eligible);

        internal static void ForgetAttempts() { Attempts.Clear(); TurnAttempts.Clear(); }

        /// <summary>
        /// Whether <paramref name="leader"/> holds the turn for this vault's due key at <paramref name="tip"/>: the turns go
        /// round the eligible validators in their order for this key (<see cref="Turn"/>), <see cref="TurnBlocks"/> blocks
        /// each, so exactly one validator holds it at a time, from the block the key fell due. Read from committed state
        /// only. False for a vault whose key is not due. An S3C vault's move is led by the owner that opened it and nobody else
        /// (<see cref="BtcVaultKeys.MoveLeaderRefusal"/>), so the turn is that owner's for as long as the move is open.
        /// </summary>
        public static bool HoldsTurn(string? vaultUid, string? leader, long tip) =>
            !string.IsNullOrEmpty(leader) && string.Equals(TurnHolder(vaultUid, tip), leader, StringComparison.Ordinal);

        /// <summary>
        /// The validator holding the turn for this vault's due key at <paramref name="tip"/> (<see cref="HoldsTurn"/>); null
        /// when its key is not due or no validator is eligible. <paramref name="eligible"/> is read when not given.
        /// </summary>
        public static string? TurnHolder(string? vaultUid, long tip, IReadOnlyCollection<string>? eligible = null)
        {
            if (string.IsNullOrEmpty(vaultUid)) return null;
            var key = BtcAttestStore.ScriptRowForVault(vaultUid);
            if (key == null || key.RetiredAtVfxHeight != 0) return null;
            return key.MoveRequestedAtVfxHeight > 0 ? key.MoveRequestedBy : TurnHolder(key, tip, eligible ?? Eligible(tip));
        }

        /// <summary>
        /// The block in which the turn that <paramref name="leader"/> holds for a public vault's due key at <paramref name="tip"/> began
        /// (<see cref="HoldsTurn"/>), or a block before or after it, as this node's tip may be one apart from the leader's; and the share of the
        /// validators its re-key needs. Null when it holds none, and for an S3C vault's move, whose turn does not pass on.
        /// </summary>
        public static (long Since, double Floor)? TurnHeldSince(string? vaultUid, string? leader, long tip)
        {
            var key = string.IsNullOrEmpty(vaultUid) || string.IsNullOrEmpty(leader) ? null : BtcAttestStore.ScriptRowForVault(vaultUid);
            if (key == null || key.RetiredAtVfxHeight != 0 || key.MoveRequestedAtVfxHeight > 0) return null;
            var eligible = Eligible(tip);
            foreach (var at in new[] { tip, tip + 1, tip - 1 })
                if (string.Equals(TurnHolder(key, at, eligible), leader, StringComparison.Ordinal))
                    return (at - (at - key.RekeyDueSinceVfxHeight) % TurnBlocks, FrostDkgAttestation.RekeyParticipation(tip + 1, key.RekeyDueSinceVfxHeight));
            return null;
        }

        /// <summary>The validator holding the turn for a due key at <paramref name="tip"/>, among <paramref name="eligible"/>.</summary>
        public static string? TurnHolder(VaultDepositScriptRow key, long tip, IReadOnlyCollection<string> eligible)
        {
            if (key.RekeyDueSinceVfxHeight <= 0 || tip < key.RekeyDueSinceVfxHeight || eligible.Count == 0) return null;
            var window = (tip - key.RekeyDueSinceVfxHeight) / TurnBlocks;
            return BtcWithdrawalSigner.Order($"{key.ScriptHex}|{key.RekeyDueSinceVfxHeight}", eligible)[(int)(window % eligible.Count)];
        }

        private static async Task<(bool Ok, string Detail)> LeadRekeyWithFrostAsync(string vaultUid, VaultDepositScriptRow key, string me)
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            var vault = VBTCChainView.GetVault(vaultUid);
            if (vault == null) return (false, "the vault is not in state");
            var all = FrostDkgAttestation.PublicAtTip();
            var reachable = await FrostMPCService.ProbeValidatorReachability(all);
            // The 80% step only when a key from the reachable validators would leave the vault better off (BtcVaultKeys.RekeySteppedDown,
            // as block validation judges it); the result is checked again on who actually took part.
            var steppedDown = BtcVaultKeys.RekeySteppedDown(key, reachable.Select(v => v.ValidatorAddress), tip + 1);
            var share = FrostDkgAttestation.RekeyParticipation(tip + 1, steppedDown ? key.RekeyDueSinceVfxHeight : 0);
            var shortfall = FrostDkgAttestation.PreCeremonyShortfall(reachable.Count, false, all.Count, share, rekey: true);
            if (shortfall != null) return (false, shortfall);

            // Every re-key's key signs with the same share of its holders; the ceremony names the vault it is for.
            // The new key's UID begins with what the chain fixed for it (BtcVaultKeys.NextKeyHex); every attempt has its own.
            async Task<(FrostMPCService.FrostDkgRun Run, string? Error)> Lead(bool unlistedFromTheStart)
            {
                var run = await FrostMPCService.CoordinateDKGCeremony(BtcVaultKeys.NewKeyUid(key, me), me, reachable, FrostDkgAttestation.RekeyThresholdPercentAt(tip + 1),
                    participantShortfall: n => FrostDkgAttestation.PreCeremonyShortfall(n, false, all.Count, share, rekey: true),
                    rekeyOf: vaultUid, newContractUid: () => BtcVaultKeys.NewKeyUid(key, me), unlistedFromTheStart: unlistedFromTheStart);
                if (run.Result is not { } made || string.IsNullOrEmpty(run.ContractUID)) return (run, run.Error ?? "the key ceremony did not complete");
                return (run, FrostDkgAttestation.CeremonyResultError(run.ContractUID!, made.GroupPublicKey, made.TaprootAddress, made.DKGProof, made.ParticipantAddresses, false, me, rekeyOf: vaultUid,
                    rekeySteppedDown: steppedDown && BtcVaultKeys.RekeySteppedDown(key, made.ParticipantAddresses ?? new List<string>(), tip + 1)));
            }
            // With the 80% step it matters who takes part: fewer than all that are reachable may leave the vault no better off, and the floor does not tell. So
            // the seats no recent block carries a heartbeat of are asked from the start, unless the others alone would do (validators of an earlier version
            // refuse a start that names one); and where these made no key that does, all are asked after all.
            var unlisted = UnlistedSeats.At(tip);
            var listed = reachable.Select(v => v.ValidatorAddress).Where(a => !unlisted.ContainsKey(a)).ToList();
            var listedWouldDo = FrostDkgAttestation.PreCeremonyShortfall(listed.Count, false, all.Count, share, rekey: true) == null && BtcVaultKeys.RekeySteppedDown(key, listed, tip + 1);
            var (led, error) = await Lead(steppedDown && !listedWouldDo);
            if (error != null && steppedDown && listedWouldDo && listed.Count < reachable.Count) (led, error) = await Lead(true);
            if (error != null) return (false, error);

            var rekey = new BtcRekey { ContractUID = vaultUid, DKGProof = led.Result!.DKGProof ?? "" };
            var tx = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, rekey.ToCanonicalJson());
            var (ok, why) = await BtcReportService.SubmitAsync(tx);
            return ok ? (true, tx.Hash) : (false, why);
        }
    }
}
