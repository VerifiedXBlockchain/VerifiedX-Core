using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What this validator holds against a committee that keeps a reserve account's CallBack() or Recover() out of blocks. Both must be in
    /// one before the payment they are about settles, 21 hours after its block at the earliest, and a term lasts longer. Nothing in a block shows
    /// what was left out of it, so each validator goes by the block it makes itself for every height (Globals.NextValidatorBlock): a call it put
    /// in there was valid, and had room, by all a producer asks.
    /// <para>That says what the others would have done only as far as they had the call and nothing of their own against it. Producers are known in advance, and a
    /// sender can give each something else. So this node passes each call on as it comes, and again while blocks leave it out, and counts a block only
    /// when whoever made it had been given the call in time. And what waits already keeps no call out of a pool or a block, whoever sent it: a reserve's calls go before
    /// all else of it (MempoolSizeUtility.BlockCut), count toward no limit of its sender (SenderWaitingLimit), are all of one form that nothing but the end of
    /// what they are about makes void (SameBlockDebitGuard.ReserveCallRefusal), and of two that ask for the same the one good for longer stays. One thing makes a producer drop
    /// a call it had: a reserve that cannot pay for it as a block is made. After that nothing counted before holds, and the call is passed on as a new one (<see cref="Spent"/>).</para>
    /// <para>All of that is this node's guess at what others had. One thing it knows: that it came first itself in the draw for a block while the call waited here, and the committee took another's
    /// (<see cref="ComesFirst"/>). A committee that does as it should asks the validator drawn first for its block, and has the call in the chain with it, whatever a sender gave to whom. So a
    /// validator holds something against a committee only from when that happened to it until the committee takes a block of its own again: one missed by chance is made up for at its next draw, and nothing
    /// comes of it unless two thirds of the electors are passed over at the same time.</para>
    /// Node-local and in memory: nothing here decides what a block means, and a node that starts again has nothing against anybody.
    /// </summary>
    public static class ReserveCallsLeftOut
    {
        /// <summary>
        /// How many blocks must have left a call out; they need not follow each other, but one block with the call ends the count. The main network's and testnet's history
        /// has 25 such calls: from half a minute after it was made 23 were left out by no block, one by 2 and one by 15. The ten minutes a Recover()
        /// is valid for are 50 blocks. Where two thirds of the electors have a call, so have two thirds of the producers.
        /// </summary>
        internal const int Needed = 30;
        /// <summary>
        /// Or how many whatever they carried, an hour of blocks with none of the same reserve in any of them. Were full ones never counted, a committee would fill each of its blocks with a few calls of its own.
        /// An honest producer draws whose turn is first (BlockWriteLimit.InTurn, MempoolSizeUtility.PlacesOf), so with those a reserve waits so long only where hundreds of
        /// others have calls waiting all the while, and each must keep half a VFX. As many calls may wait in this node: its own block need have had the
        /// call at only <see cref="Needed"/> of these heights. The blocks between two of those count however fast they came: whoever made them had the call by then.
        /// </summary>
        internal const int NeededOfAll = 300;
        /// <summary>The seconds a call must have been passed on for before the block before came: by then producers have it as they make the next one.</summary>
        internal const long PassedOnSeconds = 30;
        /// <summary>The seconds the call passed on must still be good for as the block comes: a producer whose clock is a little ahead leaves one out that is about to lapse.</summary>
        internal const long GoodForSeconds = 60;
        /// <summary>
        /// A block that came less than this many seconds after the one before counts for nothing: a node catching up takes many in a moment,
        /// made before it had the call. A committee that makes all of its blocks so fast is through its term in four hours.
        /// </summary>
        internal const long LeastSeconds = 2;
        /// <summary>Most of a node's peers more than this many blocks above it: it is behind, and what it takes was made before it had the call.</summary>
        internal const int BehindBlocks = 2;
        /// <summary>A block that carried this many reserves' calls is full: it may have had no turn left for another. The part of a block kept for them holds more (MempoolSizeUtility.LaneBudget).</summary>
        internal const int Crowded = 32;
        /// <summary>
        /// How many calls are passed on in a turn of the loop, every five seconds. Peers hold back the answers to whoever asks more than once a second, and the queue
        /// they go out by (ValidatorNode.Broadcast) is that of every transaction.
        /// </summary>
        internal const int PassedOnATurn = 8;
        /// <summary>The seconds after which a call that blocks still leave out is passed on once more.</summary>
        internal const long AgainAfterSeconds = 60;
        /// <summary>
        /// The calls kept. When there are more, one that is over makes room (<see cref="IsOver"/>), the longest lapsed first. Without any, the reserve with the most loses one: the newest of its
        /// CallBack()s that no block is counted for, or that the fewest are.
        /// </summary>
        internal const int MostKept = 4_096;

        /// <summary>One thing a reserve wants done, whichever transactions ask for it: a payment called back, or the reserve recovered.</summary>
        private sealed class Call
        {
            public string Reserve = "";
            /// <summary>The least the reserve must hold for every producer to keep the call it has for this (<see cref="LeastFor"/>).</summary>
            public decimal Least;
            /// <summary>The number it was noted under.</summary>
            public long Noted;
            /// <summary>The transaction that waits for it, as far as this node knows, and when no producer takes that one any more by its own times.</summary>
            public string Hash = "";
            public long LapsesAt;
            /// <summary>When that one was last passed on, and the number it waits under to be, or to be once more; null when it was not, and when it does not.</summary>
            public long? SentAt;
            public long? Due;
            /// <summary>Since when producers have had one for it from this node, without a gap, and when the last they were given lapses; null while they have none.</summary>
            public (long Since, long LapsesAt)? Given;
            /// <summary>The last block another made though this node was drawn first for it and the call waited here; null once the committee took a block of this node's since (<see cref="NoteTheDraw"/>).</summary>
            public long? PassedOver;
            /// <summary>The blocks that left it out and had room for it, the newest <see cref="Needed"/>.</summary>
            public readonly List<long> Blocks = new();
            /// <summary>
            /// Those and the full ones, the newest <see cref="NeededOfAll"/>, each with the time since when producers had the call then (<see cref="Given"/>). For a CallBack() since the last
            /// block with another of its reserve's: that one had the turn.
            /// </summary>
            public readonly List<(long Height, long Since)> All = new();
        }

        private static readonly object Sync = new();
        private static readonly Dictionary<string, Call> Calls = new(StringComparer.Ordinal);
        private static long _number;
        /// <summary>
        /// The reserves with calls here whose balance is looked at when the next block comes: those a block has just had something of, those that had too little then, and new ones.
        /// No other's can have become too little to pay for a call.
        /// </summary>
        private static readonly HashSet<string> Spent = new(StringComparer.Ordinal);

        /// <summary>This node's clock, as <see cref="VreeElection.ArrivalAt"/> notes it. Test seam.</summary>
        internal static Func<long> Now = () => TimeUtil.GetTime();

        /// <summary>Sends a call to the validators this node is connected to; false when there is none. Test seam.</summary>
        internal static Func<Transaction, Task<bool>> Send = SendAsync;

        /// <summary>Whether this validator was drawn for a block that another made. Test seam.</summary>
        internal static Func<Block, bool> WasDrawn = ComesFirst;

        /// <summary>
        /// Whether this validator comes first in the draw for the height of <paramref name="block"/>, which another made: of those the casters draw from (ValidatorSnapshotService.BuildSnapshot), in the order
        /// they do (ProofUtility.SelectWinnerByVrfOrdering), by what every node reads from the chain. One before it that is not there counts too, though the casters go on to the next then: that takes
        /// this validator longer, and blames nobody. It counts itself in, listed or not: the list has those with a heartbeat in the last blocks, and a committee chooses which it carries. And always whoever made the
        /// block, by the key that signed it, whatever this list says of it: the casters' may be 500 blocks old (ValidatorSnapshotService), so one that has let its heartbeat lapse since, or left its key out of the
        /// last, is still drawn. How a key is written makes no difference from Globals.DrawByKeyHeight, where this begins. An S3C validator is never drawn.
        /// Asked before the block is applied.
        /// </summary>
        internal static bool ComesFirst(Block block)
        {
            var self = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(self) || block.Validator == self) return false;
            if (Bitcoin.Services.VBTCValidatorRegistry.GetValidator(self)?.IsS3C == true) return false;
            var listed = Bitcoin.Services.VBTCValidatorRegistry.GetPublicValidators().Select(v => (Address: v.ValidatorAddress, Key: v.FrostPublicKey)).ToList();
            if (!listed.Any(v => v.Address == self)) listed.Add((self, VreeService.LocalKey().PublicKey));
            if (BlockVrf.ProducerKey(block) is { } makers) listed.Add((block.Validator, Convert.ToHexString(makers).ToLowerInvariant()));
            var first = listed
                .Where(v => !string.IsNullOrWhiteSpace(v.Address) && !string.IsNullOrWhiteSpace(v.Key) && v.Key != "PLACEHOLDER_FROST_PUBLIC_KEY")
                .Select(v => (v.Address, Vrf: ProofUtility.ComputeVrf(v.Key, block.Height, block.PrevHash)))
                .Where(v => v.Vrf.VrfNumber != 0)
                .OrderBy(v => v.Vrf.VrfNumber).ThenBy(v => v.Vrf.ProofHash, StringComparer.Ordinal).ThenBy(v => v.Address, StringComparer.Ordinal)
                .FirstOrDefault(v => ProofUtility.ProducerIneligibility(v.Address, block.Height) == null);
            return first.Address == self;
        }

        /// <summary>Whether a block at <paramref name="height"/> counts: an order could end the term by then, and the draw goes by the makers' keys (Globals.DrawByKeyHeight).</summary>
        private static bool Active(long height) => height >= Globals.DrawByKeyHeight && TermEnd.Active(TermEnd.EndsAtFor(height));

        private static async Task<bool> SendAsync(Transaction tx)
        {
            if (!Globals.ValidatorNodes.Values.Any(n => n.IsConnected)) return false;
            await P2PValidatorClient.SendTXMempool(tx);
            return true;
        }

        /// <summary>What a transaction asks for, or null when it is no call-back or recovery.</summary>
        private static string? AsksFor(Transaction tx) => MempoolSizeUtility.ReserveCallOf(tx) switch
        {
            Recover => Recover + tx.FromAddress,
            "CallBack()" => SameBlockDebitGuard.CallBackOf(ConsensusData.TextOf(tx.Data, "Hash")),
            _ => null,
        };

        private const string Recover = "Recover()";
        private static bool IsRecover(string of) => of.StartsWith(Recover, StringComparison.Ordinal);

        /// <summary>
        /// A transaction was put in <paramref name="pool"/>, and what it takes the place of is still there (MempoolEvictionUtility.TryAdmitAndInsert, TransactionData.AddToPool):
        /// a call is passed on at the next turn. Passed on only once a block had left it out, one good for ten minutes would count for little where blocks come in bursts.
        /// One that is known and comes again had left this pool, as when its reserve could not pay for it for a block, and so those of the producers: it is a new one.
        /// </summary>
        internal static void Arrived(Transaction tx, LiteDB.ILiteCollection<Transaction> pool)
        {
            if (string.IsNullOrEmpty(Globals.ValidatorAddress) || AsksFor(tx) is not { } of || Globals.LastBlock is not { } tip || !Active(tip.Height + 1)) return;
            var (good, least) = (AnotherIsGood(of, tx, pool), LeastFor(of, tx));
            lock (Sync)
            {
                if (Calls.TryGetValue(of, out var known) && known.Hash == tx.Hash) known.Hash = "";
                Note(of, tx, least, takesOver: good);
            }
        }

        /// <summary>Whether another than <paramref name="tx"/> that asks for the same waits in <paramref name="pool"/>, and has not lapsed.</summary>
        private static bool AnotherIsGood(string of, Transaction tx, LiteDB.ILiteCollection<Transaction>? pool)
        {
            string? other;
            lock (Sync) other = Calls.TryGetValue(of, out var call) && call.Hash != tx.Hash && Now() < call.LapsesAt ? call.Hash : null;
            return other != null && pool?.Exists(x => x.Hash == other) == true;
        }

        /// <summary>
        /// What a reserve must hold for no producer to drop a call for the same as <paramref name="tx"/>, whatever that one pays: the most one may cost, and with a CallBack() what it must
        /// leave beside what it brings back (TransactionValidatorService.CallBackCostRefusal). No block leaves a reserve less than the first, so its Recover(), and its CallBack() of any payment of that much, are never too dear.
        /// </summary>
        private static decimal LeastFor(string of, Transaction tx)
        {
            lock (Sync) if (Calls.TryGetValue(of, out var known)) return known.Least;
            if (IsRecover(of)) return SameBlockDebitGuard.MostCallFee;
            var payment = ReserveTransactions.GetTransactions(ConsensusData.TextOf(tx.Data, "Hash") ?? "");
            return Math.Max(SameBlockDebitGuard.MostCallFee, SameBlockDebitGuard.MostCallFee + TransactionValidatorService.CallBackRest - (payment?.TransactionType == TransactionType.TX ? payment.Amount : 0M));
        }

        /// <summary>
        /// Whether a call lapsed and nobody made it anew: at once when nothing is counted for it, else after as long again as a CallBack() is good for. Until then its owner may, and goes on with
        /// what is counted.
        /// </summary>
        private static bool IsOver(Call call) =>
            Now() >= call.LapsesAt + (call.Blocks.Count + call.All.Count == 0 && call.PassedOver == null ? 0 : Globals.MaxTxAgeSeconds);

        /// <summary>The entry of what <paramref name="tx"/> asks for, with it as the one that waits, to be passed on when it is new.</summary>
        /// <param name="takesOver">It takes the place of one that was good until now: producers had the one or the other all the while. After any other they have none until they get this one.</param>
        private static Call Note(string of, Transaction tx, decimal least, bool takesOver)
        {
            if (!Calls.TryGetValue(of, out var call))
            {
                Calls[of] = call = new Call { Reserve = tx.FromAddress, Least = least, Noted = ++_number };
                Spent.Add(call.Reserve);
                if (Calls.Count > MostKept)                                                        // the new one itself, when its reserve has the most
                    Calls.Remove(Calls.Where(c => c.Key != of && IsOver(c.Value)).OrderBy(c => c.Value.LapsesAt).Select(c => c.Key).FirstOrDefault() ?? Calls.GroupBy(c => c.Value.Reserve).GroupBy(own => own.Count()).MaxBy(size => size.Key)!.SelectMany(size => size)
                        .OrderBy(c => IsRecover(c.Key)).ThenBy(c => c.Value.Blocks.Count + c.Value.All.Count).ThenByDescending(c => c.Value.Noted).First().Key);
            }
            if (call.Hash == tx.Hash) return call;
            if (!takesOver) call.Given = null;
            (call.Hash, call.LapsesAt, call.SentAt) = (tx.Hash, SameBlockDebitGuard.CallLapsesAt(tx), null);
            call.Due ??= ++_number;                                                                // or it keeps the place of the one before, which had not been passed on
            return call;
        }

        /// <summary>
        /// A block was added (BlockchainData.AddBlock), its transactions not applied yet: what this node's own for that height had and it has not was left out.
        /// Each such call is passed on once more, a minute after the last time: not every producer that could not take it then, or was not there, still lacks it.
        /// </summary>
        internal static void SawBlock(Block block)
        {
            if (!Active(block.Height)) return;
            try
            {
                var own = Globals.NextValidatorBlock;
                var mine = own?.Height == block.Height && own.PrevHash == block.PrevHash && own.Hash != block.Hash ? own.Transactions : null;
                var carried = CallsIn(block.Transactions);
                var (done, ofReserves) = (carried.Select(c => c.For).ToHashSet(StringComparer.Ordinal), carried.ToLookup(c => c.Tx.FromAddress, c => c.Tx.Fee, StringComparer.Ordinal));
                var seen = Seen(block.Height);
                var came = seen is { } times && times.At - times.Before >= LeastSeconds ? seen : null;
                var balances = new Dictionary<string, decimal>(StringComparer.Ordinal);            // each reserve's row is read once: it may hold a thousand tokens
                decimal BalanceOf(string reserve) => balances.TryGetValue(reserve, out var known) ? known : balances[reserve] = StateData.GetSpecificAccountStateTrei(reserve)?.Balance ?? 0M;
                var senders = block.Transactions.Select(tx => tx.FromAddress).ToHashSet(StringComparer.Ordinal);
                HashSet<string> looked;
                lock (Sync)
                {
                    looked = Spent.ToHashSet(StringComparer.Ordinal);
                    Spent.UnionWith(senders);                                                      // first, whatever fails below
                }
                foreach (var reserve in looked) BalanceOf(reserve);                                // read before the lock
                lock (Sync)
                {
                    foreach (var (of, call) in Calls)
                    {
                        call.Blocks.RemoveAll(h => h >= block.Height);                             // of blocks this node took back
                        call.All.RemoveAll(b => b.Height >= block.Height);
                        if (call.PassedOver >= block.Height) call.PassedOver = null;
                        if (!IsRecover(of) && ofReserves.Contains(call.Reserve)) call.All.Clear();
                    }
                    foreach (var of in done) Calls.Remove(of);
                    var poor = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var call in Calls.Values.Where(c => looked.Contains(c.Reserve) && BalanceOf(c.Reserve) < c.Least)) // what cost more than the reserve could pay left the producers' pools as they made this block
                    {
                        poor.Add(call.Reserve);
                        call.Blocks.Clear();
                        call.All.Clear();
                        (call.Given, call.SentAt, call.Due) = (null, null, call.Due ?? ++_number);
                    }
                    var kept = Calls.Values.Select(c => c.Reserve).ToHashSet(StringComparer.Ordinal);
                    Spent.RemoveWhere(r => !kept.Contains(r) || looked.Contains(r) && !poor.Contains(r) && !senders.Contains(r));
                }
                NoteTheDraw(block, carried.Select(c => c.Tx).ToList(), seen);
                if (mine == null) return;
                var takenUp = came == null ? 0 : TakenUp(carried.Select(c => c.Tx).ToList(), block.Height);
                // Whether the reserve could pay for the call as well. One with several debits in a block keeps half a VFX beside them (SameBlockDebitGuard.CommittedBalance). A Recover() is taken before
                // the CallBack()s of its reserve: what those cost excuses no block without it.
                bool CanPay(string reserve, bool recover, decimal least) =>
                    BalanceOf(reserve) >= least + (recover || !ofReserves.Contains(reserve) ? 0M : ofReserves[reserve].Sum() + 0.5M);
                foreach (var (tx, of) in CallsIn(mine).Where(c => !done.Contains(c.For)))
                {
                    var least = LeastFor(of, tx);
                    var counts = CanPay(tx.FromAddress, IsRecover(of), least);
                    var newer = AnotherIsGood(of, tx, TransactionData.GetPool());                  // it came after this node had made its own block
                    lock (Sync)
                    {
                        var call = newer && Calls.TryGetValue(of, out var known) ? known : Note(of, tx, least, takesOver: false);
                        if (call.SentAt is not { } sent || Now() >= sent + AgainAfterSeconds) call.Due ??= ++_number;
                        if (!counts || !ProducersHad(call, came)) continue;
                        call.All.Add((block.Height, call.Given!.Value.Since));
                        if (call.All.Count > NeededOfAll) call.All.RemoveAt(0);
                        if (!HadRoom(tx, takenUp)) continue;
                        call.Blocks.Add(block.Height);
                        if (call.Blocks.Count > Needed) call.Blocks.RemoveAt(0);
                    }
                }
            }
            catch (Exception ex) { ErrorLogUtility.LogError($"Which reserve calls block {block.Height} left out: {ex.Message}", "ReserveCallsLeftOut.SawBlock()"); }
        }

        /// <summary>
        /// Notes for the calls that waited here whether the committee passed this node over for a block. However fast it came, and whether this node had one of its own for that height by then: the draw is known in
        /// advance, and a committee may hurry when an honest validator is next. A block of this node's that it took makes up for what was before, but for a call that waited here and had no turn in that one, full of
        /// others' as it was: a committee may give calls of its own to all, to be able to take such blocks. Where another call of the same reserve had the turn of a CallBack(), the others had no part in it, and
        /// it costs next to nothing to give each validator such a one: that block makes up for it too.
        /// </summary>
        private static void NoteTheDraw(Block block, List<Transaction> carried, (long Before, long At)? seen)
        {
            bool Waited(Call call) => ProducersHad(call, seen) && CandidateFacts.Holds(call.Hash);
            if (block.Validator == Globals.ValidatorAddress)
            {
                var takenUp = TakenUp(carried, block.Height);
                lock (Sync)
                    foreach (var (of, call) in Calls)
                        if (Fits(IsRecover(of), takenUp) || !Waited(call) || !IsRecover(of) && carried.Any(c => c.FromAddress == call.Reserve)) call.PassedOver = null;
                return;
            }
            lock (Sync) if (!Calls.Values.Any(Waited)) return;
            if (!WasDrawn(block)) return;
            lock (Sync)
                foreach (var call in Calls.Values.Where(Waited)) call.PassedOver = block.Height;
        }

        /// <summary>Whether producers had a call from this node half a minute before the block before came, and one still good as the block did.</summary>
        private static bool ProducersHad(Call call, (long Before, long At)? seen) =>
            seen is { } times && call.Given is { } given && given.Since <= times.Before - PassedOnSeconds && given.LapsesAt >= times.At + GoodForSeconds;

        private static List<(Transaction Tx, string For)> CallsIn(IEnumerable<Transaction> transactions) =>
            transactions.Select(tx => (Tx: tx, For: AsksFor(tx))).Where(c => c.For != null).Select(c => (c.Tx, c.For!)).ToList();

        /// <summary>When the block before and the one at a height came, if this node was at the tip. Else null.</summary>
        private static (long Before, long At)? Seen(long height) =>
            VreeElection.ArrivalAt(height - 1) is { } before && VreeElection.ArrivalAt(height) is { } at && !P2PClient.MayBeBehind(height, BehindBlocks) ? (before, at) : null;

        /// <summary>
        /// Whether any call for the same as <paramref name="tx"/> would have been taken beside the reserves' calls a block carried, whoever made it, by what those
        /// <see cref="TakenUp">took up</see>. It is counted at the most a producer may have counted it at, with all that waited there: before a CallBack() may have stood another of the same reserve, as dear as they get.
        /// </summary>
        internal static bool HadRoom(Transaction tx, long takenUp) => Fits(MempoolSizeUtility.ReserveCallOf(tx) == Recover, takenUp);

        private static bool Fits(bool recover, long takenUp) => takenUp + (recover ? BlockWriteLimit.MostOfARecover : BlockWriteLimit.MostOfACallBack) <= BlockWriteLimit.KeptForReserveCalls;

        /// <summary>
        /// What the reserves' calls that a block <paramref name="carried"/> took up at the most, of the room a producer keeps for them (BlockWriteLimit): all of it when they
        /// are as many as may have had the last turn, else by what each writes, a Recover() at the most any can. Read before the block is applied, and once for a block: the rows may be large.
        /// </summary>
        internal static long TakenUp(List<Transaction> carried, long height)
        {
            if (carried.Count >= Crowded) return BlockWriteLimit.KeptForReserveCalls;
            if (height < Globals.BlockWriteLimitHeight) return 0;
            var rows = new BlockWriteLimit.RowSizes(height);
            return carried.Sum(c => MempoolSizeUtility.ReserveCallOf(c) == Recover ? BlockWriteLimit.MostOfARecover : rows.UnitsOf(c));
        }

        /// <summary>
        /// One turn of the loop: passes calls on. That the others have a call is not taken for granted: somebody may have
        /// given it to a few validators alone. Not asked for a receipt, which would let whoever is to blame off by giving none. Those not passed on yet
        /// go first; among them one of each reserve's before a second of any, its Recover() before its CallBack()s, and then the longest waiting.
        /// </summary>
        internal static async Task PassOnAsync()
        {
            List<(string For, string Hash)> due;
            lock (Sync)
                due = Calls.Where(c => c.Value.Due != null).GroupBy(c => (c.Value.Reserve, Again: c.Value.SentAt != null))
                    .SelectMany(own => own.OrderBy(c => !IsRecover(c.Key)).ThenBy(c => c.Value.Due).Select((c, place) => (c, place, own.Key.Again)))
                    .OrderBy(t => t.Again).ThenBy(t => t.place).ThenBy(t => t.c.Value.Due).Select(t => (t.c.Key, t.c.Value.Hash)).ToList();
            if (due.Count == 0 || TransactionData.GetPool() is not { } pool) return;
            var passedOn = 0;
            foreach (var (of, hash) in due)
            {
                var waits = pool.FindOne(x => x.Hash == hash) is { } tx && Now() < SameBlockDebitGuard.CallLapsesAt(tx) ? tx : null;
                if (waits != null && (passedOn == PassedOnATurn || !await Send(waits))) return;    // the rest at the next turn
                if (waits != null) passedOn++;
                lock (Sync)
                {
                    if (!Calls.TryGetValue(of, out var call) || call.Hash != hash) continue;       // carried meanwhile, or another took its place
                    call.Due = null;
                    if (waits == null) continue;
                    call.SentAt = Now();
                    call.Given = (call.Given is { } given && Now() < given.LapsesAt ? given.Since : Now(), call.LapsesAt);
                }
            }
        }

        /// <summary>
        /// What this node holds against the committee in office since the block at <paramref name="since"/>, or null: a call that
        /// <see cref="Needed"/> of its blocks left out, though each could have carried it, or <see cref="NeededOfAll"/> of them, full or not, and one of them in place of this node's.
        /// </summary>
        internal static string? Proof(long since)
        {
            lock (Sync)
                foreach (var (of, call) in Calls)
                {
                    if (!(call.PassedOver >= since)) continue;
                    var left = call.Blocks.Count(h => h >= since) >= Needed ? Needed
                        : call.All.Count(b => b.Height >= since) >= Needed && InAll(call, since) >= NeededOfAll ? NeededOfAll : 0;
                    if (left > 0) return $"{left} of its blocks left out a reserve's {of[..(of.IndexOf(')') + 1)]}";
                }
            return null;
        }

        /// <summary>The blocks from the first to the last that left a call out, full or not, but for those before one at which producers had it anew: in the meantime they had none.</summary>
        private static long InAll(Call call, long since)
        {
            var its = call.All.Where(b => b.Height >= since).ToList();
            return its.Select((b, i) => i > 0 && its[i - 1].Since == b.Since ? b.Height - its[i - 1].Height : 1).Sum();
        }

        /// <summary>The most blocks that count for one call now, those with room and all of them, and how many calls are kept.</summary>
        internal static (int Blocks, int All, int Kept) MostForTests()
        {
            lock (Sync) return (Calls.Values.Select(c => c.Blocks.Count).DefaultIfEmpty().Max(), Calls.Values.Select(c => (int)InAll(c, 0)).DefaultIfEmpty().Max(), Calls.Count);
        }

        internal static void ResetForTests()
        {
            lock (Sync) { Calls.Clear(); Spent.Clear(); }
            Now = () => TimeUtil.GetTime();
            Send = SendAsync;
            WasDrawn = ComesFirst;
        }
    }
}
