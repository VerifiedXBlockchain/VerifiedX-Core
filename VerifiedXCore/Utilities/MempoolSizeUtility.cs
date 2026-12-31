using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Utilities
{
    public class MempoolSizeUtility
    {
        /// <summary>
        /// The block's room, which the lanes divide (<see cref="Lane"/>): 1 MB, so a block stays within the size peers take a
        /// broadcast block at.
        /// </summary>
        public const long PriorityLaneBytes = 1024 * 1024;

        /// <summary>
        /// The transactions whose timing matters to the chain and its funds, in the order the lane takes them: the Bitcoin
        /// report or rewind (the chain's view of Bitcoin waits for it), vault re-keys (a vault whose holders fall below its
        /// threshold first is lost), finality votes, validator heartbeats and registrations (a validator leaves the active set without
        /// one), a reserve's Recover() (refused ten minutes after it is signed) and its CallBack() (refused once the payment has settled), and the
        /// casters' bridge transactions (an exit waits on them, and the votes most carry age out within the hour); last a stalled Bitcoin report, which a block
        /// takes only when no report or rewind waits (one report a block: a stalled one taken first, backdated by its sender,
        /// held the report back). Null for every other transaction.
        /// </summary>
        public static int? PriorityLaneRank(Transaction tx) => tx.TransactionType switch
        {
            TransactionType.VBTC_V2_BTC_REPORT or TransactionType.VBTC_V2_BTC_REORG => 0,
            TransactionType.VBTC_V2_BTC_STALLED_REPORT => 5,
            // Votes carried too late make no checkpoint final, and a committee is replaced for them. A voter's vote for a checkpoint
            // waits once and is carried once, so they are a third of a block at most every checkpoint.
            TransactionType.VBTC_V2_VAULT_REKEY or TransactionType.VBTC_V2_PAYMENT_BOOKED or TransactionType.FINALITY_VOTES => 1,
            TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT or TransactionType.VBTC_V2_VALIDATOR_REGISTER => 2,
            TransactionType.RESERVE when IsRecover(tx) || IsCallBack(tx) => 3,
            // The casters' bridge transactions: fee-free, sent only by the committee's submitter and bounded by the burns on
            // Base, and the votes most carry age out within the hour (a user's bridge lock pays its own fee and is not among them).
            _ when IsCasterBridgeTransaction(tx) => 3,
            // Taken ahead of the rest of the lane, at most MaxEvidencePerBlock (TakeEvidence).
            TransactionType.VALIDATOR_EVIDENCE => 4,
            _ => null,
        };

        /// <summary>
        /// The most evidence (type 49) a block built here takes. Evidence is fee-free and rated A, so unbounded it could fill a
        /// block for nothing; with none taken first it could wait behind the lane while its window runs. Four: a committee is
        /// at most five casters (CasterDiscoveryService.MaxCasters), so the worst real case, a whole committee signing two
        /// blocks at one height, clears in two blocks, and four a block clears 1,200 offences an hour against a window of
        /// hours. Four of the largest evidence (the 30 KB transaction cap) are 120 KB, an eighth of the 1 MB block; four
        /// attestation evidences (at most 4 KB each in the mempool) are 16 KB. Node-local: a block is judged as before.
        /// </summary>
        public const int MaxEvidencePerBlock = 4;

        /// <summary>
        /// The evidence a block built here takes, before anything else: oldest first, one per offence, at most
        /// <see cref="MaxEvidencePerBlock"/>, within <paramref name="room"/> bytes. Evidence it leaves waits for the next block.
        /// </summary>
        private static List<Transaction> TakeEvidence(IEnumerable<Transaction> eligible, long room, out long bytes)
        {
            var taken = new List<Transaction>();
            var offences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bytes = 0;
            foreach (var tx in eligible.Where(x => x.TransactionType == TransactionType.VALIDATOR_EVIDENCE).OrderBy(x => x.Timestamp))
            {
                if (taken.Count >= MaxEvidencePerBlock) break;
                if ((Data.CandidateFacts.Known(tx) is { } facts ? facts.Evidence : VerifiedXCore.Services.SlashingEvidence.PendingOf(tx)) is not { } pending || !offences.Add(pending.Key)) continue;
                var size = JsonConvert.SerializeObject(tx).Length;
                if (bytes + size > room) continue;
                taken.Add(tx);
                bytes += size;
            }
            return taken;
        }

        public static bool InPriorityLane(Transaction tx) => PriorityLaneRank(tx) != null;

        internal static bool PriorityKind(Transaction tx) => InPriorityLane(tx)
            || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType);

        /// <summary>The bridge transactions only a committee caster sends: pool unlocks, exits to Bitcoin, their completions
        /// and failures, and burn refunds.</summary>
        public static bool IsCasterBridgeTransaction(Transaction tx) => tx.TransactionType is TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
            or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE
            or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND;

        /// <summary>A stalled report's place among the others: the signers it brings with no credit yet, and its report hash.</summary>
        private static (int Fresh, string Hash) StalledOrder(Transaction tx, long height)
        {
            // A row of the pool's report is in its facts, read once from its text; the signers' credit is read from the state.
            // The facts' report is held for every proposal (and the operator's API beside it): Hash() sets its signatures aside
            // while it hashes, so a copy is hashed.
            VerifiedXCore.Bitcoin.Attestation.BtcReport? report = null;
            try
            {
                report = Data.CandidateFacts.Known(tx) is { } facts ? facts.StalledReport?.Copy()
                    : VerifiedXCore.Bitcoin.Attestation.BtcReport.TryParse(tx.Data, out var read, out _) ? read : null;
                return report == null ? (0, "") : (VerifiedXCore.Bitcoin.Attestation.BtcReportOutage.FreshSignerCount(report, height), report.Hash());
            }
            catch (Exception) { return (0, report?.Hash() ?? ""); }
        }

        /// <summary>The calls <see cref="ReserveCallOf"/> tells apart, read once from each reserve transaction.</summary>
        internal static readonly WaitingDataReads ReserveCalls = new(static data =>
            ConsensusData.TextOf(data, "Function") switch { "Recover()" => "Recover()", "CallBack()" => "CallBack()", _ => "" });

        /// <summary>
        /// Which of a reserve's calls that stop being valid at a deadline a transaction makes, "Recover()" or "CallBack()"; empty
        /// for any other transaction, and for Data that does not read, which holds up no pool pass. For the passes over the pool.
        /// </summary>
        internal static string ReserveCallOf(Transaction tx, bool forCache = false)
        {
            return tx.TransactionType == TransactionType.RESERVE && !string.IsNullOrEmpty(tx.Data) ? ReserveCalls.Of(tx.Data, forCache) : "";
        }

        /// <summary>
        /// Reads and keeps what a producer asks of its whole pool of one transaction, as it comes to wait in this node: from a
        /// peer, from this node itself, or left in the pool when the node last stopped. Read when it is first asked, a producer
        /// whose turn comes after the pool has filled would read every one of them for that block. Likewise what the look-ups for
        /// copies ask of every waiting transaction of a kind. What this node can not read just now is read when it is asked.
        /// </summary>
        internal static void ReadAhead(Transaction tx)
        {
            try
            {
                ReserveCallOf(tx);
                if (tx.TransactionType == TransactionType.RESERVE) VerifiedXCore.Services.SameBlockDebitGuard.WaitingReserveCalls.Of(tx);
                VerifiedXCore.Data.TransactionData.ClaimOf(tx);
                VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.ReadAhead(tx);
            }
            catch (Exception ex) when (VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { }
        }

        /// <summary>Whether a RESERVE row is a Recover(): for a row of the pool from its facts, otherwise as ReserveCallOf reads it.</summary>
        internal static bool IsRecover(Transaction tx)
        {
            return (Data.CandidateFacts.Known(tx) is { } facts ? facts.ReserveCall : ReserveCallOf(tx)) == "Recover()";
        }

        /// <summary>
        /// The most characters of Data a mempool and a proposal take for a CallBack() (SameBlockDebitGuard.ReserveCallRefusal): its function and
        /// the payment's hash are 99 in every one on the main network. Long ones would use up the room recoveries share with it.
        /// </summary>
        internal const int MostCallBackChars = 512;

        /// <summary>Whether a RESERVE row is a CallBack() that has priority, read as <see cref="IsRecover"/> reads one.</summary>
        internal static bool IsCallBack(Transaction tx)
        {
            return Data.CandidateFacts.Known(tx) is { } facts ? facts.ReserveCall == "CallBack()" && facts.DataChars <= MostCallBackChars
                : ReserveCallOf(tx) == "CallBack()" && tx.Data.Length <= MostCallBackChars;
        }


        /// <summary>
        /// The most candidates a producer checks in full for one block, all lanes together (<see cref="LaneBudget"/>): what one
        /// 1 MB block of the smallest transactions holds. Node-local: a block is judged as before. Replaceable for tests.
        /// </summary>
        internal static int MaxCandidatesCheckedPerBlock = 2_000;

        /// <summary>
        /// The most candidates a producer looks at for one block, all lanes together: each is prechecked (the transaction, the
        /// clock and a state row or two are read), and then checked in full or not. Node-local. Replaceable for tests.
        /// </summary>
        internal static int MaxRowsLookedAtPerBlock = 50_000;

        /// <summary>The time one proposal's checking may take, all lanes together: a third of the block time, on this node's clock. Node-local.</summary>
        public static long ProposalTimeMs => BlockTimeForProposals() / 3;

        /// <summary>
        /// The block time a proposal's time limits are taken from (<see cref="ProposalTimeMs"/>, <see cref="MostProposalMs"/>):
        /// Globals.BlockTime. Replaceable for tests that run other work at a block time of a few milliseconds.
        /// </summary>
        internal static Func<long> BlockTimeForProposals = () => Globals.BlockTime;

        /// <summary>
        /// The most a whole proposal takes (TransactionData.ProcessTxPool), all of it counted from its start on its clock: two thirds
        /// of the block time (8 s of 12 s). Its parts, each with a limit of its own: loading the pool, reading the facts of rows
        /// it holds none of (at most <see cref="FactsReadMsPerProposal"/>) and ordering the lanes, counted in the lanes' time; the
        /// lanes' checks (their parts of <see cref="ProposalTimeMs"/>); the removal of dead rows (<see cref="RemovalMsPerBlock"/>);
        /// and the closing passes over what was taken (<see cref="ClosingPassesMs"/>, the block's own rows). Whatever each part
        /// used, no candidate is looked at once <see cref="MostProposalMs"/> less the removals' and the closing passes' time has
        /// gone, and past that less the closing passes' time the removals take only their own share: so only the step under way
        /// when the checks' limit is reached (one full check) may run past it.
        /// </summary>
        public static long MostProposalMs => BlockTimeForProposals() * 2 / 3;

        /// <summary>The time the proposal keeps for its closing passes at the end (<see cref="MostProposalMs"/>).</summary>
        public const long ClosingPassesMs = 500;

        /// <summary>
        /// The allowance one proposal has for removing the candidates its prechecks found dead, at its end, which nothing else
        /// uses: at least <see cref="MinRemovalsPerBlock"/> rows, then up to <see cref="MaxRemovalsPerBlock"/> rows or
        /// <see cref="RemovalMsPerBlock"/> ms. Node-local.
        /// </summary>
        public const int MinRemovalsPerBlock = 200, MaxRemovalsPerBlock = 2_000;
        public const long RemovalMsPerBlock = 500;

        /// <summary>How many times one proposal fills again the room its closing passes freed; it ends with them once more. Node-local.</summary>
        public const int MaxRefillRoundsPerBlock = 2;

        /// <summary>
        /// How many of a sender's candidates one proposal may check and not take (they failed and left the pool, or were left
        /// out by the closing passes) before its later ones wait for the next block unchecked: a sender whose transactions fail
        /// (its balance spent by the block before, its reserve swept) or cannot share a block costs the producer this many
        /// checks, not one for every transaction it sent. Node-local.
        /// </summary>
        public const int MaxLeftOutPerSenderPerBlock = 3;

        /// <summary>The size a candidate counts for, as the cut measures it.</summary>
        public static long CandidateBytes(Transaction tx) => JsonConvert.SerializeObject(tx).Length;

        /// <summary>Fewer bytes than any transaction counts for (<see cref="CandidateBytes"/>: every field of it is written).</summary>
        private const long SmallestRowBytes = 200;

        /// <summary>
        /// The lanes a proposal fills (TransactionData.ProcessTxPool), each from its own part of the block's room, of the full
        /// checks, of the rows looked at and of the time (<see cref="PartOf"/>). What a lane does not use goes to the others once
        /// each has had its part; no lane takes another's. So what fails, waits or is left out in one lane, for whatever reason,
        /// costs that lane alone.
        /// </summary>
        public enum Lane
        {
            /// <summary>What has priority (<see cref="PriorityLaneRank"/>), a reserve's Recover() and CallBack()s among it: one place per sender, and one for each CallBack().</summary>
            Priority = 0,
            /// <summary>
            /// Ordinary payments (TransactionType.TX) that may read no contract code: they call no contract and claim no name, though
            /// the rules still read their Data (a contract id it names, for one); a sender at a time, the senders in their places.
            /// </summary>
            Payments = 1,
            /// <summary>Everything else, taken a group at a time (<see cref="GroupsOf"/>).</summary>
            Rest = 2,
        }

        /// <summary>The lanes in the order a proposal fills them.</summary>
        public static readonly Lane[] Lanes = { Lane.Priority, Lane.Payments, Lane.Rest };

        /// <summary>Each lane's part, in eighths, of the block's room, the full checks, the rows looked at and the time: a quarter, a half, a quarter.</summary>
        private static readonly int[] LaneEighths = { 2, 4, 2 };

        /// <summary>A lane's part of <paramref name="whole"/>.</summary>
        public static long PartOf(long whole, Lane lane) => whole * LaneEighths[(int)lane] / 8;

        /// <summary>
        /// The most of a proposal's time that goes to reading the facts of rows it holds none of yet (after a restart, before the
        /// background read reached them, CandidateFacts.ReadMissing): those it does not reach wait for the next proposal.
        /// </summary>
        public const long FactsReadMsPerProposal = 500;

        /// <summary>One look in this many of a lane goes to the rows marked as ones that waited, oldest first (TransactionData.ProcessTxPool).</summary>
        public const int MarkedRowsLookEvery = 8;

        /// <summary>
        /// When the priority part is large enough, allow a full payment booking (about 172,400 bytes)
        /// or a burn attestation with the largest finality votes. At least a quarter stays for recovery.
        /// </summary>
        public const long AheadOfRecoversLeastBytes = 192 * 1024;

        /// <summary>
        /// Bitcoin reports and rewinds (a report, a rewind, a stalled report), and vault re-keys: signed by the validators, one a
        /// block (a re-key one a vault), up to BtcAttestRules.MaxReportTxBytes, and what the chain's view of Bitcoin, and a vault
        /// whose key holders leave, wait on; a re-key of 512 participants (about 390 KB) fits no lane's part. They are the priority lane's first and
        /// take their room from the whole block, not from the lane's part; the parts divide what they leave. Their checks and time
        /// count against the same share as the other rows ahead of recoveries. Every other attestation kind is taken within the lane's part, in its
        /// canonical form and at most its kind's size (BtcAttestTxValidator.MostDataChars).
        /// </summary>
        public static bool TakenBeforeTheParts(Transaction tx) => tx.TransactionType is TransactionType.VBTC_V2_BTC_REPORT
            or TransactionType.VBTC_V2_BTC_REORG or TransactionType.VBTC_V2_BTC_STALLED_REPORT or TransactionType.VBTC_V2_VAULT_REKEY;

        /// <summary>
        /// Count all priority work other than reserves' recoveries and call-backs themselves, including the first turn
        /// of each bridge kind, the evidence at the front and reports taken before the byte split.
        /// </summary>
        public static bool AheadOfRecovers(Transaction tx) => tx.TransactionType != TransactionType.RESERVE && PriorityKind(tx);

        /// <summary>
        /// The groups a candidate of the rest lane takes its turns in: for the types that call a contract
        /// (LedgerIntegrityRules.ContractCallTypes) and the vBTC V2 types, each contract its Data names ("ContractUID", so each
        /// contract a vBTC transaction draws on); otherwise, or when its Data names none, its type and sender. Read from the text, not
        /// parsed: the pool's whole rest lane is grouped for every block, and a key that differs from what the full check reads
        /// only changes whose turn a candidate takes, never what the block may carry.
        /// </summary>
        public static List<string> GroupsOf(Transaction tx, long height)
        {
            var keys = new List<string>(1);
            // A vBTC transfer or withdrawal request draws on the vaults its inputs name (Inputs[].SCUID for one of many vaults),
            // read as its full check reads them; in a row's facts its text is read once (TextReads).
            var drawn = tx.TransactionType switch
            {
                TransactionType.VBTC_V2_TRANSFER => VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2TransferOutflows(tx, height),
                TransactionType.VBTC_V2_WITHDRAWAL_REQUEST => VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx),
                _ => null,
            };
            if (drawn != null)
                foreach (var (uid, _) in drawn)
                    if (keys.Count < MaxGroupsPerCandidate && !keys.Contains(uid, StringComparer.OrdinalIgnoreCase)) keys.Add(uid);
            if (drawn == null && tx.Data != null && (LedgerIntegrityRules.ContractCallTypes.Contains(tx.TransactionType)
                || tx.TransactionType.ToString().StartsWith("VBTC_V2_", StringComparison.Ordinal)))
                foreach (var uid in ContractUidsIn(tx.Data))
                    if (!keys.Contains(uid, StringComparer.OrdinalIgnoreCase)) keys.Add(uid); // LiteDB lookups ignore case
            // One that names no contract takes its turns with its sender's (a reserve's further CallBack()s, a name's owner's registrations).
            if (keys.Count == 0) keys.Add($"{tx.TransactionType} {Privacy.PrivateTransactionTypes.CutSender(tx) ?? "#" + tx.Hash}");
            return keys;
        }

        /// <summary>The string values of the "ContractUID" fields in <paramref name="data"/>, read from the text, at most <see cref="MaxGroupsPerCandidate"/>.</summary>
        private static IEnumerable<string> ContractUidsIn(string data)
        {
            const string field = "\"ContractUID\"";
            var found = 0;
            for (var at = data.IndexOf(field, StringComparison.Ordinal); at >= 0 && found < MaxGroupsPerCandidate; at = data.IndexOf(field, at + field.Length, StringComparison.Ordinal))
            {
                var i = at + field.Length;
                while (i < data.Length && char.IsWhiteSpace(data[i])) i++;
                if (i >= data.Length || data[i] != ':') continue;
                i++;
                while (i < data.Length && char.IsWhiteSpace(data[i])) i++;
                if (i >= data.Length || data[i] != '"') continue;
                var end = data.IndexOf('"', i + 1);
                if (end <= i + 1) continue;
                found++;
                yield return data.Substring(i + 1, end - i - 1);
            }
        }

        /// <summary>The most groups one candidate takes turns in.</summary>
        private const int MaxGroupsPerCandidate = 8;

        /// <summary>SHA-256 of <paramref name="seed"/> (the previous block's hash) and <paramref name="key"/>, as hex: an order nobody chooses.</summary>
        internal static string HashRank(string? seed, string key) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes((seed ?? "") + "\u001f" + key)));

        /// <summary>
        /// The order this node took rows into its pool in: a row's id is made as it is inserted (its first part the time, its
        /// last a counter), so it orders rows taken in the same second too, and before and after a restart. A row with no id
        /// (one not taken into the pool) comes after those with one, by its timestamp.
        /// </summary>
        internal static (int NoId, string Id, long Timestamp, string Hash) ArrivalKey(Transaction tx) =>
            (tx.Id == null ? 1 : 0, tx.Id?.ToString() ?? "", tx.Timestamp, tx.Hash ?? "");

        /// <summary>
        /// The keys of <paramref name="keyed"/> (a group, a sender, a vault, a reserve) in the order they take their places:
        /// alternately the one whose first row this node saw earliest, and the one with the lowest SHA-256 of
        /// <paramref name="seed"/> (the previous block's hash) and the key. Rows added once that hash is known can neither move
        /// an older key back among the first half of the places nor choose the second half. For payments only,
        /// the second half prefers higher ratings, with the hash breaking ties. Every rating has arrival places.
        /// </summary>
        internal static List<string> PlacesOf(IEnumerable<(string Key, Transaction First)> keyed, string? seed, bool payments = false)
        {
            var all = keyed.ToList();
            var byArrival = all.OrderBy(k => ArrivalKey(k.First)).ThenBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key).ToList();
            var byHash = all.OrderBy(k => payments ? k.First.TransactionRating : null)
                .ThenBy(k => HashRank(seed, k.Key), StringComparer.Ordinal).Select(k => k.Key).ToList();
            var placed = new List<string>(all.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int nextByArrival = 0, nextByHash = 0;
            while (placed.Count < all.Count)
            {
                // The oldest not yet placed, then the lowest hash not yet placed.
                while (nextByArrival < byArrival.Count && seen.Contains(byArrival[nextByArrival])) nextByArrival++;
                if (nextByArrival < byArrival.Count) { seen.Add(byArrival[nextByArrival]); placed.Add(byArrival[nextByArrival]); }
                while (nextByHash < byHash.Count && seen.Contains(byHash[nextByHash])) nextByHash++;
                if (nextByHash < byHash.Count) { seen.Add(byHash[nextByHash]); placed.Add(byHash[nextByHash]); }
            }
            return placed;
        }

        /// <summary>
        /// <paramref name="rows"/> a key at a time (each key's first, then each one's second, and so on), the keys in their places
        /// (<see cref="PlacesOf"/>, each key placed by the first of its rows this node saw); a key's rows in the order this node saw
        /// them, or, with <paramref name="byNonce"/> (the key is a sender), by nonce first: a sender's later nonce never before its
        /// earlier one, whichever came first. For payments, keep the sender's rating and date order from the cut.
        /// </summary>
        internal static List<Transaction> InPlaces(IEnumerable<Transaction> rows, Func<Transaction, string> keyOf, string? seed, bool byNonce = false, bool payments = false)
        {
            var byKey = rows.GroupBy(keyOf, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key,
                g => payments ? g.ToList() : (byNonce ? g.OrderBy(t => t.Nonce).ThenBy(ArrivalKey) : g.OrderBy(ArrivalKey)).ToList(), StringComparer.OrdinalIgnoreCase);
            var keys = PlacesOf(byKey.Select(k => (k.Key, k.Value.OrderBy(ArrivalKey).First())), seed, payments);
            var ordered = new List<Transaction>();
            var active = keys.Select(k => byKey[k]).ToList();
            for (var n = 0; active.Count > 0; n++)
            {
                foreach (var q in active) ordered.Add(q[n]);
                active = active.Where(q => q.Count > n + 1).ToList();
            }
            return ordered;
        }

        /// <summary>
        /// <paramref name="rows"/> a group at a time (<see cref="GroupsOf"/>) and, in each group, a sender at a time (each sender's
        /// first, then each one's second, and so on), the groups and the senders in their places (<see cref="PlacesOf"/>): the
        /// same rows do not come first in every block, and no group goes behind another. A row of several groups comes at its
        /// first turn; a sender's rows come by nonce, then in the order this node saw them.
        /// </summary>
        internal static List<Transaction> TakeInTurns(List<Transaction> rows, long height, string? seed)
        {
            var groups = new Dictionary<string, List<Transaction>>(StringComparer.OrdinalIgnoreCase);
            foreach (var tx in rows)
                foreach (var key in Data.CandidateFacts.Of(tx).Groups)
                    (groups.TryGetValue(key, out var list) ? list : groups[key] = new List<Transaction>()).Add(tx);
            var queues = PlacesOf(groups.Select(g => (g.Key, g.Value.OrderBy(ArrivalKey).First())), seed)
                .Select(key => InPlaces(groups[key], t => Privacy.PrivateTransactionTypes.CutSender(t) ?? "#" + t.Hash, seed + "|" + key, byNonce: true)).ToList();
            var result = new List<Transaction>();
            var taken = new HashSet<Transaction>(ReferenceEqualityComparer.Instance);
            var active = queues.Where(q => q.Count > 0).ToList();
            for (var turn = 0; active.Count > 0; turn++)
            {
                foreach (var q in active) if (taken.Add(q[turn])) result.Add(q[turn]);
                active = active.Where(q => q.Count > turn + 1).ToList();
            }
            return WithMovesInOrder(result, height);
        }

        /// <summary>The rows, an owner's moves of one vault among them by their dates while nonces are not checked.</summary>
        internal static List<Transaction> WithMovesInOrder(List<Transaction> rows, long height)
        {
            // Before nonce ordering, a rewind can return an older move after its
            // replacement arrived. The last signed set must still be the last mined
            // (SignedRequestCarry.ResubmitMoveAsync). Only exchange that owner's
            // moves for the same vault, leaving all other turns where they were.
            if (rows.Count > 1 && height - 1 <= Globals.TXHeightRule4)
            {
                var moves = rows.Select((tx, slot) => (tx, slot))
                    .Where(row => row.tx.TransactionType == TransactionType.VBTC_V2_S3C_VAULT_MOVE)
                    .GroupBy(row => (row.tx.FromAddress, Data.CandidateFacts.Of(row.tx).Dispatched.ContractUID));
                foreach (var group in moves)
                {
                    if (group.Count() < 2) continue;
                    var ordered = group.OrderBy(row => row.tx.Timestamp).ThenBy(row => row.tx.Nonce).Select(row => row.tx).ToArray();
                    var i = 0;
                    foreach (var row in group) rows[row.slot] = ordered[i++];
                }
            }
            return rows;
        }

        /// <summary>The size preview assumes every candidate passes its checks.</summary>
        public static List<Transaction> SizeMempoolDown(List<Transaction> mempoolTxs) =>
            new BlockCut(mempoolTxs, Globals.LastBlock?.Hash, assumeApproved: true).First();

        /// <summary>One proposal's use of each lane's part (<see cref="Lane"/>): the room its approved rows hold, rows looked at, full checks, time.</summary>
        public sealed class LaneBudget
        {
            private readonly long[] _bytes = new long[3], _rows = new long[3], _checks = new long[3], _ms = new long[3], _deadMs = new long[3];
            private long _totalBytes, _beforeTheParts, _aheadOfRecovers;
            // What each kind that is held to a half of the rest lane's part took of it (BlockCut.HalfOf): the readers, the others.
            private readonly long[] _kindBytes = new long[2], _kindChecks = new long[2], _kindMs = new long[2];
            private long _aheadRows, _aheadChecks, _aheadMs, _aheadOutsideSharedTime;

            // Leave at least as much as the work already charged ahead of recoveries. Use what
            // remains after preparation and the other lanes, even when sharing their spare capacity.
            internal bool AheadShareSpent(bool ownPart)
            {
                const Lane lane = Lane.Priority;
                long Left(long limit, long[] spent) => ownPart ? PartOf(limit, lane) - spent[(int)lane] : limit - spent.Sum();
                return _aheadChecks >= Left(MaxCandidatesCheckedPerBlock, _checks)
                    || _aheadRows >= Left(MaxRowsLookedAtPerBlock, _rows)
                    || _aheadMs >= Left(ProposalTimeMs, _ms) - _aheadOutsideSharedTime;
            }

            internal void TookAhead(long ms, bool checkedInFull)
            {
                _aheadRows++;
                if (checkedInFull) _aheadChecks++;
                _aheadMs += Math.Max(0, ms);
                // Recoveries still get as much actual time as the checks before them.
                // Restore the excess here only, without taking time from unrelated turns.
                _aheadOutsideSharedTime += Math.Max(0, ms - TurnTime);
            }

            public long Checks(Lane lane) => _checks[(int)lane];
            public long Ms(Lane lane) => _ms[(int)lane];

            /// <summary>Whether a lane may look at no more candidates: in its own part, or (<paramref name="ownPart"/> false) in what all lanes left.</summary>
            /// <summary>Whether the whole proposal's time for looking at candidates is gone (<see cref="MostProposalMs"/>); set by the proposal.</summary>
            public Func<bool>? PastTheChecksDeadline { get; set; }

            public bool Spent(Lane lane, bool ownPart)
            {
                var i = (int)lane;
                if (PastTheChecksDeadline?.Invoke() == true) return true;
                return ownPart
                    ? _checks[i] >= PartOf(MaxCandidatesCheckedPerBlock, lane) || _rows[i] >= PartOf(MaxRowsLookedAtPerBlock, lane) || _ms[i] >= PartOf(ProposalTimeMs, lane)
                    : _checks.Sum() >= MaxCandidatesCheckedPerBlock || _rows.Sum() >= MaxRowsLookedAtPerBlock || _ms.Sum() >= ProposalTimeMs;
            }

            /// <summary>
            /// Whether prechecks that led to no full check (<see cref="TookWithoutACheck"/>) took half of the lane's time: its next
            /// candidates then go to their full checks without judging whether they can still be valid, so the lane never ends with
            /// time, room and candidates left.
            /// </summary>
            public bool PrecheckShareUsed(Lane lane, bool ownPart) => ownPart
                ? _deadMs[(int)lane] >= PartOf(ProposalTimeMs, lane) / 2
                : _deadMs.Sum() >= ProposalTimeMs / 2;

            /// <summary>
            /// Whether <paramref name="size"/> more bytes fit the block and, in its own part, the lane's room: its part of what
            /// the transactions taken before the parts (<see cref="TakenBeforeTheParts"/>) leave of the block. With
            /// <paramref name="halfOf"/>, the size must fit half the part too, beside what the rows of its own kind hold
            /// (<see cref="BlockCut.HalfOf"/>).
            /// </summary>
            public bool HasRoom(Lane lane, long size, bool ownPart, bool beforeTheParts = false, bool aheadOfRecovers = false, bool? halfOf = null)
            {
                if (!FitsTheCut(_totalBytes, size)) return false;
                if (lane == Lane.Priority && beforeTheParts)
                {
                    // Recompute the split before taking this row. Evidence and other work already
                    // selected must still leave the recovery share of the smaller allocation.
                    var before = _beforeTheParts + size;
                    if (before > (PriorityLaneBytes - _totalBytes + _beforeTheParts) * 7 / 8) return false;
                    var smaller = ownPart ? PartOf(PriorityLaneBytes - before, lane)
                        : PriorityLaneBytes - _totalBytes - size + _aheadOfRecovers;
                    return (!ownPart || _bytes[(int)lane] <= smaller) && _aheadOfRecovers <= AheadOfRecoversBytes(smaller);
                }
                var part = PartOf(PriorityLaneBytes - _beforeTheParts, lane);
                if (ownPart && _bytes[(int)lane] + size > part) return false;
                if (halfOf is { } readers && _kindBytes[readers ? 0 : 1] + size > part / 2) return false;
                if (lane != Lane.Priority || !aheadOfRecovers) return true;
                // In the shared pass, count only the room that has not gone to other work.
                var available = ownPart ? part : PriorityLaneBytes - _totalBytes + _aheadOfRecovers;
                return _aheadOfRecovers + size <= AheadOfRecoversBytes(available);
            }

            private static long AheadOfRecoversBytes(long available) =>
                Math.Min(available * 3 / 4, Math.Max(available / 2, AheadOfRecoversLeastBytes));

            /// <summary>Whether not even the smallest transaction fits (<see cref="HasRoom"/>): the lane need look no further.</summary>
            public bool IsFull(Lane lane, bool ownPart) => !HasRoom(lane, SmallestRowBytes, ownPart);

            public void LookedAt(Lane lane) => _rows[(int)lane]++;
            public void Checked(Lane lane) => _checks[(int)lane]++;
            public void Took(Lane lane, long ms) => _ms[(int)lane] += Math.Max(0, ms);

            /// <summary>
            /// Time the proposal spent for all lanes at once (loading the pool, reading facts, the lanes' orders): each lane counts
            /// its part of it, and never more than half its own part of <see cref="ProposalTimeMs"/>, so that however long that
            /// took each lane, and the lanes together, keep at least half their time (the whole proposal's limit,
            /// <see cref="MostProposalMs"/>, still stops them all).
            /// </summary>
            public void TookBeforeTheLanes(long ms)
            {
                foreach (var lane in Lanes) Took(lane, Math.Min(PartOf(Math.Max(0, ms), lane), PartOf(ProposalTimeMs, lane) / 2));
            }

            /// <summary>A single check can run longer than a lane. Only one turn comes out of shared time.
            /// ProposalCheckTime charges the kind in full and PastTheChecksDeadline still counts every millisecond.</summary>
            internal void TookCandidate(Lane lane, long ms) => Took(lane, Math.Min(ms, TurnTime));

            // Eight equal checks still exhaust the proposal. One long check alone
            // costs at most half of the smallest lane, even before sharing spare time.
            private static long TurnTime => (ProposalTimeMs + 7) / 8;

            /// <summary>
            /// Whether a kind used half the rest lane's full checks or time: rows that are refused, or slow to check, take no room,
            /// and must not leave the other kind without its half either.
            /// </summary>
            public bool HalfSpent(bool? halfOf) => halfOf is { } readers
                && (_kindChecks[readers ? 0 : 1] >= PartOf(MaxCandidatesCheckedPerBlock, Lane.Rest) / 2 || _kindMs[readers ? 0 : 1] >= PartOf(ProposalTimeMs, Lane.Rest) / 2);

            public void TookOfHalf(bool? halfOf, long ms, bool checkedInFull)
            {
                if (halfOf is not { } readers) return;
                if (checkedInFull) _kindChecks[readers ? 0 : 1]++;
                _kindMs[readers ? 0 : 1] += Math.Max(0, ms);
            }

            /// <summary>Time a lane spent on a precheck that led to no full check, or on removing a candidate found dead.</summary>
            public void TookWithoutACheck(Lane lane, long ms)
            {
                TookCandidate(lane, ms);
                _deadMs[(int)lane] += Math.Max(0, ms);
            }
            public void Add(Lane lane, long size, bool beforeTheParts = false, bool aheadOfRecovers = false, bool? halfOf = null)
            {
                if (halfOf is { } readers) _kindBytes[readers ? 0 : 1] += size;
                if (lane == Lane.Priority && beforeTheParts) _beforeTheParts += size; else _bytes[(int)lane] += size;
                if (lane == Lane.Priority && !beforeTheParts && aheadOfRecovers) _aheadOfRecovers += size;
                _totalBytes += size;
            }

            /// <summary>The room taken is what <paramref name="rows"/> hold, each in its lane.</summary>
            public void Holds(IEnumerable<Transaction> rows, Func<Transaction, Lane> laneOf, Func<Transaction, long> sizeOf, Func<Transaction, bool?>? halfOf = null)
            {
                Array.Clear(_bytes);
                Array.Clear(_kindBytes);
                _totalBytes = _beforeTheParts = _aheadOfRecovers = 0;
                foreach (var tx in rows) Add(laneOf(tx), sizeOf(tx), TakenBeforeTheParts(tx), AheadOfRecovers(tx), halfOf?.Invoke(tx));
            }
        }

        /// <summary>
        /// One block's candidates, each in its lane (<see cref="Lane"/>) and ordered once: the evidence a block takes
        /// (<see cref="MaxEvidencePerBlock"/>) and the priority lane's order, one place per sender; the ordinary payments a sender
        /// at a time (each sender's first, then each one's second, and so on, within a turn by rating and then by date
        /// received); the rest a group at a time (<see cref="TakeInTurns"/>). Each transaction is offered at most once
        /// (<see cref="Offered"/>).
        /// <para>A reserve with a Recover() waiting offers its Recover() alone: a block carries a Recover() as its reserve's only
        /// transaction, so the reserve's other transactions would only hold room the proposal then leaves empty. They wait.</para>
        /// </summary>
        public sealed class BlockCut
        {
            private readonly Dictionary<Transaction, Lane> _lanes = new(ReferenceEqualityComparer.Instance);
            private readonly List<Transaction>[] _orders = { new(), new(), new() };
            private readonly Dictionary<Transaction, long> _sizes = new(ReferenceEqualityComparer.Instance);
            private readonly HashSet<Transaction> _readers = new(ReferenceEqualityComparer.Instance);
            private readonly HashSet<Transaction> _offered = new(ReferenceEqualityComparer.Instance);
            /// <summary>
            /// What waits of a reserve with a Recover() or CallBack(), in the order a block takes it: its Recover()s, its CallBack()s, the rest. The later ones are
            /// not offered while one before them may be taken (<see cref="Failed"/>): whoever has the reserve's key can send others to keep these out.
            /// </summary>
            private readonly Dictionary<string, List<HashSet<Transaction>>> _ofReserves = new(StringComparer.Ordinal);
            private readonly HashSet<Transaction> _withheld = new(ReferenceEqualityComparer.Instance);
            /// <summary>The contracts the pool's contract calls name (<see cref="GroupsOf"/>).</summary>
            private readonly HashSet<string> _namedByCalls = new(StringComparer.OrdinalIgnoreCase);

            /// <summary>Whether a contract call in the pool names <paramref name="uid"/>: a creation of it may wait there.</summary>
            public bool IsNamedByAContractCall(string uid) => _namedByCalls.Contains(uid);


            /// <param name="seed">What the rest lane's turns start from (<see cref="TakeInTurns"/>): the previous block's hash.</param>
            /// <param name="assumeApproved">Only for the size preview. A proposal counts withdrawals and writes in TransactionData.ClosingPasses.</param>
            public BlockCut(List<Transaction> mempoolTxs, string? seed = null, bool assumeApproved = false)
            {
                var next = (Globals.LastBlock?.Height ?? 0) + 1;
                var eligible = mempoolTxs.Where(x => x.TransactionRating != null && x.TransactionRating != TransactionRating.F).ToList();
                // A check of a booking can cost much more than one of another candidate: those this block cannot carry are not checked for it.
                eligible = BlockWithdrawalCap.WithBookingsInTurn(eligible, next);
                if (assumeApproved)
                {
                    eligible = BlockWithdrawalCap.WithinPool(eligible, next);
                    eligible = BlockWriteLimit.WithinPool(eligible, next);
                }
                // Every route into priority uses the same rule, including evidence and attestations.
                // Select evidence once, preserving its per-offence, count and byte limits in either lane.
                var priority = new List<Transaction>();
                var rest = eligible.Where(x => x.TransactionType != TransactionType.VALIDATOR_EVIDENCE).ToList();
                foreach (var tx in TakeEvidence(eligible, PartOf(PriorityLaneBytes, Lane.Priority), out _))
                    (Data.CandidateFacts.Of(tx).ProposalReadsCode ? rest : priority).Add(tx);
                var quick = rest.Where(tx => PriorityKind(tx) && !Data.CandidateFacts.Of(tx).ProposalReadsCode).ToList();
                static int StepOf(Transaction x) => x.TransactionType != TransactionType.RESERVE ? 2 : IsRecover(x) ? 0 : IsCallBack(x) ? 1 : 2;
                var calling = rest.Where(x => x.FromAddress != null && StepOf(x) < 2).Select(x => x.FromAddress!).ToHashSet(StringComparer.Ordinal);
                foreach (var own in rest.Where(x => x.FromAddress != null && calling.Contains(x.FromAddress)).GroupBy(x => x.FromAddress!, StringComparer.Ordinal))
                {
                    _ofReserves[own.Key] = own.GroupBy(StepOf).OrderBy(step => step.Key).Select(step => new HashSet<Transaction>(step, ReferenceEqualityComparer.Instance)).ToList();
                    foreach (var tx in _ofReserves[own.Key].Skip(1).SelectMany(step => step)) _withheld.Add(tx);
                }
                // Stalled reports among themselves: most signers with no credit yet first, then by report hash, never by the
                // timestamp their sender chose.
                var stalledOrder = quick.Where(x => x.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT)
                    .ToDictionary(x => x, x => StalledOrder(x, next), ReferenceEqualityComparer.Instance);
                var laneOrder = quick.Where(InPriorityLane).OrderBy(x => PriorityLaneRank(x))
                    // Set the size of the parts before spending one on votes or bookings of the same rank.
                    .ThenByDescending(TakenBeforeTheParts)
                    .ThenByDescending(x => stalledOrder.TryGetValue(x, out var o) ? o.Fresh : 0)
                    .ThenBy(x => stalledOrder.TryGetValue(x, out var o) ? o.Hash : "", StringComparer.Ordinal)
                    .ThenBy(x => x.Timestamp).ToList();
                // Evidence first and bounded (TakeEvidence); evidence it does not take waits for the next block. Then one priority
                // place per sender (the Bitcoin attestation's sender-less transactions are bounded by their one-per-block rules
                // and validator signatures). After reports, votes and bookings, validators keep their
                // usual places unless a burn or caster transaction is waiting. Then these three kinds
                // share turns with exit controls, recoveries and call-backs. Only the last two can use their reserve, in turn.
                // Within a kind, a vault's or reserve's rows take their places
                // alternately by when this node first saw the vault's or reserve's first row, oldest first, and by the lowest
                // SHA-256 of the previous block's hash and the vault or reserve: what is added once that hash is known cannot move
                // an older one back in the first half of the places, and nobody chooses the second half.
                static bool RecoverRow(Transaction x) => x.TransactionType == TransactionType.RESERVE && IsRecover(x);
                var thirdRank = laneOrder.Where(x => PriorityLaneRank(x) == 3).ToList();
                var recovers = InPlaces(thirdRank.Where(RecoverRow), x => x.FromAddress ?? "", seed);
                var callBacks = InPlaces(thirdRank.Where(x => x.TransactionType == TransactionType.RESERVE && !RecoverRow(x)), x => x.FromAddress ?? "", seed);
                var exits = InPlaces(thirdRank.Where(x => x.TransactionType != TransactionType.RESERVE), x => Data.CandidateFacts.Of(x).Groups[0], seed);
                var controls = InPlaces(quick.Where(x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL),
                    x => Data.CandidateFacts.Of(x).Groups[0], seed);
                var burns = quick.Where(x => !InPriorityLane(x) && x.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL)
                    .OrderBy(x => x.Timestamp).ToList();
                var validators = laneOrder.Where(x => PriorityLaneRank(x) == 2).ToList();
                var byKind = new List<Transaction>(thirdRank.Count + controls.Count + burns.Count + validators.Count);
                if (burns.Count == 0 && exits.Count == 0)
                {
                    byKind.AddRange(validators);
                    validators.Clear();
                }
                var kinds = new[] { burns, exits, validators, controls, recovers, callBacks };
                var priorityTurns = kinds.Max(kind => kind.Count);
                for (var i = 0; i < priorityTurns; i++)
                    foreach (var kind in kinds)
                        if (i < kind.Count) byKind.Add(kind[i]);
                laneOrder = laneOrder.Where(x => PriorityLaneRank(x) < 2).Concat(byKind).Concat(laneOrder.Where(x => PriorityLaneRank(x) > 3)).ToList();
                var placed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tx in laneOrder)
                    // Every CallBack() has a place, each reserve's first before another's second: those of one reserve save a payment each.
                    if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
                        || (tx.TransactionType == TransactionType.RESERVE && !RecoverRow(tx)) || placed.Add(tx.FromAddress ?? ""))
                        priority.Add(tx);
                var inPriority = new HashSet<Transaction>(priority, ReferenceEqualityComparer.Instance);
                // A sender at a time: each sender's first, then each one's second, and so on, and within a turn by rating and
                // then by the sender's place (PlacesOf: alternately the sender whose first row this node saw earliest, and the
                // lowest hash of the previous block's hash and the sender), as Recover()s take theirs, not by the date the sender
                // wrote: rows dated back, that die together for a reason the precheck does not know, took every place before
                // the others. So no sender's second (one of a pair the block cannot take together) comes before another
                // sender's first of any rating, and a sender's own rows keep their order (rating, then date). Each private
                // transaction counts as its own sender. Name and shop registrations in the order this node saw them.
                static string SenderKey(Transaction x) => Privacy.PrivateTransactionTypes.CutSender(x) ?? ("#" + x.Hash);
                // Keep the payments share for ordinary sends. The credit check can read a watched vault's
                // ledger even when the payment reads no contract code (BtcVaultLedger). Multi-transfer
                // inputs can name the vault without a top-level id.
                bool PaymentThatReads(Transaction x) => x.TransactionType == TransactionType.TX && Data.CandidateFacts.Of(x).PaymentReads;
                // Split before assigning sender places. Each lane ranks its senders once.
                var ordinary = new List<Transaction>();
                var waiting = new List<Transaction>();
                foreach (var tx in rest)
                    if (!inPriority.Contains(tx))
                        (tx.TransactionType == TransactionType.TX && !PaymentThatReads(tx) ? ordinary : waiting).Add(tx);
                var senderPlaces = PlacesOf(waiting.GroupBy(SenderKey, StringComparer.OrdinalIgnoreCase).Select(g => (g.Key, g.OrderBy(ArrivalKey).First())), seed)
                    .Select((key, place) => (key, place)).ToDictionary(p => p.key, p => p.place, StringComparer.OrdinalIgnoreCase);
                var turns = new Dictionary<string, int>(StringComparer.Ordinal);
                var restLane = Data.TransactionData.RegistrationsInArrivalOrder(waiting
                    .OrderBy(x => x.TransactionRating).ThenBy(x => x.Timestamp)
                    .Select(x =>
                    {
                        var key = SenderKey(x);
                        var turn = turns.GetValueOrDefault(key);
                        turns[key] = turn + 1;
                        return (Tx: x, Turn: turn, Place: senderPlaces[key]);
                    })
                    .OrderBy(t => t.Turn).ThenBy(t => t.Tx.TransactionRating).ThenBy(t => t.Place)
                    .Select(t => t.Tx).ToList());
                foreach (var tx in restLane.Where(x => LedgerIntegrityRules.ContractCallTypes.Contains(x.TransactionType)))
                    foreach (var uid in Data.CandidateFacts.Of(tx).Groups) _namedByCalls.Add(uid);
                // A row that waited in an earlier proposal goes behind its lane's others, and so does a payment whose Data a block
                // reads as creating a contract a call in the pool names (it waits for that call): neither costs an ordinary
                // payment its place.
                bool Behind(Transaction x) => Data.CandidateFacts.Of(x).WaitedAt != null
                    || (x.TransactionType == TransactionType.TX && Data.CandidateFacts.Of(x).CreatedAt(x, next) is { } uid && _namedByCalls.Contains(uid));
                // Move a waiting payment and all later payments from that sender together.
                // Otherwise the later one could spend the balance before the one that waited.
                IEnumerable<Transaction> Payments()
                {
                    var heldSenders = new HashSet<string>(StringComparer.Ordinal);
                    var held = new List<Transaction>();
                    // Give payment senders their own arrival places. Sorting the lane by rating
                    // after assigning places would let every later large payment go first.
                    var ranked = ordinary.OrderBy(tx => tx.TransactionRating).ThenBy(tx => tx.Timestamp);
                    foreach (var tx in InPlaces(ranked, SenderKey, seed, payments: true))
                    {
                        var sender = SenderKey(tx);
                        if (Behind(tx)) heldSenders.Add(sender);
                        if (heldSenders.Contains(sender)) held.Add(tx);
                        else yield return tx;
                    }
                    foreach (var tx in held) yield return tx;
                }
                Assign(Lane.Priority, priority);
                Assign(Lane.Payments, Payments());
                var inTurns = TakeInTurns(restLane, next, seed);
                Assign(Lane.Rest, inTurns.Where(x => !Behind(x)).Concat(inTurns.Where(Behind)));
            }

            private void Assign(Lane lane, IEnumerable<Transaction> rows)
            {
                foreach (var tx in rows)
                {
                    _lanes[tx] = lane;
                    _orders[(int)lane].Add(tx);
                    if (lane == Lane.Rest && Data.CandidateFacts.Of(tx).ProposalReadsCode) _readers.Add(tx);
                }
            }

            /// <summary>Whether a row of the rest lane is a reader: one that may read contract code (CandidateFacts.ProposalReadsCode).</summary>
            public bool IsReader(Transaction tx) => _readers.Contains(tx);

            /// <summary>
            /// The kind whose half of the rest lane's part holds a row: true the readers', false the others', null neither (a row of
            /// another lane, or a withdrawal: what withdrawals take of the part comes out of what is left for the readers, whose
            /// turns come after the others').
            /// </summary>
            public bool? HalfOf(Transaction tx) => IsReader(tx) ? true
                : LaneOf(tx) != Lane.Rest || tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST ? null : false;

            /// <summary>Whether rows of both kinds wait in the rest lane: readers, and others.</summary>
            public bool BothKindsOpen()
            {
                bool reader = false, other = false;
                foreach (var tx in _orders[(int)Lane.Rest])
                {
                    if (!IsOpen(tx)) continue;
                    if (IsReader(tx)) reader = true; else other = true;
                    if (reader && other) return true;
                }
                return false;
            }

            /// <summary>The size of every open candidate that has its turn in the shared room before the rest lane's readers.</summary>
            public long OpenBytesBeforeReaders() => _orders.Sum(o => o.Where(t => IsOpen(t) && !IsReader(t)).Sum(SizeOf));

            /// <summary>Whether the block has no candidate at all.</summary>
            public bool IsEmpty => _orders.All(o => o.Count == 0);

            /// <summary>A lane's candidates, in the order it takes them (those offered or withheld among them: <see cref="IsOpen"/>).</summary>
            public IReadOnlyList<Transaction> Order(Lane lane) => _orders[(int)lane];

            /// <summary>The lane a transaction is a candidate of; one the cut was not made with, by its type.</summary>
            public Lane LaneOf(Transaction tx) => _lanes.TryGetValue(tx, out var lane) ? lane
                : tx.TransactionType == TransactionType.TX ? Lane.Payments
                : PriorityKind(tx) ? Lane.Priority : Lane.Rest;

            /// <summary>Whether a candidate may still be offered: not offered yet, and not withheld beside its reserve's Recover() or CallBack().</summary>
            public bool IsOpen(Transaction tx) => !_offered.Contains(tx) && !_withheld.Contains(tx);

            public void Offered(Transaction tx) => _offered.Add(tx);

            /// <summary>A candidate held for a claim that has since been given back: it may be offered again.</summary>
            public void OfferAgain(Transaction tx) => _offered.Remove(tx);

            /// <summary>
            /// A candidate will not be taken (it failed, or can no longer be valid). When it was the last of its reserve's Recover()s, or of its CallBack()s, what
            /// was withheld beside it is a candidate as any other (<see cref="_ofReserves"/>): true then.
            /// </summary>
            public bool Failed(Transaction tx)
            {
                if (tx.FromAddress == null || !_ofReserves.TryGetValue(tx.FromAddress, out var steps) || !steps[0].Remove(tx) || steps[0].Count > 0) return false;
                steps.RemoveAt(0);
                if (steps.Count > 0)
                    foreach (var next in steps[0]) _withheld.Remove(next);
                else
                    _ofReserves.Remove(tx.FromAddress);
                return steps.Count > 0;
            }

            /// <summary>A transaction's size as the cut measures it, measured once.</summary>
            public long SizeOf(Transaction tx)
            {
                if (!_sizes.TryGetValue(tx, out var size))
                    _sizes[tx] = size = Data.CandidateFacts.Known(tx)?.Bytes ?? CandidateBytes(tx);
                return size;
            }

            /// <summary>
            /// What the block holds if every candidate is valid: each lane's part of the room, then what the lanes left, in lane
            /// order. Nothing is offered by it.
            /// </summary>
            public List<Transaction> First()
            {
                var budget = new LaneBudget();
                var taken = new List<Transaction>();
                var took = new HashSet<Transaction>(ReferenceEqualityComparer.Instance);
                foreach (var ownPart in new[] { true, false })
                    foreach (var lane in Lanes)
                        foreach (var tx in Order(lane))
                        {
                            if (!IsOpen(tx) || took.Contains(tx)) continue;
                            var size = SizeOf(tx);
                            if (!budget.HasRoom(lane, size, ownPart, TakenBeforeTheParts(tx), AheadOfRecovers(tx))) continue;
                            took.Add(tx);
                            taken.Add(tx);
                            budget.Add(lane, size, TakenBeforeTheParts(tx), AheadOfRecovers(tx));
                        }
                return taken;
            }
        }

        /// <summary>Whether a transaction of <paramref name="size"/> bytes fits after <paramref name="currentSize"/>, as the cut rounds (to 1.00 MB).</summary>
        private static bool FitsTheCut(long currentSize, long size) =>
            Convert.ToInt64(currentSize + size).ToSize(GenericExtensions.SizeUnits.MB) <= 1.00M;
    }
}
