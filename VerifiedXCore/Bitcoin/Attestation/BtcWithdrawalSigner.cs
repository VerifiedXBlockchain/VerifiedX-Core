using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// The vault's signers pay a pinned withdrawal on their own (docs/PLAN-vBTC-Bitcoin-Attestation.md, 5.1): the
    /// requester sends its request and nothing else. Any signer of the vault may start the signing ceremony for a
    /// transaction consensus has pinned; the others join, because the only transaction any of them will sign for that
    /// withdrawal is the pinned one (<see cref="FROST.FrostSigningAuthorization"/>).
    ///
    /// Nobody is appointed. Each signer works out its place in an order that depends on the transaction and on its
    /// own address, and starts only after that many turns have passed without the transaction appearing on Bitcoin.
    /// Two signers starting at once is harmless: they sign the same bytes.
    ///
    /// What this does is not consensus. If it does nothing, the withdrawal stays pinned and is paid when a signer does
    /// act; it can never be paid twice or to anyone else, because of the pin.
    /// </summary>
    public static class BtcWithdrawalSigner
    {
        /// <summary>VFX blocks one signer is given before the next in line also starts (about a minute).</summary>
        public const int TurnBlocks = 5;
        /// <summary>
        /// VFX blocks a pin is left to settle before any signer leads or joins a ceremony for it (about two minutes).
        /// "Nothing is pinned, so nothing is signed" holds only while the block that made the pin stays in the chain. A
        /// signature given in that very block would outlive the block if it were replaced: the Bitcoin would be paid
        /// for a request the surviving chain never mined, or mined on other coins. Bitcoin itself takes ten minutes a
        /// block, so the wait costs a withdrawal nothing. A validator's own rule, not a consensus rule.
        /// </summary>
        public static int SettleBlocks => SettleBlocksOverride ?? 10;
        /// <summary>Tests only.</summary>
        internal static int? SettleBlocksOverride;
        private const int LoopSeconds = 20;

        /// <summary>When this node last led a ceremony for a pinned transaction, and whether it got it out.</summary>
        private static readonly ConcurrentDictionary<string, (DateTime At, bool Broadcast)> Attempts = new(StringComparer.Ordinal);

        /// <summary>Signs the pinned transaction with the vault's signers and broadcasts it. Replaceable for tests.</summary>
        internal static Func<VaultWithdrawalRow, VaultPin, Task<(bool Ok, string Detail)>> SignAndBroadcast = SignAndBroadcastWithFrostAsync;

        /// <summary>
        /// Pinned transactions this node holds signed: from a ceremony it led, or shown by a host and checked. Sent again
        /// with no ceremony; let go when the withdrawal leaves Pinned.
        /// </summary>
        private static readonly ConcurrentDictionary<string, string> SignedCopies = new(StringComparer.Ordinal);

        /// <summary>
        /// A copy of a pinned transaction that some Electrum host has, every input of which verifies against the pinned
        /// coins; null when no host has one. Replaceable for tests.
        /// </summary>
        internal static Func<VaultPin, Task<NBitcoin.Transaction?>> SignedCopyOnBitcoin = SignedCopyFromHostsAsync;

        /// <summary>How a signed copy this node holds is sent again to the hosts. Replaceable for tests.</summary>
        internal static Func<NBitcoin.Transaction, Task<(bool Success, string TxHash, string ErrorMessage)>> SendAgain = BitcoinTransactionService.BroadcastTransaction;

        /// <summary>How one host is asked for a transaction's raw hex; null when it has none or does not answer. Replaceable for tests.</summary>
        internal static Func<ClientSettings, string, Task<string?>> FetchRawTx = async (server, txid) =>
        {
            var (ok, answer) = await ElectrumServerPool.AttemptAsync(server, c => c.GetRawTx(txid));
            return ok ? answer?.RawTx : null;
        };

        /// <summary>
        /// How long this node leads the signing of one pinned transaction before it gives the attempt up: 60 seconds and 30
        /// more per input, but never more than <see cref="LeadSliceSeconds"/>. The rows are led one after another, so a run
        /// with slow holders held every row after it for up to 26 minutes. The inputs a run signed are kept
        /// (FrostSignatureStore, on disk), so a transaction of many inputs is signed over several slices, and between them
        /// the other due rows are led. Replaceable for tests.
        /// </summary>
        internal static Func<int, TimeSpan> LeadDeadline = inputs => TimeSpan.FromSeconds(Math.Min(LeadSliceSeconds, 60 + 30 * Math.Max(1, inputs)));
        /// <summary>The longest one run leads one pinned transaction.</summary>
        internal const int LeadSliceSeconds = 300;
        /// <summary>
        /// The longest one pass leads pinned transactions, all rows together. Each run was capped, but a pass led every due
        /// row one after another, so rows that each used their slice held the rows behind them for as long as there were rows.
        /// A pass that uses it up leaves the rest for the next pass, which begins with them (<see cref="_resumeAt"/>).
        /// Replaceable for tests.
        /// </summary>
        internal static TimeSpan PassLeadBudget = TimeSpan.FromSeconds(LeadSliceSeconds);
        /// <summary>The clock a pass measures its budget by. Replaceable for tests.</summary>
        internal static Func<DateTime> PassClock = () => DateTime.UtcNow;
        /// <summary>The first row a pass whose budget ran out did not lead: the next pass begins with it.</summary>
        private static string? _resumeAt;
        /// <summary>Tests only.</summary>
        internal static void ForgetResumePoint() => _resumeAt = null;
        /// <summary>Which of the key's holders answer now. Replaceable for tests.</summary>
        internal static Func<List<VBTCValidator>, Task<List<VBTCValidator>>> Reachable = FrostMPCService.ProbeValidatorReachability;
        /// <summary>Tests only: runs the ceremony instead of ExecuteFROSTWithdrawal, given the holders asked and the threshold.</summary>
        internal static Func<List<VBTCValidator>, int, Task<(bool Success, string TxHash, string SignedTxHex, string ErrorMessage, FrostCeremonyOutcome? Ceremony)>>? CeremonyForTests;

        internal static void ForgetWithheld() => HoldersLeftOut.Clear();

        public static async Task RunLoop(CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(3), ct); } catch { return; }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Asked every pass, not once at start: a node may start validating later, and a wallet that is
                    // unlocked after start has no validator address until then. (The loop used to end here for good.)
                    // As a key holder, not only as a validator: a holder that has stopped validating still leads the
                    // signing of its keys' coins (FrostHolderIdentity).
                    var me = VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.Current;
                    // Where the key holders are, kept while they are active: asked for their share after they exit.
                    if (!string.IsNullOrEmpty(me)) VerifiedXCore.Bitcoin.FROST.FrostHolderEndpoints.NoteActiveHolders();
                    // A holder that has left says where it is now, and where the others that left said they are is asked:
                    // apart from this loop, which signs without waiting for it.
                    if (!string.IsNullOrEmpty(me)) VerifiedXCore.Bitcoin.FROST.FrostHolderEndpoints.KeepFound(me);
                    if (!string.IsNullOrEmpty(me)
                        && (Globals.LastBlock?.Height ?? 0) + 1 >= Globals.BitcoinAttestationRecordHeight
                        && VBTCCancellationVoteService.NodeIsAtNetworkHeight().Ready)
                        await TickAsync(me, Globals.LastBlock!.Height);
                }
                catch (Exception ex) { ErrorLogUtility.LogError($"Withdrawal signer loop: {ex}", "BtcWithdrawalSigner.RunLoop()"); }
                try { await Task.Delay(TimeSpan.FromSeconds(LoopSeconds), ct); } catch { return; }
            }
        }

        /// <summary>One pass over the pinned withdrawals: this signer leads the ones whose turn has come to it. Returns the transactions it led.</summary>
        internal static async Task<List<string>> TickAsync(string me, long tipHeight)
        {
            var led = new List<string>();
            var pinned = new HashSet<string>(StringComparer.Ordinal);
            var rows = WithdrawalsInShort.FixedOldestFirst();
            // Begun where the last pass ran out of its budget, so the rows behind slow ones are reached in turn.
            var resume = _resumeAt == null ? -1 : rows.FindIndex(r => string.Equals(r, _resumeAt, StringComparison.Ordinal));
            if (resume > 0) rows = rows.Skip(resume).Concat(rows.Take(resume)).ToList();
            _resumeAt = null;
            var passStarted = PassClock();
            foreach (var reference in rows)
            {
              // Read with its transactions when its turn comes, one row at a time, and as it stands then.
              var row = BtcAttestStore.Withdrawal(reference);
              if (row == null || row.State != VaultWithdrawalState.Pinned) continue;
              pinned.UnionWith(row.Pins.Where(p => !p.Dead).Select(p => p.Txid));
              // One withdrawal that cannot be led (a fault in its vault's data, a signer that throws) must not stop
              // the ones after it: the rows are taken oldest first, so it would stop them on every pass.
              try
              {
                var pin = row.Pins.LastOrDefault(p => !p.Dead);
                if (pin == null) continue;
                if (row.CancelRequestedAtVfxHeight != null) continue; // its exit's cancel is taken: closed at its turn, never signed (BtcWithdrawals.MaySignExit)
                // After a deep Bitcoin reorganisation a pinned transaction can spend a coin that is not there (yet):
                // it cannot be broadcast until that coin's own transaction has confirmed again.
                // A coin frozen on the signers' word (#171) is still signed for: broadcast, the transaction confirms if the
                // claim was false and fails if it was true (#293).
                if (pin.Inputs.Any(o => BtcAttestStore.Coin(o)?.Status is not (VaultCoinStatus.Pinned or VaultCoinStatus.Frozen))) continue;
                // The holders of the key its coins are under (a vault can have had more than one, plan 8.8).
                var key = BtcVaultKeys.KeyOfCoins(pin.Inputs);
                if (key == null) continue;
                var signers = BtcVaultKeys.Holders(key);
                if (!signers.Contains(me, StringComparer.Ordinal)) continue;
                if (tipHeight < pin.PinnedAtVfxHeight + SettleBlocks + (long)Turn(pin.Txid, me, signers) * TurnBlocks) continue;
                if (VerifiedXCore.Services.Finality.BitcoinActRefusal(pin.PinnedAtVfxHeight) != null) continue;

                // Led by this node a moment ago: give Bitcoin's relay and the other signers time before trying again.
                if (Attempts.TryGetValue(pin.Txid, out var last) && DateTime.UtcNow - last.At < TimeSpan.FromMinutes(last.Broadcast ? 30 : 3))
                    continue;
                // Held signed (this node's own copy, or one a host shows whose every input verifies): sent again to every
                // host, with no ceremony. A host's word that Bitcoin has the transaction is not asked for: it proves
                // nothing, and the unsigned pinned transaction has the same txid. With no signed copy, this node leads.
                // The rows are led one after another: a run that does not end would keep every row after it from being led.
                var deadline = LeadDeadline(pin.Inputs.Count);
                // A run is begun only within what is left of the pass's budget: the first run of the pass is cut to it (but
                // not begun with less than one input's time, or its own if shorter), and a later run that would outlast it
                // is not begun. A row not reached is where the next pass begins, so it comes first then.
                bool NotLedWithin(TimeSpan left) => left <= TimeSpan.Zero || left < Min(deadline, LeadDeadline(1)) || (led.Count > 0 && deadline > left);
                string? copy = SignedCopies.TryGetValue(pin.Txid, out var held) ? held : null;
                // Asking the hosts for a signed copy and sending one again count toward the budget too, and each is waited
                // for no longer than what is left of it. A row that would not be led this pass is not asked about.
                var left = PassLeadBudget - (PassClock() - passStarted);
                if (copy == null ? NotLedWithin(left) : left <= TimeSpan.Zero)
                {
                    _resumeAt ??= row.Ref;
                    continue;
                }
                if (copy == null)
                {
                    var asked = await WithinAsync(SignedCopyOnBitcoin(pin), left);
                    if (!asked.Ended)
                    {
                        _resumeAt ??= row.Ref;
                        continue;
                    }
                    copy = asked.Value?.ToHex();
                }
                if (copy != null)
                {
                    SignedCopies[pin.Txid] = copy;
                    left = PassLeadBudget - (PassClock() - passStarted);
                    if (left <= TimeSpan.Zero)
                    {
                        _resumeAt ??= row.Ref; // sent first in the next pass
                        continue;
                    }
                    var txid = pin.Txid;
                    var sending = SendAgain(NBitcoin.Transaction.Parse(copy, Globals.BTCNetwork));
                    var sent = await WithinAsync(sending, left);
                    if (!sent.Ended)
                    {
                        // Its outcome is noted when it ends; the next pass begins here.
                        _ = sending.ContinueWith(t => { if (t.IsCompletedSuccessfully) Attempts[txid] = (DateTime.UtcNow, t.Result.Success); }, TaskScheduler.Default);
                        _resumeAt ??= row.Ref;
                        continue;
                    }
                    Attempts[pin.Txid] = (DateTime.UtcNow, sent.Value.Success);
                    if (!sent.Value.Success)
                        LogUtility.Log($"Withdrawal {row.RequestHash} on {row.SmartContractUID}: the signed pinned transaction {pin.Txid} was sent again and no host took it ({sent.Value.ErrorMessage}).", "BtcWithdrawalSigner.TickAsync()");
                    continue;
                }

                var remaining = PassLeadBudget - (PassClock() - passStarted);
                if (NotLedWithin(remaining))
                {
                    _resumeAt ??= row.Ref;
                    continue;
                }
                if (deadline > remaining) deadline = remaining;
                var lead = new CancellationTokenSource(deadline);
                bool ok;
                string detail;
                FrostMPCService.RunDeadline.Value = lead.Token;
                try
                {
                    var run = SignAndBroadcast(row, pin);
                    if (await Task.WhenAny(run, Task.Delay(Timeout.InfiniteTimeSpan, lead.Token)) == run)
                    {
                        (ok, detail) = await run;
                        lead.Dispose();
                    }
                    else
                    {
                        // The run sees its deadline and ends on its own; nothing waits for it.
                        _ = run.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        (ok, detail) = (false, $"not finished within {deadline.TotalSeconds:0} seconds for {pin.Inputs.Count} input(s); given up so that the withdrawals after it are led");
                    }
                }
                finally { FrostMPCService.RunDeadline.Value = default; }
                Attempts[pin.Txid] = (DateTime.UtcNow, ok);
                led.Add(pin.Txid);
                if (ok)
                    LogUtility.Log($"Withdrawal {row.RequestHash} on {row.SmartContractUID}: pinned Bitcoin transaction {pin.Txid} signed and broadcast by this validator.", "BtcWithdrawalSigner.TickAsync()");
                else
                    ErrorLogUtility.LogError($"Withdrawal {row.RequestHash} on {row.SmartContractUID}: signing the pinned transaction {pin.Txid} did not complete: {detail}", "BtcWithdrawalSigner.TickAsync()");
              }
              catch (Exception ex)
              {
                ErrorLogUtility.LogError($"Withdrawal {row.RequestHash} on {row.SmartContractUID} could not be led by this validator: {ex.Message}", "BtcWithdrawalSigner.TickAsync()");
              }
            }
            foreach (var old in Attempts.Where(a => DateTime.UtcNow - a.Value.At > TimeSpan.FromHours(6)).ToList())
                Attempts.TryRemove(old.Key, out _);
            foreach (var settled in SignedCopies.Keys.Where(txid => !pinned.Contains(txid)).ToList())
                SignedCopies.TryRemove(settled, out _);
            return led;
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        /// <summary>The task's result when it ends within <paramref name="left"/>; else not ended, and the task is left to end on its own.</summary>
        private static async Task<(bool Ended, T? Value)> WithinAsync<T>(Task<T> task, TimeSpan left)
        {
            using var waited = new CancellationTokenSource();
            if (await Task.WhenAny(task, Task.Delay(left, waited.Token)) != task)
            {
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return (false, default);
            }
            waited.Cancel();
            return (true, await task);
        }

        /// <summary>Asks each distinct host for the pinned transaction and takes the first copy every input of which verifies.</summary>
        private static async Task<NBitcoin.Transaction?> SignedCopyFromHostsAsync(VaultPin pin)
        {
            var spent = SpentByPin(pin);
            if (spent == null) return null;
            // Every configured host, not only those the pool rates healthy: hosts reporting a high tip would otherwise
            // leave only themselves on the list.
            // All asked at once, and the first valid copy taken: a host that does not answer costs one timeout per pass,
            // not one per host. Two ports of one host are one host.
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var asking = (Globals.ClientSettings ?? new List<ClientSettings>())
                .Where(server => hosts.Add((server.Host ?? "").Trim()))
                .Select(server => FetchRawTx(server, pin.Txid)).ToList();
            while (asking.Count > 0)
            {
                var answered = await Task.WhenAny(asking);
                asking.Remove(answered);
                string? hex;
                try { hex = await answered; }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Asking an Electrum host for the pinned transaction {pin.Txid} failed: {ex.Message}", "BtcWithdrawalSigner.SignedCopyFromHostsAsync()");
                    continue;
                }
                var copy = ValidlySigned(hex, pin.Txid, spent);
                if (copy != null) return copy;
            }
            return null;
        }

        /// <summary>The outputs a pinned transaction spends as state holds them (value, and the script of the key they are under), by outpoint; null when one is not in state.</summary>
        private static Dictionary<string, NBitcoin.TxOut>? SpentByPin(VaultPin pin)
        {
            var key = BtcVaultKeys.KeyOfCoins(pin.Inputs);
            if (key == null) return null;
            var script = NBitcoin.Script.FromHex(key.ScriptHex);
            var spent = new Dictionary<string, NBitcoin.TxOut>(StringComparer.Ordinal);
            foreach (var outpoint in pin.Inputs)
            {
                var coin = BtcAttestStore.Coin(outpoint);
                if (coin == null) return null;
                spent[outpoint] = new NBitcoin.TxOut(NBitcoin.Money.Satoshis(coin.ValueSats), script);
            }
            return spent;
        }

        /// <summary>
        /// The transaction in <paramref name="hex"/> when it is the pinned one (its txid) and every input carries a valid
        /// signature over the pinned coins; else null. The txid alone does not cover the signatures.
        /// </summary>
        private static NBitcoin.Transaction? ValidlySigned(string? hex, string txid, Dictionary<string, NBitcoin.TxOut> spent)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;
            NBitcoin.Transaction tx;
            try { tx = NBitcoin.Transaction.Parse(hex, Globals.BTCNetwork); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"A copy of the pinned transaction {txid} from an Electrum host could not be read: {ex.Message}", "BtcWithdrawalSigner.ValidlySigned()");
                return null;
            }
            if (!string.Equals(tx.GetHash().ToString(), txid, StringComparison.OrdinalIgnoreCase)) return null;
            var outputs = new NBitcoin.TxOut[tx.Inputs.Count];
            for (var i = 0; i < tx.Inputs.Count; i++)
                if (!spent.TryGetValue(BtcAttestStore.OutpointKey(tx.Inputs[i].PrevOut.Hash.ToString(), tx.Inputs[i].PrevOut.N), out outputs[i]!))
                    return null;
            var validator = tx.CreateValidator(outputs);
            for (var i = 0; i < tx.Inputs.Count; i++)
                if (validator.ValidateInput(i).Error != null) return null;
            return tx;
        }

        /// <summary>Tests only: whether this node holds the pinned transaction signed.</summary>
        internal static bool HoldsSignedCopy(string txid) => SignedCopies.ContainsKey(txid);

        /// <summary>Tests only.</summary>
        internal static void ForgetSignedCopies() => SignedCopies.Clear();

        /// <summary>
        /// The validators that hold the shares of the key a UID names (the participants of its key ceremony): a vault's
        /// UID names its first key, a later key is named by its own UID (plan 8.8).
        /// </summary>
        public static List<string> SignersOf(string uid)
        {
            var key = BtcVaultKeys.KeyRow(uid);
            if (key != null) return BtcVaultKeys.Holders(key);
            return VBTCChainView.GetVault(uid)?.Feature.ValidatorAddressesSnapshot?.Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal).ToList()
                ?? new List<string>();
        }

        /// <summary>
        /// A signer's place in line for one transaction: 0 starts at once, 1 after one turn, and so on. The order is the
        /// signers sorted by a hash of the transaction id and their address, so it differs for every withdrawal and
        /// nobody is first every time.
        /// </summary>
        public static int Turn(string txid, string signer, IReadOnlyCollection<string> signers) => Order(txid, signers).IndexOf(signer);

        /// <summary>The signers in their line for one transaction (<see cref="Turn"/>), sorted once.</summary>
        public static List<string> Order(string txid, IReadOnlyCollection<string> signers)
        {
            string Key(string address) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(txid + "|" + address)));
            return signers.OrderBy(Key, StringComparer.Ordinal).ToList();
        }

        internal static void ForgetAttempts() => Attempts.Clear();

        private static async Task<(bool Ok, string Detail)> SignAndBroadcastWithFrostAsync(VaultWithdrawalRow row, VaultPin pin)
        {
            var vault = VBTCChainView.GetVault(row.SmartContractUID);
            // The key the pinned coins are under: its address, its holders, the UID its shares are filed under.
            var script = BtcVaultKeys.KeyOfCoins(pin.Inputs);
            if (vault == null || script == null) return (false, "the vault, or the one key its coins are under, is not in state");

            // What the ceremony is told it is signing for. The transaction itself is the pinned one either way.
            string reference, destination;
            decimal amount;
            long feeRate;
            if (row.IsSweep)
            {
                reference = row.Ref;
                destination = BtcAttestStore.ScriptRow(row.DestinationScriptHex)?.DepositAddress ?? "";
                amount = pin.DestinationSats / BtcAttestBalance.SatsPerBtc;
                feeRate = pin.FeeRate > 0 ? pin.FeeRate : row.FeeRate;
            }
            else if (row.IsBridgeExit)
            {
                var exit = VBTCBridgeBtcExitState.GetByBurnHash(row.ExitBurnHash ?? "");
                if (exit == null) return (false, "the bridge exit is not in state");
                reference = BtcWithdrawals.ExitSigningReference(exit, row.SmartContractUID);
                destination = exit.BtcDestination;
                amount = row.AmountSats / BtcAttestBalance.SatsPerBtc;
                feeRate = row.FeeRate;
            }
            else
            {
                var request = VBTCWithdrawalRequest.GetByTransactionHash(row.RequestHash, row.SmartContractUID);
                if (request == null) return (false, "the withdrawal request is not in state");
                reference = row.RequestHash;
                destination = request.BTCDestination;
                amount = request.Amount;
                feeRate = request.FeeRate;
            }

            // The coins exactly as state holds them: the signers check every sighash against these.
            var coins = new List<PinnedWithdrawalCoin>();
            foreach (var outpoint in pin.Inputs)
            {
                var coin = BtcAttestStore.Coin(outpoint);
                if (coin == null) return (false, $"coin {outpoint} is not in state");
                var split = outpoint.IndexOf(':');
                coins.Add(new PinnedWithdrawalCoin
                {
                    TxId = outpoint.Substring(0, split), Vout = uint.Parse(outpoint.Substring(split + 1)),
                    ValueSats = (ulong)coin.ValueSats, ScriptPubKeyHex = script.ScriptHex,
                });
            }

            var snapshot = BtcVaultKeys.Holders(script);
            var registered = VBTCValidatorRegistry.GetActiveValidators().Where(v => snapshot.Contains(v.ValidatorAddress, StringComparer.Ordinal)).ToList();
            // A holder that has exited (the reason a key is replaced) may still run and still hold its share; it is asked
            // at the address this node last knew for it, kept beyond the in-memory list (FrostHolderEndpoints). Sweeps of
            // a replaced key depend on exactly these.
            VerifiedXCore.Bitcoin.FROST.FrostHolderEndpoints.Note(registered);
            registered.AddRange(VerifiedXCore.Bitcoin.FROST.FrostHolderEndpoints.OfInactive(snapshot, registered));
            var reachable = await Reachable(registered);
            if (reachable.Count == 0) return (false, $"none of the key's {snapshot.Count} signers is reachable");
            // Holders that kept this node's last ceremonies from ending, for whatever transaction, are left out while the
            // rest still meet the key's threshold: asked again, one such holder failed every attempt.
            var needed = BtcVaultKeys.MinSigners(script);
            var me = VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.Current;
            var keyUid = BtcVaultKeys.KeyUidOf(script);
            var signers = HoldersLeftOut.ToAsk(keyUid, reachable, needed, me);
            // A key signs with a number of its holders fixed when it was made, however long ago it last signed: with
            // fewer reachable nothing can be signed, and no ceremony is led.
            if (signers.Count < needed) return (false, $"{signers.Count} of the key's {snapshot.Count} signers are reachable, and it signs with {needed}");
            // The ceremony counts the holders the key signs with; the share it is given is never lowered for time passed.
            var tip = Globals.LastBlock?.Height ?? 0;
            var threshold = VBTCThresholdCalculator.CalculateAdjustedThreshold(snapshot.Count, signers.Count, tip, tip);

            // The holders that committed and gave no share, gave one that does not verify, or gave no commitment: named as
            // each of the run's sessions ends. A run that goes on without them and signs, or that is given up at its
            // deadline, names them too: the next transaction's run would lose a session to each of them again.
            void NoteSession(FrostCeremonyOutcome session) => HoldersLeftOut.Note(
                session.Withholders.Concat(session.InvalidShareHolders).Concat(session.UnreadableCommitmentHolders), reachable, needed, me, session.UnavailableHolders);

            var result = CeremonyForTests != null
                ? await CeremonyForTests(signers, threshold)
                : await BitcoinTransactionService.ExecuteFROSTWithdrawal(
                    script.DepositAddress, destination, amount, feeRate, keyUid, signers, threshold,
                    broadcast: true, coordinatorAddress: me, withdrawalRequestHash: reference,
                    pinnedUnsignedTxHex: pin.TxHex, pinnedCoins: coins, onSession: NoteSession);
            if (CeremonyForTests != null && result.Ceremony != null) NoteSession(result.Ceremony);
            // One that had not answered when the ceremony went on without it, in an attempt that then failed for another
            // reason, is left out of this key's next attempts. When a holder is named for its share, the slow ones are
            // asked again: left out with it, they could leave fewer than the key signs with.
            if (!result.Success && result.Ceremony?.SlowHolders.Count > 0
                && result.Ceremony.FailureCode != FrostCeremonyFailureCode.Round2SharesWithheld
                && result.Ceremony.FailureCode != FrostCeremonyFailureCode.Round2InvalidShares)
                HoldersLeftOut.NoteSlow(keyUid, result.Ceremony.SlowHolders, reachable, needed, me);
            // So is one that answered late on two of the run's inputs (FrostCeremonyOutcome.LateHolders).
            if (!result.Success && result.Ceremony?.LateHolders.Count > 0)
                HoldersLeftOut.NoteSlow(keyUid, result.Ceremony.LateHolders, reachable, needed, me);
            // Signed, whether or not its broadcast went through: kept, so that it is sent again with no new ceremony.
            var spent = string.IsNullOrEmpty(result.SignedTxHex) ? null : SpentByPin(pin);
            if (spent != null && ValidlySigned(result.SignedTxHex, pin.Txid, spent) != null)
                SignedCopies[pin.Txid] = result.SignedTxHex;
            if (!result.Success) return (false, result.ErrorMessage);
            return string.Equals(result.TxHash, pin.Txid, StringComparison.OrdinalIgnoreCase)
                ? (true, result.TxHash)
                : (false, $"the signed transaction is {result.TxHash}, not the pinned {pin.Txid}");
        }
    }
}
