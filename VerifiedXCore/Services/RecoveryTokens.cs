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
    /// the entries of the recovery address that may go onto the reserve's row in their place (<see cref="Leave"/>), each with its
    /// balance. Anyone can fill an address with entries of paused tokens, which their holder can neither send nor burn,
    /// and a reserve moves its tokens no other way than Recover(): it left them all where they were.
    /// <para>An entry leaves only for a token that has no room, one for one, so neither row grows by it, however full it is
    /// already: a block of transfers can take a row past its limit, and a rule that asked for room would then never move
    /// anything again. What leaves stays the owner's: a later Recover() can bring it back. With nothing named to leave, the
    /// tokens named only come first, as far as there is room: the rest come in the order of their ids, which their makers choose.</para>
    /// <para>In the Data: <c>"Tokens": { "Take": [ids], "Leave": [ids] }</c>. The recovery key signs it with the time, the
    /// reserve and the address (<see cref="SignedMessage"/>): whoever holds only the reserve's key cannot add to a recovery or change it,
    /// and it holds for no other reserve that names the same recovery address.</para>
    /// </summary>
    public sealed class RecoveryTokens
    {
        public const string Field = "Tokens";
        /// <summary>The longest contract id a list names, and the most ids in each: both at their most are within a transaction's size.</summary>
        public const int MaxIdLength = 128;
        public const int MaxNames = 100;

        public IReadOnlyList<string> Take { get; }
        public IReadOnlyList<string> Leave { get; }

        public RecoveryTokens(IEnumerable<string> take, IEnumerable<string> leave) => (Take, Leave) = (take.ToList(), leave.ToList());

        public static bool Active(long height) =>
            height >= Globals.RecoveryTokensNamedHeight && height >= Globals.CsReportV3RulesHeight && height >= Globals.TokenEntryBoundHeight;

        /// <summary>What a Recover()'s data names at <paramref name="height"/>: nothing below the height or without the field, or why it is refused.</summary>
        public static (RecoveryTokens? Named, string? Refusal) Read(JObject data, long height)
        {
            if (!Active(height) || data[Field] is not { } field || field.Type == JTokenType.Null) return (null, null);
            var (take, leave) = (Ids(field, nameof(Take), least: 1), Ids(field, nameof(Leave), least: 0));
            return take == null || leave == null || take.Intersect(leave, StringComparer.Ordinal).Any()
                ? (null, $"Recover() names its tokens as two lists of contract ids, each id once: Take, of 1 to {MaxNames}, and Leave, of up to {MaxNames}.")
                : (new RecoveryTokens(take, leave), null);
        }

        private static List<string>? Ids(JToken field, string list, int least)
        {
            if (field is not JObject named || named[list] is not JArray { Count: <= MaxNames } values || values.Count < least || values.Any(v => v.Type != JTokenType.String)) return null;
            var ids = values.Select(v => (string)v!).ToList();
            return ids.All(Nameable) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count ? ids : null;
        }

        /// <summary>Characters every JSON writer leaves as they are, so that the digest is over the same text everywhere: every id made in the format new ones have.</summary>
        private static bool Nameable(string? id) => id is { Length: > 0 and <= MaxIdLength } && id.All(c => c is > ' ' and <= '~' and not '"' and not '\\');

        /// <summary>
        /// The message the recovery key signs: the time and the address, and with lists named also the reserve and the SHA-256
        /// (hex) of <c>{"Take":[…],"Leave":[…]}</c>.
        /// </summary>
        public static string SignedMessage(long signatureTime, string recoveryAddress, string? reserve, RecoveryTokens? named) => named == null
            ? $"{signatureTime}{recoveryAddress}"
            : $"{signatureTime}{recoveryAddress}{reserve}{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { named.Take, named.Leave })))).ToLowerInvariant()}";

        /// <summary>
        /// The entries a Recover() may take off its recovery address (none for any other transaction). A debit of one does not
        /// share the block (SameBlockDebitGuard): judged against the balance before the block and applied after the entry has
        /// left, a transfer of it would pay out what is no longer there.
        /// </summary>
        internal static List<SameBlockDebitGuard.DebitKey> Leaving(Transaction tx, long height)
        {
            if (!Active(height) || tx.TransactionType != TransactionType.RESERVE || string.IsNullOrEmpty(tx.Data)) return new();
            try
            {
                var data = ConsensusData.ParseObjectNoDates(tx.Data, height);
                return (string?)data["Function"] == "Recover()" && Read(data, height).Named is { } named && (string?)data["RecoveryAddress"] is { Length: > 0 } holder
                    ? named.Leave.Select(id => new SameBlockDebitGuard.DebitKey(SameBlockDebitGuard.LedgerKind.Token, id, holder)).ToList() : new();
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or InvalidCastException) { return new(); }   // refused by VerifyTX
        }

        private static bool Empty(TokenAccount? t) => t == null || (t.Balance == 0M && t.LockedBalance == 0M);

        /// <summary>
        /// Brings the tokens named to come, in their order, into <paramref name="held"/> (the recovery address's entries), at its
        /// front. Where there is no room, once the entries that hold nothing are gone, each takes the place of the next entry
        /// named to leave that is there with no locked balance. One the address holds already is merged by the caller, room or not. Changes
        /// both rows in memory; returns the entries that left, for <see cref="PutOnReserve"/>, which this recovery does not move back.
        /// </summary>
        public List<TokenAccount> Exchange(AccountStateTrei reserve, List<TokenAccount> held, long height)
        {
            var left = new List<TokenAccount>();
            var leave = new Queue<string>(Leave);
            foreach (var id in Take)
            {
                var token = reserve.TokenAccounts.FirstOrDefault(t => t?.SmartContractUID == id && t.Balance > 0M);
                if (token == null || held.Any(h => h?.SmartContractUID == id && !Empty(h))) continue;
                held.RemoveAll(h => h == null || h.SmartContractUID == id);
                if (!LedgerIntegrityRules.TokenAccountsHaveRoom(held, height)) held.RemoveAll(Empty);
                if (!LedgerIntegrityRules.TokenAccountsHaveRoom(held, height))
                {
                    TokenAccount? goes = null;
                    while (goes == null && leave.TryDequeue(out var name))
                        goes = held.FirstOrDefault(h => h.SmartContractUID == name && h.Balance > 0M && h.LockedBalance == 0M && FitsOnReserve(reserve, h, height));
                    if (goes == null) break;
                    held.Remove(goes);
                    left.Add(goes);
                }
                held.Insert(0, Entry(token, height));
                token.Balance = 0M;
            }
            return left;
        }

        /// <summary>
        /// From <see cref="Globals.RecoveryOverflowStaysHeight"/>, whether an entry can go onto the reserve's row: added to the reserve's
        /// balance of the same token (<see cref="PutOnReserve"/>), the sum does not pass the largest amount. One that would stays on the
        /// recovery address, as one with a locked balance does: added, it threw, or was cut down to the largest amount.
        /// </summary>
        private static bool FitsOnReserve(AccountStateTrei reserve, TokenAccount entry, long height) =>
            height < Globals.RecoveryOverflowStaysHeight
            || LedgerIntegrityRules.AddsWithoutOverflow(reserve.TokenAccounts?.FirstOrDefault(t => !Empty(t) && t.SmartContractUID == entry.SmartContractUID)?.Balance ?? 0M, entry.Balance);

        /// <summary>
        /// Puts the entries that left the recovery address at the end of the reserve's row, in place of the ones that went the other
        /// way; one the reserve holds a balance of is added to it. The two together are past the largest amount only for a
        /// token of which more was made than its supply can say: the largest amount is kept, so such a token cannot keep its place either.
        /// </summary>
        public static void PutOnReserve(AccountStateTrei reserve, List<TokenAccount> left, long height)
        {
            reserve.TokenAccounts.RemoveAll(Empty);
            foreach (var entry in left)
                if (reserve.TokenAccounts.FirstOrDefault(t => t.SmartContractUID == entry.SmartContractUID) is { } has)
                    has.Balance = height >= Globals.RecoveryOverflowStaysHeight
                        ? (LedgerIntegrityRules.AddsWithoutOverflow(has.Balance, entry.Balance) ? has.Balance + entry.Balance : decimal.MaxValue)   // Exchange let only sums within the largest amount leave
                        : entry.Balance > decimal.MaxValue - has.Balance ? decimal.MaxValue : has.Balance + entry.Balance;
                else
                    reserve.TokenAccounts.Add(Entry(entry, height));
        }

        private static TokenAccount Entry(TokenAccount of, long height) =>
            TokenAccount.CreateTokenAccount(of.SmartContractUID, of.TokenName, of.TokenTicker, of.Balance, of.DecimalPlaces, height);

        /// <summary>
        /// What the wallet names for a Recover() of <paramref name="reserve"/> at <paramref name="height"/>, or null when everything
        /// fits. To come: <paramref name="take"/> when the owner gives it, else the reserve's tokens in the order of its
        /// row, the oldest first: what someone else sends it, or what left the recovery address, stands behind them, whatever id or state its maker
        /// gives it, so every token comes within a few recoveries. To leave: <paramref name="leave"/> when given, else the entries
        /// the address's owner cannot send on (the token is paused, or bars the address), the newest first; none where there are none.
        /// </summary>
        public static RecoveryTokens? Plan(AccountStateTrei reserve, AccountStateTrei? recovery, long height, IReadOnlyCollection<string>? take = null, IReadOnlyCollection<string>? leave = null)
        {
            if (!Active(height) || recovery?.TokenAccounts == null || reserve.TokenAccounts == null) return null;
            var held = recovery.TokenAccounts.Where(t => !Empty(t)).ToList();
            var coming = reserve.TokenAccounts.Where(t => t != null && t.Balance > 0M && !held.Any(h => h.SmartContractUID == t.SmartContractUID)).ToList();
            if (coming.Count == 0 || (held.Count + coming.Count <= LedgerIntegrityRules.MaxTokenAccounts
                && LedgerIntegrityRules.TokenAccountsText(held) + LedgerIntegrityRules.TokenAccountsText(coming) < LedgerIntegrityRules.MaxTokenAccountTextChars)) return null;

            bool Stuck(TokenAccount t) => SmartContractStateTrei.GetSmartContractState(t.SmartContractUID)?.TokenDetails is { } token
                && (token.IsPaused || token.AddressBlackList?.Contains(recovery.Key) == true);
            List<string> First(IEnumerable<string> ids) => ids.Where(Nameable).Distinct(StringComparer.Ordinal).Take(MaxNames).ToList();
            var comes = First(take ?? coming.Select(t => t.SmartContractUID));
            // The owner's list whole: one that cannot leave (its balance is locked, or it has gone) is passed over for the next.
            var goes = First(leave ?? held.AsEnumerable().Reverse().Where(t => t.LockedBalance == 0M && !comes.Contains(t.SmartContractUID) && Stuck(t) && FitsOnReserve(reserve, t, height))
                .Select(t => t.SmartContractUID).Take(comes.Count));
            return comes.Count == 0 ? null : new RecoveryTokens(comes, goes);
        }
    }
}
