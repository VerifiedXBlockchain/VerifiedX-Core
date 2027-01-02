using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    public partial class StateData
    {
        /// <summary>What a Recover() would do in the next block. <paramref name="Cannot"/>: why it would be refused as it is. <paramref name="Warning"/>: what its owner should know before it is sent all the same.</summary>
        /// <param name="Named">The tokens this wallet would name in it (RecoveryTokens.Plan).</param>
        /// <param name="More">Where the list goes on, null at its end.</param>
        internal sealed record RecoveryPreview(long Height, string? Recovery, string? Cannot, string? Warning, RecoveryTokens? Named, List<RecoveryItem> Items, string? More);

        /// <summary>How much one answer goes through of what moves after the balances, as a block counts it: some hundreds of contracts.</summary>
        internal const long PreviewUnits = 1_500;

        /// <summary>How many of the transfers that are due first one answer looks through, and how much of their Data.</summary>
        internal const int MostDueRead = 2_000, MostDueDataRead = 4_000_000;

        /// <summary>The length of a signature as it is written, at its longest: one differs from another by a character or two.</summary>
        private const int SignatureChars = 185;

        /// <summary>Whether <paramref name="from"/> is a place a preview of <paramref name="reserve"/> ended at (<see cref="RecoveryPreview.More"/>).</summary>
        internal static bool IsPreviewPlace(string reserve, string from) =>
            from.Length is >= 2 and < 300 && from[0] is >= '0' and <= '3' && from[1] == '|' && (from.Length == 2 || from.AsSpan(2).StartsWith(reserve + "|", StringComparison.Ordinal));

        /// <summary>
        /// What a Recover() of <paramref name="reserve"/> would move if the next block took it, what would stay and why: by the calculation and
        /// in the order the block's apply goes by, and only looked at. Other transactions can come before it. The balances come first;
        /// the rest from <paramref name="from"/> on, up to <paramref name="units"/>. Null when the chain knows no such address.
        /// </summary>
        internal static RecoveryPreview? PreviewRecovery(string reserve, IReadOnlyCollection<string>? take = null, IReadOnlyCollection<string>? leave = null, string? from = null, long units = PreviewUnits)
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            if (GetSpecificAccountStateTrei(reserve) is not { } row || row.Key != reserve) return null;
            var items = new List<RecoveryItem>();
            RecoveryPreview Refused(string why) => new(height, row.RecoveryAccount, why, null, null, items, null);

            if (string.IsNullOrEmpty(row.RecoveryAccount)) return Refused("This reserve has no recovery address on the chain: it was not registered. Nothing can be recovered from it.");
            if (ReserveRecovery.OpenOf(reserve) is { } open)
                return Refused($"The recovery begun at block {open.Height} goes on. Until it ends the reserve is frozen and another Recover() is refused. Its receipt says how far it is.");
            var to = row.RecoveryAccount;
            var recovery = GetSpecificAccountStateTrei(to);
            if (to == reserve || recovery?.Id == row.Id) return Refused("The reserve is its own recovery address: a Recover() would move nothing.");

            var named = RecoveryTokens.Plan(row, recovery, height, take, leave);
            var cannot = named == null ? null : RecoveryTokens.Read(JObject.FromObject(new { Tokens = new { named.Take, named.Leave } }), height).Refusal;
            // What the wallet's own would cost, with the names this one has.
            if (row.Balance < ReserveAccount.UnsignedRecover(reserve, to, new string('s', SignatureChars), TimeUtil.GetTime(), named, row.Nonce).Fee)
                cannot = $"The reserve holds too little VFX to pay for a Recover(). Send {TransactionValidatorService.CallBackRest} VFX to it first.";
            string? warning = null;
            List<RecoveryItem> balances;
            try { balances = BalancesPreviewed(row, recovery, to, height, named).ToList(); }
            catch (OverflowException)
            {
                // Before RecoveryOverflowStaysHeight such a token stops the recovery there: what still waited is taken back, and the rest stays.
                warning = "The recovery address holds so much of one of the reserve's tokens that the sum would be too large. By the rules in force now a Recover() stops there: it takes back the payments and transfers that still wait, and the rest stays on the reserve. Send some of that token on from the recovery address first.";
                var had = GetSpecificAccountStateTrei(to); // both rows anew: the sums before it are in the ones above
                balances = MovesWhole(GetSpecificAccountStateTrei(reserve)!, height).Select(i => i.As(RecoveryItem.Outcomes.Stayed,
                    i.Kind == RecoveryItem.Kinds.Token && !LedgerIntegrityRules.AddsWithoutOverflow(HeldOf(had, i.Id), i.Amount) ? RecoveryItem.Reasons.SumTooLarge : RecoveryItem.Reasons.Stopped)).ToList();
            }
            if (string.IsNullOrEmpty(from))
            {
                items.AddRange(balances);
                items.AddRange(NamesOn(new[] { reserve })[reserve]);
            }

            // The rest, as the blocks would come to it.
            var atOnce = height < Globals.BlockWriteLimitHeight;
            var now = Math.Max(TimeUtil.GetTime(), Globals.LastBlock?.Timestamp ?? 0);
            var block = new Block { Height = height, Timestamp = now };
            var r = new ReserveRecovery { Reserve = reserve, Recovery = to, Height = height, Timestamp = now, PayBefore = ReserveSettlement.ParentTime(height) };
            if (!string.IsNullOrEmpty(from)) (r.Part, r.After) = ((ReserveRecovery.Parts)(from[0] - '0'), from[2..]);
            bool TakenBack(ReserveTransactions send) => !atOnce ? TakesBack(r, send)
                : height < Globals.PathAuditRulesHeight || send.TransactionType != TransactionType.TX || TakenBackAtOnce(send, height, now);

            DueFirst? due = null; // read once it is asked for: the payments come before
            var end = warning == null ? ReserveRecovery.Parts.Done : ReserveRecovery.Parts.Contracts;
            while (r.Part < end && units > 0)
            {
                if (r.Part is ReserveRecovery.Parts.Contracts or ReserveRecovery.Parts.Positions) due ??= atOnce ? new() : DueToPayees(r);
                var (found, all) = Next(r, units, block, preview: true);
                foreach (var part in found)
                {
                    (r.After, units) = (part.Place, units - part.Units);
                    if (ItemOf(r.Part, part.Row) is not { } item) continue;
                    if (part.Row is ReserveTransactions send) item = TakenBack(send) ? item : item.As(RecoveryItem.Outcomes.ToPayee);
                    else if (r.Part == ReserveRecovery.Parts.Contracts && due!.Contracts.Contains(item.Id)) item = item.As(RecoveryItem.Outcomes.ToPayee);
                    else if (r.Part == ReserveRecovery.Parts.Contracts && height >= Globals.VaultAccountingV3Height && LedgerIntegrityRules.YoungCoinsHoldBackAChangeOfHands(item.Id) != null)
                        item = item.As(RecoveryItem.Outcomes.WaitsForHandover);
                    else if (r.Part == ReserveRecovery.Parts.Positions && due!.Vbtc.TryGetValue(item.Id, out var payees))
                    {
                        if (item.Amount <= payees) continue;
                        item = RecoveryItem.Of(item.Kind, item.Id, item.Amount - payees);
                    }
                    if (r.Part == ReserveRecovery.Parts.Positions && !LedgerIntegrityRules.AddsWithoutOverflow(PositionOf(item.Id, to), item.Amount))
                        item = item.As(RecoveryItem.Outcomes.Stayed, RecoveryItem.Reasons.SumTooLarge);
                    items.Add(item);
                }
                if (all) (r.Part, r.After) = (r.Part + 1, "");
            }
            if (warning != null && r.Part >= end) items.Add(PartItem("NFTs, contracts and vaults, token ownership, vBTC balances", RecoveryItem.Reasons.Stopped));
            if (due is { Cut: true })
                warning = "More payments and transfers are due first than this preview looks through: a contract or vBTC that is listed here as moving may go to the payee of one of them instead.";
            return new(height, to, cannot, warning, named, items, r.Part >= end ? null : $"{(int)r.Part}|{r.After}");
        }

        private static IEnumerable<RecoveryItem> BalancesPreviewed(AccountStateTrei row, AccountStateTrei? recovery, string to, long height, RecoveryTokens? named)
        {
            if (height >= Globals.CsReportV3RulesHeight) return BalancesToMove(row, recovery, to, height, named)!.Value.Items;
            // Below it every token moves, and one whose sum is too large stops the recovery.
            if (height >= Globals.PathAuditRulesHeight)
                foreach (var token in TokensOf(row))
                    _ = token.Balance + HeldOf(recovery, token.SmartContractUID);
            return MovesWhole(row, height);
        }

        /// <summary>What an address holds of a vault's vBTC: the entry its credit is added to.</summary>
        private static decimal PositionOf(string vault, string address) =>
            Bitcoin.Attestation.VaultLedgerStore.Entries().FindById(Bitcoin.Attestation.VaultLedgerStore.EntryId(vault, address))?.Balance ?? 0M;

        private static decimal HeldOf(AccountStateTrei? row, string token) => row?.TokenAccounts?.FirstOrDefault(t => t?.SmartContractUID == token)?.Balance ?? 0M;

        /// <summary>The contracts, and the vBTC of each vault, of transfers that were due and go to their payees before the recovery comes to them; <see cref="Cut"/>: there are more than were read.</summary>
        private sealed class DueFirst
        {
            public readonly HashSet<string> Contracts = new(StringComparer.Ordinal);
            public readonly Dictionary<string, decimal> Vbtc = new(StringComparer.Ordinal);
            public bool Cut;
        }

        private static DueFirst DueToPayees(ReserveRecovery r)
        {
            var first = new DueFirst();
            if (r.PayBefore is not long before) return first;
            var (rows, chars) = (0, 0L);
            foreach (var send in ReserveTransactions.GetReserveTransactionsDb()!.Find(DbQuery.Between(WaitingIndex, WaitingPlace(r.Reserve, 0, ""), WaitingPlace(r.Reserve, before, ""))))
            {
                if (++rows > MostDueRead || (chars += send.Data?.Length ?? 0) > MostDueDataRead) { first.Cut = true; break; }
                if (send.FromAddress != r.Reserve || send.TransactionType == TransactionType.TX || TakesBack(r, send)) continue;
                if (send.TransactionType != TransactionType.VBTC_V2_TRANSFER)
                {
                    if (LedgerIntegrityRules.DispatchedCall(send.Data).ContractUID is { } uid) first.Contracts.Add(uid);
                }
                else if (VbtcOf(send.Data) is ({ } vault, { } amount)) first.Vbtc[vault] = first.Vbtc.GetValueOrDefault(vault) + amount;
            }
            return first;
        }

        private static (string? Vault, decimal? Amount) VbtcOf(string? data)
        {
            try
            {
                var transfer = ConsensusData.ParseObjectNoDates(data!);
                return (transfer["ContractUID"]?.ToObject<string?>(), transfer["Amount"]?.ToObject<decimal?>());
            }
            catch (Exception) { return (null, null); } // it settles to nobody, and the vBTC moves with the rest
        }
    }
}
