using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What a reserve's Recover() names, from <see cref="Globals.RecoveryTokensNamedHeight"/>, when its recovery address has no room for the
    /// reserve's tokens (LedgerIntegrityRules.TokenAccountsHaveRoom): the reserve's tokens to bring first (<see cref="Take"/>), and
    /// the entries of the recovery address that may go onto the reserve's row to make room for them (<see cref="Leave"/>), each
    /// with its balance. Anyone can fill an address with entries of paused tokens, which their holder can neither send nor burn,
    /// and a reserve moves its tokens no other way than Recover(): it left them all where they were. An entry leaves only while
    /// a token named to come has no room, and neither row takes more than it may hold.
    /// <para>In the Data: <c>"Tokens": { "Take": [ids], "Leave": [ids] }</c>. The recovery key signs it with the time and
    /// the address (<see cref="SignedMessage"/>), so whoever holds only the reserve's key cannot add to a recovery or change it.</para>
    /// </summary>
    public sealed class RecoveryTokens
    {
        public const string Field = "Tokens";
        /// <summary>The longest contract id a list names.</summary>
        public const int MaxIdLength = 128;
        /// <summary>The most ids the wallet puts in each list: within a transaction's size at their longest. The rest come with another Recover().</summary>
        public const int WalletNames = 100;

        public IReadOnlyList<string> Take { get; }
        public IReadOnlyList<string> Leave { get; }

        public RecoveryTokens(IEnumerable<string> take, IEnumerable<string> leave) => (Take, Leave) = (take.ToList(), leave.ToList());

        public static bool Active(long height) => height >= Globals.RecoveryTokensNamedHeight && height >= Globals.CsReportV3RulesHeight;

        /// <summary>What a Recover()'s data names at <paramref name="height"/>: nothing below the height or without the field, or why it is refused.</summary>
        public static (RecoveryTokens? Named, string? Refusal) Read(JObject data, long height)
        {
            if (!Active(height) || data[Field] is not { } field || field.Type == JTokenType.Null) return (null, null);
            var (take, leave) = (Ids(field, nameof(Take)), Ids(field, nameof(Leave)));
            return take == null || leave == null || take.Intersect(leave, StringComparer.Ordinal).Any()
                ? (null, "Recover() names its tokens as two lists of contract ids, Take and Leave, each id once.")
                : (new RecoveryTokens(take, leave), null);
        }

        private static List<string>? Ids(JToken field, string list)
        {
            if (field is not JObject named || named[list] is not JArray { Count: > 0 } values || values.Any(v => v.Type != JTokenType.String)) return null;
            var ids = values.Select(v => (string)v!).ToList();
            return ids.All(Nameable) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count ? ids : null;
        }

        /// <summary>Characters every JSON writer leaves as they are, so that the digest is over the same text everywhere: every id made in the format new ones have.</summary>
        private static bool Nameable(string? id) => id is { Length: > 0 and <= MaxIdLength } && id.All(c => c is > ' ' and <= '~' and not '"' and not '\\');

        /// <summary>The message the recovery key signs: the time and the address, and with lists named the SHA-256 (hex) of <c>{"Take":[…],"Leave":[…]}</c>.</summary>
        public static string SignedMessage(long signatureTime, string recoveryAddress, RecoveryTokens? named) =>
            $"{signatureTime}{recoveryAddress}{(named == null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { named.Take, named.Leave })))).ToLowerInvariant())}";

        /// <summary>
        /// The entries a Recover() may take off its recovery address, with the whole balance each holds: a debit of that
        /// address (SameBlockDebitGuard). A transfer of one of them in the same block, judged against the same balance and
        /// applied after it, would otherwise pay out what has left.
        /// </summary>
        public static List<(string ContractUid, string Holder, decimal Amount)> Leaving(Transaction tx, long height)
        {
            var leaving = new List<(string, string, decimal)>();
            if (!Active(height) || tx.TransactionType != TransactionType.RESERVE || string.IsNullOrEmpty(tx.Data)) return leaving;
            var data = ConsensusData.ParseObjectNoDates(tx.Data, height);
            if ((string?)data["Function"] != "Recover()" || Read(data, height).Named is not { } named || (string?)data["RecoveryAddress"] is not { Length: > 0 } holder) return leaving;
            var held = VerifiedXCore.Data.StateData.GetSpecificAccountStateTrei(holder)?.TokenAccounts;
            foreach (var id in named.Leave)
                if (held?.FirstOrDefault(t => t?.SmartContractUID == id) is { Balance: > 0M } entry) leaving.Add((id, holder, entry.Balance));
            return leaving;
        }

        private static bool Empty(TokenAccount? t) => t == null || (t.Balance == 0M && t.LockedBalance == 0M);

        /// <summary>
        /// Brings the tokens named to come that the recovery address does not hold yet, in their order, into <paramref name="held"/>
        /// (its entries), and puts as many of the entries named to leave as that needs, in theirs, onto the reserve's row. Entries that hold
        /// nothing make room first, on both. An entry the reserve holds a balance of too stays: the two are never added up here.
        /// Changes both rows in memory only; returns the ids that left, which this recovery does not move back.
        /// </summary>
        public HashSet<string> MakeRoom(AccountStateTrei reserve, List<TokenAccount> held, long height)
        {
            var left = new HashSet<string>(StringComparer.Ordinal);
            var next = 0;
            foreach (var id in Take)
            {
                var token = reserve.TokenAccounts.FirstOrDefault(t => t?.SmartContractUID == id && t.Balance > 0M);
                if (token == null || held.Any(h => h?.SmartContractUID == id)) continue;     // one it holds already is merged, room or not
                if (!LedgerIntegrityRules.TokenAccountsHaveRoom(held, height)) held.RemoveAll(Empty);
                var stay = held.ToList();
                var go = new List<TokenAccount>();
                while (!LedgerIntegrityRules.TokenAccountsHaveRoom(stay, height) && next < Leave.Count)
                {
                    var name = Leave[next++];
                    if (stay.FirstOrDefault(h => h?.SmartContractUID == name) is not { LockedBalance: 0M } entry
                        || reserve.TokenAccounts.Any(t => t?.SmartContractUID == name && !Empty(t))) continue;
                    stay.Remove(entry);
                    go.Add(entry);
                }
                if (!LedgerIntegrityRules.TokenAccountsHaveRoom(stay, height)) break;
                if (go.Count > 0)
                {
                    // The reserve's row as it will be: the token's own entry goes with its balance.
                    var row = reserve.TokenAccounts.Where(t => !Empty(t) && (t != token || t.LockedBalance != 0M)).ToList();
                    foreach (var entry in go.TakeWhile(_ => LedgerIntegrityRules.TokenAccountsHaveRoom(row, height)))
                        row.Add(Entry(entry, height));
                    if (go.Any(entry => !row.Any(t => t.SmartContractUID == entry.SmartContractUID))) continue; // no room there: nothing moves for this one
                    reserve.TokenAccounts = row;
                    left.UnionWith(go.Select(entry => entry.SmartContractUID));
                }
                held.Clear();
                held.AddRange(stay);
                held.Add(Entry(token, height));
                token.Balance = 0M;
            }
            return left;
        }

        private static TokenAccount Entry(TokenAccount of, long height) =>
            TokenAccount.CreateTokenAccount(of.SmartContractUID, of.TokenName, of.TokenTicker, of.Balance, of.DecimalPlaces, height);

        /// <summary>
        /// What the wallet names for a Recover() of <paramref name="reserve"/> at <paramref name="height"/>: null while the recovery address
        /// has room for every token, or holds no entry its owner cannot send on. To leave: entries of tokens that are paused, or
        /// that bar the address, the smallest balances first. To come: the reserve's tokens it can send on from there, then the others.
        /// </summary>
        public static RecoveryTokens? Plan(AccountStateTrei reserve, AccountStateTrei? recovery, long height)
        {
            if (!Active(height) || recovery?.TokenAccounts == null || reserve.TokenAccounts == null) return null;
            var held = recovery.TokenAccounts.Where(t => !Empty(t)).ToList();
            var coming = reserve.TokenAccounts.Where(t => t != null && t.Balance > 0M && !recovery.TokenAccounts.Any(h => h?.SmartContractUID == t.SmartContractUID)).ToList();
            var free = LedgerIntegrityRules.MaxTokenAccounts - held.Count;
            var textFits = height < Globals.TokenEntryBoundHeight
                || LedgerIntegrityRules.TokenAccountsText(held) + LedgerIntegrityRules.TokenAccountsText(coming) < LedgerIntegrityRules.MaxTokenAccountTextChars;
            if (coming.Count == 0 || (coming.Count <= free && textFits)) return null;

            bool Stuck(TokenAccount t) => SmartContractStateTrei.GetSmartContractState(t.SmartContractUID)?.TokenDetails is { } token
                && (token.IsPaused || token.AddressBlackList?.Contains(recovery.Key) == true);
            var needed = Math.Min(WalletNames, textFits ? coming.Count - free : WalletNames);
            var leave = held.Where(t => t.LockedBalance == 0M && Nameable(t.SmartContractUID) && !reserve.TokenAccounts.Any(r => r?.SmartContractUID == t.SmartContractUID && !Empty(r)))
                .OrderBy(t => t.Balance).ThenBy(t => t.SmartContractUID, StringComparer.Ordinal).Where(Stuck).Take(needed).Select(t => t.SmartContractUID).ToList();
            var take = coming.Where(t => Nameable(t.SmartContractUID)).Select(t => (t.SmartContractUID, Last: Stuck(t))).OrderBy(t => t.Last).ThenBy(t => t.SmartContractUID, StringComparer.Ordinal)
                .Take(WalletNames).Select(t => t.SmartContractUID).ToList();
            return leave.Count == 0 || take.Count == 0 ? null : new RecoveryTokens(take, leave);
        }
    }
}
