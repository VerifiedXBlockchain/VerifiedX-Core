using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Whether the chain's reports of Bitcoin are late, as far as this node can tell, for the wallet to say. What the chain holds
    /// (<see cref="BtcVaultView"/>) is the same on every node and says nothing of what Bitcoin holds beyond it. This compares the two: the last reported
    /// block with the last Bitcoin block this node knows of, its own as a validator, else an Electrum server's. So it is this node's view, given
    /// beside the chain's answer and never in it. Nothing acts on it, and no answer waits for a server: it is made from what was last heard.
    /// It is about the blocks above the last reported one. A deposit from before its vault was registered, in a block reported by then, is credited by a report of that
    /// vault's own: whether that one is late is not told here.
    /// </summary>
    public static class BtcReportDelay
    {
        /// <summary>Bitcoin blocks (about four hours) for which a report must have been possible before it is called late.</summary>
        public const int LateBlocks = 24;

        public const string NoDelaySeen = "NoDelaySeen", Delayed = "Delayed", CannotVerify = "CannotVerify", Checking = "Checking";

        /// <summary>Transactions named in one answer at most, the earliest first, and those looked at for them.</summary>
        internal const int MostNamed = 20, MostLookedAt = 100;
        /// <summary>The newest keys of a vault whose addresses are looked up, and the addresses looked up for one answer.</summary>
        internal const int KeysOfAVault = 10, MostAddresses = 100;

        /// <summary>A last block heard of longer ago than this tells nothing of Bitcoin's progress now.</summary>
        internal static readonly TimeSpan SourceGoodFor = TimeSpan.FromMinutes(30);
        /// <summary>As long as a report takes to be late.</summary>
        private static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(10 * LateBlocks);

        /// <summary>A transaction Bitcoin has confirmed and no report covers.</summary>
        public sealed class Waiting
        {
            /// <summary>Deposit, Withdrawal, BridgeExit or Sweep; Transaction for one that gave the vault no coin and is no payment the chain has fixed.</summary>
            public string Kind { get; init; } = "";
            public string SmartContractUID { get; init; } = "";
            public string BitcoinTxid { get; init; } = "";
            public long BitcoinBlockHeight { get; init; }
            public string? WithdrawalRequestHash { get; init; }
            public string? BaseBurnTxHash { get; init; }
        }

        public sealed class Answer
        {
            public string View { get; init; } = "This node's own view of Bitcoin, not a record of the chain: another node can answer differently.";
            /// <summary><see cref="NoDelaySeen"/>, <see cref="Delayed"/>, <see cref="CannotVerify"/>, or <see cref="Checking"/> while a server is still being asked.</summary>
            public string Status { get; internal set; } = NoDelaySeen;
            /// <summary>What to show the user; null when there is nothing to warn of.</summary>
            public string? Warning { get; internal set; }
            /// <summary>Why it cannot be verified, or what is late.</summary>
            public string? Reason { get; internal set; }
            /// <summary>Every Bitcoin block up to this one is covered by a verified report.</summary>
            public long LastVerifiedBitcoinHeight { get; init; }
            public long? LastReportVfxHeight { get; init; }
            public long? LastReportTime { get; init; }
            public long? LastReportAgeHours { get; init; }
            /// <summary>Where the Bitcoin height below is from; null when this node knows of none.</summary>
            public string? BitcoinSource { get; init; }
            public long? BitcoinHeight { get; init; }
            /// <summary>How long ago the source named it.</summary>
            public long? BitcoinHeightAgeSeconds { get; init; }
            /// <summary>The time in that block's header.</summary>
            public long? BitcoinBlockTime { get; init; }
            /// <summary>The earliest Bitcoin block a report is late for, and by how many blocks.</summary>
            public long? LateSinceBitcoinHeight { get; internal set; }
            public long? BlocksLate { get; internal set; }
            /// <summary>What of the vault or the withdrawal asked about waits for the late reports, the earliest first.</summary>
            public List<Waiting> WaitingTransactions { get; internal set; } = new();
            public bool MoreWaiting { get; internal set; }
        }

        private enum Of { Network, Vault, Withdrawal, Exit }

        private sealed record Coverage(long Through, long VfxHeight);
        private static volatile Coverage? _covered;

        /// <summary>A report applied in this VFX block took the coverage on to this Bitcoin block. Kept in memory alone, for showing how old the last report is.</summary>
        internal static void NoteCovered(long through, long vfxHeight) => _covered = new(through, vfxHeight);
        internal static void ForgetCoveredForTests() => _covered = null;

        /// <summary>The network's reports. Null while the chain has no view of Bitcoin.</summary>
        public static Answer? Network() => Guarded(() => Look.Take()?.About(Of.Network, Array.Empty<string>(), null));

        /// <summary>The reports a vault's deposits and payments wait for. Null for a vault the chain does not watch.</summary>
        public static Answer? Vault(string? scUID) => VaultsByOneLook()(scUID);

        /// <summary><see cref="Vault"/> for a list of vaults: the chain and the sources are looked at once for all.</summary>
        public static Func<string?, Answer?> VaultsByOneLook()
        {
            var look = new Lazy<Look?>(Look.Take);
            return scUID => Guarded(() => BtcAttestStore.ScriptRowForVault(BtcVaultView.Stored(scUID))?.SmartContractUID is { } vault ? look.Value?.About(Of.Vault, new[] { vault }, null) : null);
        }

        /// <summary>The reports a withdrawal waits for. Null once it is closed, and for one the chain does not hold.</summary>
        public static Answer? Withdrawal(string? scUID, string? requestHash) => Withdrawal(new[] { scUID }, requestHash);

        /// <summary>The same for a withdrawal that several vaults pay, each its part.</summary>
        public static Answer? Withdrawal(IEnumerable<string?> scUIDs, string? requestHash) => Guarded(() =>
        {
            var rows = scUIDs.Select(uid => BtcVaultView.Row(uid, requestHash)).OfType<VaultWithdrawalRow>().Where(IsOpen).DistinctBy(r => r.Ref).ToList();
            return rows.Count == 0 ? null : Look.Take()?.About(Of.Withdrawal, rows.Select(r => r.SmartContractUID).Distinct(StringComparer.Ordinal).ToList(), rows);
        });

        /// <summary>The reports a bridge exit waits for. Null once every part of it is closed, and for one the chain does not pay by itself.</summary>
        public static Answer? Exit(string? baseBurnTxHash) => Guarded(() =>
        {
            var exit = Models.VBTCBridgeBtcExitState.GetByBurnHash(baseBurnTxHash ?? "");
            if (exit == null || !BtcWithdrawals.IsWatchedExit(exit)) return null;
            var parts = BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).Where(IsOpen).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
            return parts.Count == 0 ? null : Look.Take()?.About(Of.Exit, parts.Select(p => p.SmartContractUID).Distinct(StringComparer.Ordinal).ToList(), parts);
        });

        private static bool IsOpen(VaultWithdrawalRow row) => row.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned or VaultWithdrawalState.Held;

        /// <summary>The answer it stands beside is given whatever becomes of this one.</summary>
        private static Answer? Guarded(Func<Answer?> answer)
        {
            try { return answer(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Whether Bitcoin's reports are late could not be told: {ex}", "BtcReportDelay");
                return new Answer { Status = CannotVerify, Warning = "This node can't check Bitcoin progress right now.", Reason = "The check failed on this node; see its error log." };
            }
        }

        /// <summary>One look at the chain's view of Bitcoin and at this node's own.</summary>
        private sealed class Look
        {
            private AttestationMetaRow _meta = null!;
            private (string Name, long Height, long? BlockTime, DateTime AtUtc)? _source;
            private BtcReportService.OwnLook? _own;
            private string? _cannot;
            private long? _reportHeight, _reportTime, _reportAgeHours;

            public static Look? Take()
            {
                if (BtcAttestStore.GetMeta() is not { } meta) return null;
                var look = new Look { _meta = meta };

                // As the report was applied. Since a start with none so far: when the headers that bury the last verified block came, which is with its report, or with the
                // first part of one in parts. (The row of the chain's view itself is written for other things too.)
                look._reportHeight = _covered is { } covered && covered.Through == meta.EventsThroughHeight ? covered.VfxHeight
                    : BtcAttestStore.Db.GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers).FindById(Math.Min(meta.EventsThroughHeight + BtcAttestRules.Depth, meta.TipHeight))?.AttestedAtVfxHeight;
                look._reportTime = look._reportHeight is { } at ? BlockchainData.StoredBlockTimeAt(at) : null;
                look._reportAgeHours = look._reportTime is { } time ? Math.Max(0, TimeUtil.GetTime() - time) / 3600 : null;

                var own = BtcReportService.LastLook;
                var named = ElectrumServerPool.LastTip;
                var ofOwn = own == null ? "this validator has no view of Bitcoin yet" : Unfit(own.BitcoinHeight, own.LastBlockTime, own.AtUtc, meta);
                var ofNamed = named == null ? "no Electrum server has named Bitcoin's last block yet" : Unfit(named.Height, named.BlockTime, named.AtUtc, meta);
                if (own != null && ofOwn == null) (look._own, look._source) = (own, ("this validator's own view of Bitcoin", own.BitcoinHeight, own.LastBlockTime, own.AtUtc));
                else if (named != null) look._source = ($"Electrum server {named.Server}", named.Height, named.BlockTime, named.AtUtc);
                else if (own != null) look._source = ("this validator's own view of Bitcoin", own.BitcoinHeight, own.LastBlockTime, own.AtUtc);

                look._cannot = Behind() ?? (look._own != null ? null : ofNamed == null ? null : named == null && own != null ? ofOwn : ofNamed);
                return look;
            }

            /// <summary>Why this node may not hold the chain's newest blocks, and with them its newest reports; null when it does.</summary>
            private static string? Behind()
            {
                var tip = Globals.LastBlock;
                if (tip == null || tip.Height <= 0 || !Globals.IsChainSynced || Globals.IsResyncing) return "this node is still catching up with the VFX chain";
                if (ForkDetectionService.IsStalled) return "this node's VFX chain is stalled";
                var age = TimeUtil.GetTime() - tip.Timestamp;
                return age > VBTCCancellationVoteService.MAX_TIP_AGE_SECONDS ? $"this node's last VFX block is {age / 60} minutes old" : null;
            }

            /// <summary>Why a source's last block does not tell how far Bitcoin is now; null when it does.</summary>
            private static string? Unfit(long height, long? blockTime, DateTime atUtc, AttestationMetaRow meta)
            {
                if (RunningTime.UtcNow - atUtc > SourceGoodFor) return $"Bitcoin's last block was last heard of {(long)(RunningTime.UtcNow - atUtc).TotalMinutes} minutes ago";
                if (height < meta.TipHeight - ElectrumServerPool.MaxTipLagBlocks) return $"the source's last Bitcoin block ({height}) is below the last one the chain knows ({meta.TipHeight})";
                // (No more than a block each ten seconds since the last one the chain knows: one server alone can name any height.)
                var known = BtcAttestStore.HeaderAt(meta.TipHeight)?.Time;
                if (known is { } from && height - meta.TipHeight > BtcAttestRules.QuietBlocks + Math.Max(0, TimeUtil.GetTime() - from) / 10) return $"the source's last Bitcoin block ({height}) is further on than Bitcoin can be";
                return blockTime is { } time && TimeUtil.GetTime() - time > (long)LateAfter.TotalSeconds ? $"the source's last Bitcoin block ({height}) is {(TimeUtil.GetTime() - time) / 3600} hours old" : null;
            }

            /// <param name="rows">The withdrawal or the exit's parts asked about, open and whole; null for all a vault has.</param>
            public Answer About(Of of, IReadOnlyList<string> vaults, IReadOnlyList<VaultWithdrawalRow>? rows)
            {
                var through = _meta.EventsThroughHeight;
                var answer = new Answer
                {
                    LastVerifiedBitcoinHeight = through, LastReportVfxHeight = _reportHeight, LastReportTime = _reportTime, LastReportAgeHours = _reportAgeHours,
                    BitcoinSource = _source?.Name, BitcoinHeight = _source?.Height, BitcoinBlockTime = _source?.BlockTime,
                    BitcoinHeightAgeSeconds = _source is { } from ? (long)Math.Max(0, (RunningTime.UtcNow - from.AtUtc).TotalSeconds) : null,
                };
                if (_cannot != null) return Cannot(answer, "Bitcoin progress", _cannot);
                if (of == Of.Network && _own is not { Complete: true }) answer.Reason = "This node goes by the regular report and by the vaults it was asked about.";

                // The blocks up to this one could have been reported LateBlocks ago. With none of them above the last verified one, nothing can be late.
                var lateThrough = _source!.Value.Height - BtcAttestRules.Depth - LateBlocks;
                if (lateThrough <= through) return answer;

                var (found, asking, failed, cut) = ListedOf(vaults, through, lateThrough);
                if (cut) answer.Reason = "Only the addresses of these vaults' newest keys were looked up.";
                var due = through + BtcAttestRules.QuietBlocks;
                void Due(long? height) { if (height is { } h && h > through && h < due) due = h; }
                if (_meta.PendingNextPart != 0) Due(_meta.PendingPartBlockHeight);
                Due(_own?.EventBlock);
                // A validator has read the blocks itself. Another node goes by the addresses it has looked up: a vault's own, and for the network those of every vault asked about lately.
                if (_own is not { Complete: true }) Due(of == Of.Network ? VaultAddressLookups.EarliestAbove(through, LateAfter) : found.Count == 0 ? null : found.Min(t => t.Height));

                if (due <= lateThrough)
                {
                    answer.Status = Delayed;
                    answer.LateSinceBitcoinHeight = due;
                    answer.BlocksLate = _source.Value.Height - BtcAttestRules.Depth - due;
                    answer.Reason = $"Bitcoin block {due} could have been reported {answer.BlocksLate} blocks ago.";
                    Name(answer, found.Where(t => t.Height <= _source.Value.Height - BtcAttestRules.Depth), rows);
                    answer.Warning = $"Bitcoin reporting is delayed. {Covers("")} {Affected(of, answer)}";
                }
                else if (_own is not { Complete: true } && failed) Cannot(answer, of == Of.Exit ? "the Bitcoin transactions of this exit's vaults" : "this vault's Bitcoin transactions", "no Bitcoin server that has the latest blocks gave the transactions of the vault's address");
                else if (_own is not { Complete: true } && asking) (answer.Status, answer.Reason) = (Checking, "the vault's Bitcoin transactions are being looked up: ask again in a moment");
                return answer;
            }

            /// <summary>How far the reports go. Before the first one the chain has only the block it began from.</summary>
            private string Covers(string old) => _meta.EventsThroughHeight > _meta.CheckpointHeight ? $"The last verified report covers block {_meta.EventsThroughHeight}{old}."
                : $"No report has been verified yet; the chain's view of Bitcoin begins after block {_meta.EventsThroughHeight}.";

            private Answer Cannot(Answer answer, string what, string why)
            {
                var old = answer.LastReportAgeHours is not { } hours ? "" : hours == 0 ? " and is less than an hour old" : hours == 1 ? " and is 1 hour old" : $" and is {hours} hours old";
                answer.Status = CannotVerify;
                answer.Warning = $"This node can't check {what} right now. {Covers(old)}";
                answer.Reason = char.ToUpperInvariant(why[0]) + why[1..] + ".";
                return answer;
            }

            /// <summary>
            /// The vaults' transactions in blocks above the last verified one, as last looked up; whether an address is still being asked for, or got no answer that
            /// goes as far as the blocks a report is late for; and whether there are more addresses than are looked up.
            /// </summary>
            private static (List<(string Vault, int Height, string Txid, bool Paid)> Found, bool Asking, bool Failed, bool Cut) ListedOf(IReadOnlyList<string> vaults, long through, long lateThrough)
            {
                var found = new List<(string Vault, int Height, string Txid, bool Paid)>();
                var (asking, failed) = (false, false);
                // The newest key of each first: it is where a vault is paid and its change goes.
                var keys = vaults.SelectMany(v => Enumerable.Reverse(BtcAttestStore.ScriptRowsForVault(v)).Select((key, back) => (Vault: v, key.DepositAddress, Back: back))).OrderBy(k => k.Back).ToList();
                var asked = keys.Where(k => k.Back < KeysOfAVault).Take(MostAddresses).ToList();
                foreach (var (vault, address, _) in asked)
                {
                    var listed = VaultAddressLookups.Of(address, through, out var unanswered);
                    if (listed != null) found.AddRange(listed.Transactions.Where(t => t.Height > through).Select(t => (vault, t.Height, t.Txid, t.Paid)));
                    // It goes as far as a report can be late for, and what is in those blocks does not change: it tells that, also when the servers have given no newer one.
                    if (listed?.Through >= lateThrough) continue;
                    if (unanswered || listed != null && RunningTime.UtcNow - listed.AtUtc < VaultAddressLookups.AskAgainAfter) failed = true; // (the latter: of a server that is behind)
                    else asking = true;
                }
                return (found, asking, failed, asked.Count < keys.Count);
            }

            /// <summary>Names those of the transactions that something waits for: a deposit not credited, or a payment of a withdrawal, exit or sweep still open.</summary>
            private void Name(Answer answer, IEnumerable<(string Vault, int Height, string Txid, bool Paid)> transactions, IReadOnlyList<VaultWithdrawalRow>? rows)
            {
                // Of a block reported in parts, what the parts so far hold is credited already.
                var credited = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                bool IsCredited(string vault, string txid)
                {
                    if (!credited.TryGetValue(vault, out var txids))
                        credited[vault] = txids = BtcAttestStore.CoinsOfVaultMadeAbove(vault, _meta.EventsThroughHeight).Where(c => c.Status != VaultCoinStatus.Orphaned).Select(c => c.Outpoint[..c.Outpoint.IndexOf(':')]).ToHashSet(StringComparer.Ordinal);
                    return txids.Contains(txid);
                }

                var lookedAt = 0;
                foreach (var (vault, height, txid, gave) in transactions.OrderByDescending(t => t.Paid).DistinctBy(t => (t.Vault, t.Txid)).OrderBy(t => t.Height).ThenBy(t => t.Txid, StringComparer.Ordinal))
                {
                    if (answer.WaitingTransactions.Count == MostNamed || lookedAt++ == MostLookedAt) { answer.MoreWaiting = true; return; }
                    var paid = rows != null ? rows.Where(r => r.SmartContractUID == vault && r.Pins?.Any(p => p.Txid == txid) == true).ToList() : BtcAttestStore.WithdrawalsPinnedBy(vault, txid);
                    if (paid.Count == 0 && (rows != null || IsCredited(vault, txid))) continue;
                    Waiting Named(string kind, VaultWithdrawalRow? row) => new()
                    {
                        Kind = kind, SmartContractUID = vault, BitcoinTxid = txid, BitcoinBlockHeight = height,
                        WithdrawalRequestHash = row is { IsBridgeExit: false, IsSweep: false } ? row.RequestHash : null, BaseBurnTxHash = row?.ExitBurnHash,
                    };
                    if (paid.Count == 0) answer.WaitingTransactions.Add(Named(gave ? "Deposit" : "Transaction", null));
                    else answer.WaitingTransactions.AddRange(paid.Where(IsOpen).Select(r => Named(r.IsBridgeExit ? "BridgeExit" : r.IsSweep ? "Sweep" : "Withdrawal", r)));
                }
            }

            private static string Affected(Of of, Answer answer)
            {
                var named = answer.WaitingTransactions.Select(w => w.Kind).ToHashSet(StringComparer.Ordinal);
                switch (of)
                {
                    case Of.Withdrawal:
                        return named.Count > 0 ? "Bitcoin has confirmed this withdrawal's transaction. The withdrawal is completed once a report covers it." : "This withdrawal can't be completed until reports go on.";
                    case Of.Exit:
                        return named.Count > 0 ? "Bitcoin has confirmed a transaction of this exit. It is recorded once a report covers it." : "This exit can't be completed until reports go on.";
                    case Of.Vault when named.Count > 0:
                        return string.Join(" ", new[]
                        {
                            named.Contains("Deposit") ? "Your deposit credit is pending." : null,
                            named.Contains("Withdrawal") || named.Contains("BridgeExit") ? "A payment from this vault is not recorded yet." : null,
                            named.Contains("Transaction") ? "A Bitcoin transaction of this vault is not recorded yet." : null,
                            named.Contains("Sweep") ? "A move of this vault's coins to its new key is not recorded yet." : null,
                        }.Where(t => t != null));
                    default:
                        return "Deposits and withdrawals Bitcoin has confirmed after that block are pending.";
                }
            }
        }
    }
}
