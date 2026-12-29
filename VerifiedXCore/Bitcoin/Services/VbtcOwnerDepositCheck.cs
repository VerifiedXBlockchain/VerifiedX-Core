using VerifiedXCore.Bitcoin.ElectrumX;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>Why a transaction is being validated, as far as the Electrum deposit check is concerned.</summary>
    public enum ElectrumCheckMode
    {
        /// <summary>This node's own wallet/API is creating or sending it (the default).</summary>
        LocalSubmit,
        /// <summary>Received from a peer for the mempool.</summary>
        PeerAdmission,
        /// <summary>Picked from the mempool for a block this node is building.</summary>
        BlockProposal,
    }

    /// <summary>
    /// Ambient validation mode for the current call chain. Receiving and block-building code enters a mode around
    /// VerifyTX and the same-block debit guard; everything else validates as <see cref="ElectrumCheckMode.LocalSubmit"/>.
    /// Ambient rather than a parameter because the checks sit several calls deep (and inside the synchronous debit
    /// guard) on paths shared with block validation.
    /// </summary>
    public static class ElectrumCheckScope
    {
        private static readonly AsyncLocal<ElectrumCheckMode?> _mode = new();
        private static readonly AsyncLocal<LookupAllowance?> _lookups = new();

        public static ElectrumCheckMode Current => _mode.Value ?? ElectrumCheckMode.LocalSubmit;

        /// <summary>What the checks made in this scope may together read about completed withdrawals' Bitcoin transactions; null outside one.</summary>
        internal static LookupAllowance? Lookups => _lookups.Value is { Over: false } open ? open : null;

        public static IDisposable Enter(ElectrumCheckMode mode)
        {
            var previous = (_mode.Value, _lookups.Value);
            var pass = LookupAllowance.OfAPass(fillsABlock: mode == ElectrumCheckMode.BlockProposal);
            (_mode.Value, _lookups.Value) = (mode, pass);
            return new Restore(previous, pass);
        }

        /// <summary>
        /// Validators and casters enforce the owner deposit check. A plain node relaying a peer's transaction does
        /// not ask Electrum: it cannot enforce anything, and a failed lookup there only dropped valid transactions.
        /// </summary>
        public static bool ThisNodeValidates => !string.IsNullOrEmpty(Globals.ValidatorAddress) || Globals.IsBlockCaster;

        public static bool MayQueryElectrum => !(Current == ElectrumCheckMode.PeerAdmission && !ThisNodeValidates);

        private sealed class Restore : IDisposable
        {
            private readonly (ElectrumCheckMode? Mode, LookupAllowance? Lookups) _previous;
            private readonly LookupAllowance _pass;
            public Restore((ElectrumCheckMode?, LookupAllowance?) previous, LookupAllowance pass) => (_previous, _pass) = (previous, pass);
            public void Dispose()
            {
                _pass.Over = true;
                (_mode.Value, _lookups.Value) = _previous;
            }
        }
    }

    public enum OwnerDepositStatus
    {
        /// <summary>DepositBalance is a real answer (or zero because no deposit is needed or there is no deposit address).</summary>
        Checked,
        /// <summary>Block validation: Electrum is never asked for mined transactions; the caller keeps its block rules.</summary>
        NotQueried,
        /// <summary>Not enforced here (a relaying node, or a validator admitting a peer's transaction while no server answers).</summary>
        Trusted,
        /// <summary>No server answered; the transaction must not be accepted or proposed on an unverified deposit.</summary>
        Unverifiable,
        /// <summary>
        /// DepositBalance is the vault's Bitcoin as the chain has attested it (a vault created from the recording
        /// height on). The same figure on every node and in every mode, block validation included.
        /// </summary>
        Attested,
    }

    public readonly record struct OwnerDepositCheck(OwnerDepositStatus Status, decimal DepositBalance);

    /// <summary>
    /// The history of a vault's deposit address for one look at the vault, asked for only when it is needed. The balance of the
    /// same look goes with it: a withdrawal counts as gone from the vault exactly when the balance is without it, so the two
    /// are from one server and the balance was asked for later (<see cref="Of"/>). While a block is filled, one look serves all of the
    /// vault's transactions.
    /// </summary>
    public sealed class VaultHistory
    {
        private readonly string? _address;
        private readonly bool _bypassCache;
        private readonly string[] _exclude;
        private Task<DepositHistory?>? _asked;
        private (IReadOnlyDictionary<string, BalancesFrom>? Of, Task<DepositBalanceAnswer> Asked)? _balance;

        /// <param name="exclude">Labels of servers not to ask.</param>
        public VaultHistory(string? address, bool bypassCache = false, params string[] exclude) => (_address, _bypassCache, _exclude) = (address, bypassCache, exclude);

        public Task<DepositHistory?> GetAsync(LookupAllowance? allowance = null) => _asked ??= DepositBalanceLookup.GetHistoryAsync(_address, _bypassCache, allowance, _exclude);

        /// <summary>How often servers had said their last block when this look began. All it goes by was said since, or was kept until then: it holds for a server that was not put back since.</summary>
        internal long PutBacks { get; } = CompletedWithdrawalConfirmation.PutBacks;

        /// <summary>The history a server gave for this look. Null when none was needed, or none was given.</summary>
        public DepositHistory? Used => _asked is { IsCompletedSuccessfully: true } asked && asked.Result is { Server.Length: > 0 } given ? given : null;

        /// <summary>Asks one server alone for the history, which is that of this look then if it has all of these in blocks. False when it is not.</summary>
        internal async Task<bool> AskAsync(ClientSettings server, IEnumerable<string> txids, LookupAllowance? allowance)
        {
            var others = Globals.ClientSettings.Select(s => s.Label).Where(l => l != server.Label);
            var given = await DepositBalanceLookup.GetHistoryAsync(_address, _bypassCache, allowance, _exclude.Concat(others).ToArray()).ConfigureAwait(false);
            if (given is not { Server.Length: > 0 })
                return false;
            var missing = txids.Where(t => given.Heights.GetValueOrDefault(t) < 1).ToList();
            foreach (var txid in missing) CompletedWithdrawalConfirmation.Found(given.Server, txid, given.AtUtc, 0, 0, PutBacks);
            if (missing.Count > 0)
                return false;
            _asked = Task.FromResult<DepositHistory?>(given);
            return true;
        }

        /// <summary>The servers this look may ask, best first.</summary>
        internal List<ClientSettings> Servers() => ElectrumServerPool.GetCandidates().Where(s => !_exclude.Contains(s.Label)).ToList();

        /// <summary>
        /// The servers, by label, with those of their balances that are without the withdrawals that count as gone from the vault: only one of
        /// them can be the balance. A server that is behind has the coins still in it. Null when nothing counts as gone and no history was given.
        /// </summary>
        public IReadOnlyDictionary<string, BalancesFrom>? Of { get; set; }

        /// <summary>The balance that goes with what counts as gone (asked for again when the one there is does not).</summary>
        /// <param name="excludeServer">Label of a server not to ask.</param>
        /// <param name="allowance">What a question to a server counts in; null when it does not count.</param>
        public Task<DepositBalanceAnswer> BalanceAsync(string? excludeServer, LookupAllowance? allowance)
        {
            if (_balance is { } given && GoesWith(given.Of, given.Asked))
                return given.Asked;
            var asked = DepositBalanceLookup.GetConfirmedBalanceAsync(_address!, _bypassCache, excludeServer, Of, allowance);
            _balance = (Of, asked);
            return asked;
        }

        private bool GoesWith(IReadOnlyDictionary<string, BalancesFrom>? of, Task<DepositBalanceAnswer> asked) =>
            Of == null || (asked is { IsCompletedSuccessfully: true, Result: { Answered: true, Server: { } server, AtUtc: var at, Tip: var tip } }
                ? Of.TryGetValue(server, out var from) && from.Has(at, tip)
                : of != null && Of.Keys.All(of.ContainsKey)); // none of them gave one

        /// <summary>The completed withdrawals counted as still in the vault that may have left it (<see cref="CompletedWithdrawalConfirmation.BtcTxFacts.MayHaveLeft"/>), in BTC.</summary>
        public decimal MayHaveLeft { get; set; }
    }

    /// <summary>
    /// A vault's Bitcoin (<paramref name="Balance"/>), the completed withdrawals that count as still in it (<paramref name="NotCounted"/>), and
    /// what of those may have left it. With <paramref name="OfItsServer"/> these are so by what the server of the balance said, and go with no other's.
    /// </summary>
    public readonly record struct DepositReading(DepositBalanceAnswer Balance, decimal NotCounted, bool OfItsServer, decimal MayHaveLeft = 0M)
    {
        /// <summary>What there is in any case.</summary>
        public decimal Btc => Balance.ConfirmedBtc - NotCounted;
        /// <summary>What there is if all that may have left the vault has.</summary>
        public decimal MostBtc => Btc + MayHaveLeft;
    }

    /// <summary>
    /// The vBTC V2 owner deposit check shared by every owner-debit validation. An owner's balance is its deposit
    /// address's confirmed BTC plus its owner ledger; block validation trusts the block producer for the deposit part,
    /// so mempool admission and block proposal on validators are where it is enforced.
    ///
    /// Outcomes by mode when a deposit is needed:
    ///   block validation              -> NotQueried (unchanged block rules)
    ///   plain node relaying           -> Trusted, no query
    ///   validator admitting, no answer -> Trusted (block proposal checks again)
    ///   local submit / proposal, no answer -> Unverifiable ("could not verify, please retry"; proposal keeps it in the mempool)
    ///   a shortfall                   -> double-checked on a second server before it counts (with one alone: by a balance
    ///                                    asked for in this check), and no answer when it is one only without a withdrawal
    ///                                    that may have left the vault
    /// </summary>
    public static class VbtcOwnerDeposit
    {
        public const string UnverifiableReason = "Could not verify the vBTC deposit balance: no Bitcoin (Electrum) server answered, or a withdrawal from the vault may just have confirmed. Please retry in a minute.";

        public static bool IsUnverifiable(string? reason) => reason != null && reason.StartsWith(UnverifiableReason, StringComparison.Ordinal);

        /// <summary>
        /// Whether an owner's shortfall found during block validation is left to the block's producer. That was the
        /// rule for every vault, because the deposit was an Electrum answer and block validation cannot ask Electrum.
        /// For a vault whose Bitcoin is attested there is nothing to leave to anyone: the shortfall is a fact of state
        /// and the transaction is refused in the block as it is at admission.
        /// </summary>
        public static bool LeftToTheProducer(OwnerDepositCheck deposit, bool blockVerify) =>
            blockVerify && deposit.Status != OwnerDepositStatus.Attested;

        /// <param name="resolveDepositAddress">The vault's Bitcoin deposit address; called only when a query is needed
        /// (it may decompile the contract).</param>
        /// <param name="neededFromDeposit">What the deposit must cover once the owner ledger is counted (amount minus ledger).</param>
        /// <param name="blockDownloads">Block sync: Electrum is not asked.</param>
        /// <param name="blockVerify">Block validation: Electrum is not asked.</param>
        /// <param name="scUID">The contract, so that Completed withdrawals whose Bitcoin transaction has not confirmed are
        /// taken out of the deposit (fund-loss audit item 8); null skips that step.</param>
        /// <param name="currentHeight">The height the owner ledger was computed at (which Completed rows it counted).</param>
        public static async Task<OwnerDepositCheck> CheckAsync(Func<string?> resolveDepositAddress, decimal neededFromDeposit, bool blockDownloads, bool blockVerify,
            string? scUID = null, long currentHeight = 0)
        {
            // A vault the chain watches: its deposit is in state. No mode, no Electrum, no exception for blocks.
            if (Attestation.BtcAttestBalance.IsAttestedVault(scUID))
                return new OwnerDepositCheck(OwnerDepositStatus.Attested, Attestation.BtcAttestBalance.DepositBtc(scUID!));

            if (blockDownloads || blockVerify)
                return new OwnerDepositCheck(OwnerDepositStatus.NotQueried, 0M);

            // The ledger alone covers it: deposits are never negative.
            if (neededFromDeposit <= 0M)
                return new OwnerDepositCheck(OwnerDepositStatus.Checked, 0M);

            var mode = ElectrumCheckScope.Current;
            if (!ElectrumCheckScope.MayQueryElectrum)
                return new OwnerDepositCheck(OwnerDepositStatus.Trusted, 0M);

            var depositAddress = resolveDepositAddress();
            if (string.IsNullOrEmpty(depositAddress))
                return new OwnerDepositCheck(OwnerDepositStatus.Checked, 0M);

            var began = VerifiedXCore.Utilities.RunningTime.UtcNow;
            var first = await ReadAsync(scUID, currentHeight, depositAddress);
            if (!first.Balance.Answered)
                return NoAnswer(mode);

            if (first.Btc >= neededFromDeposit)
                return new OwnerDepositCheck(OwnerDepositStatus.Checked, first.Btc);

            // A shortfall counts only once a second server agrees: a lagging server under-reports. The higher answer
            // wins. With no other server configured, the one answer stands.
            var second = await ReadAsync(scUID, currentHeight, depositAddress, secondTo: first);
            if (second.Balance.NoOtherServer && first.Balance.AtUtc < began)
            {
                // It was remembered, and a deposit can have come since: the server is asked anew.
                first = await ReadAsync(scUID, currentHeight, depositAddress, anew: true);
                if (!first.Balance.Answered)
                    return NoAnswer(mode);
            }
            if (!second.Balance.Answered && !second.Balance.NoOtherServer)
                return NoAnswer(mode);
            // The look that left the first server out for its history can have the balance from it all the same: that is no second opinion.
            if (second.Balance.Answered && second.Balance.Server == first.Balance.Server)
                return NoAnswer(mode);
            var there = second.Balance.Answered ? Math.Max(first.Btc, second.Btc) : first.Btc;
            // Too little, but enough if a withdrawal that counts as still in the vault has left it: that is no shortfall yet.
            var most = Math.Max(first.MostBtc, second.MostBtc);
            return there < neededFromDeposit && most >= neededFromDeposit
                ? NoAnswer(mode)
                : new OwnerDepositCheck(OwnerDepositStatus.Checked, there);
        }

        private const int MostTries = 3;

        /// <summary>
        /// The vault's confirmed Bitcoin with what is still in it of completed withdrawals. Fund-loss audit item 8: the owner
        /// ledger added back every Completed withdrawal, but one whose Bitcoin transaction has not confirmed - or (re-audit)
        /// whose named transaction is not the withdrawal's - is still in the confirmed deposit, so the deposit must cover
        /// it too. Not answered when either is unknown.
        /// </summary>
        /// <param name="scUID">The contract; null leaves the withdrawals out.</param>
        /// <param name="share">For a pass over vaults: its share, in which the waits for a Bitcoin server do not count.</param>
        /// <param name="secondTo">What one server said, to be judged by another's answer.</param>
        /// <param name="anew">Nothing that is remembered of the vault's balance or history is taken.</param>
        internal static async Task<DepositReading> ReadAsync(string? scUID, long currentHeight, string depositAddress, VBTCChainView.PassShare? share = null, DepositReading? secondTo = null, bool anew = false)
        {
            var first = secondTo?.Balance.Server;
            if (first != null && DepositBalanceLookup.NoneBesides(first))
                return new DepositReading(DepositBalanceAnswer.NoAnswer(noOtherServer: true), 0M, false);
            var not = first == null ? new List<string>() : new List<string> { first };
            var pass = ElectrumCheckScope.Lookups;
            for (var tries = 1; ; tries++)
            {
                VaultHistory NewLook() => new(depositAddress, bypassCache: first != null || anew, not.ToArray());
                var history = pass?.Looks?.GetOrAdd((depositAddress, (anew ? "anew|" : "") + string.Join("|", not)), _ => NewLook()) ?? NewLook();
                var same = secondTo is { OfItsServer: false } ? secondTo : null; // nothing that server said of the vault is in it
                var notCounted = string.IsNullOrEmpty(scUID) ? 0M
                    : same != null ? same.Value.NotCounted
                    : await CompletedWithdrawalConfirmation.NotYetCountedAmountAsync(scUID, currentHeight, depositAddress, share, history);
                if (notCounted == null)
                    return new DepositReading(DepositBalanceAnswer.NoAnswer(), 0M, false);

                // A transaction can wait in the pool for these at no cost to its sender, so what each block asks for them has an end.
                var mayHaveLeft = same?.MayHaveLeft ?? history.MayHaveLeft;
                var counts = first != null || anew || mayHaveLeft > 0M;
                var asked = history.BalanceAsync(first, counts ? LookupAllowance.OfACheck(pass, depositAddress) : null);
                var balance = await (share?.NotCounting(asked) ?? asked);
                // In that of a server that was put back meanwhile are the coins again that count as gone.
                var putBack = history.Of != null && balance.Server is { } server && CompletedWithdrawalConfirmation.PutBackSince(server, history.PutBacks, history.Of.GetValueOrDefault(server).Height) ? server : null;
                if (putBack != null)
                    balance = DepositBalanceAnswer.NoAnswer();
                if (anew && balance.Answered && pass?.Looks is { } looks)
                    looks[(depositAddress, "")] = history; // what comes after it in this pass goes by it, not by the old one
                if (mayHaveLeft > 0M && balance.Answered && history.Used is { } used && DepositBalanceLookup.IsSteady(depositAddress, balance, used))
                    mayHaveLeft = 0M;
                if (balance.Answered || same != null || history.Of == null || tries == MostTries)
                    return new DepositReading(balance, notCounted.Value, same == null && history.Of != null, mayHaveLeft);
                not.AddRange(putBack != null ? new[] { putBack } : history.Of.Keys); // they give no balance that goes with it: another is asked for both
            }
        }

        private static OwnerDepositCheck NoAnswer(ElectrumCheckMode mode)
        {
            return mode == ElectrumCheckMode.PeerAdmission
                ? new OwnerDepositCheck(OwnerDepositStatus.Trusted, 0M)
                : new OwnerDepositCheck(OwnerDepositStatus.Unverifiable, 0M);
        }
    }
}
