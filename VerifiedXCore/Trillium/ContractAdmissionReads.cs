using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// The contract code this node reads to judge a transaction offered to it alone (admission). A transaction that is then
    /// refused pays no fee, and its reads can take seconds and hundreds of megabytes, so they are held to a share of the
    /// node (<see cref="Places"/> at a time, a quarter of its processors) and to an allowance for each sender
    /// (<see cref="MostUnitsPerSender"/>), which only transactions that did not reach the pool use up, each of them once: anyone
    /// can offer a sender's transaction again, so its repeats use up nothing of the sender's, and it is read at most
    /// <see cref="MostTimesRead"/> times against one state, at most <see cref="MostStatesRead"/> states in a while: what was refused
    /// before a block may be good after it. The places go round the
    /// senders: the next goes to one that reads nothing now, then to the one read for least lately (<see cref="Next"/>), so
    /// one sender's many transactions do not keep another's waiting. One that has no place
    /// or no allowance is not judged now (NodeStateFaultException): that is not a refusal, and no peer is held to it.
    /// This node's own choice, never a block's: block validation and the producer's passes over the pool take no part in it.
    /// </summary>
    internal sealed class ContractAdmissionReads : IDisposable
    {
        /// <summary>How many transactions have contract code read for them at once.</summary>
        internal static readonly int Places = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

        /// <summary>How long one waits for a place, each time it does: a peer's other transactions wait behind it. (Tests lower it.)</summary>
        internal static int PlaceWaitMs = 3_000;

        /// <summary>
        /// The read work (ContractReadWork units) after which one that names more contracts gives its place up before the next
        /// (<see cref="ReadVaultChecksAsync"/>): about a third of a second, six or more vaults. (Tests lower it.)
        /// </summary>
        internal static long MostUnitsPerTurn = 1_000_000;

        /// <summary>
        /// The read work (ContractReadWork units) one sender's transactions that did not reach the pool may take in
        /// <see cref="SenderWindowSeconds"/>: two blocks' worth, about five seconds of reading. Each is counted once and may be read
        /// <see cref="MostTimesRead"/> times <see cref="MostStatesRead"/>, and copies judged together count once each has ended, so a sender's copies take at most about two minutes of one place in those ten. (Tests lower it.)
        /// </summary>
        internal static long MostUnitsPerSender = 24_000_000;

        /// <summary>How long, in seconds, a sender's allowance is counted for.</summary>
        internal const long SenderWindowSeconds = 600;

        /// <summary>How often one transaction that does not reach the pool is read for against one state of this node's chain: its copies come from every peer at once.</summary>
        internal const int MostTimesRead = 3;

        /// <summary>
        /// Against how many states one transaction that does not reach the pool is read for in a window: one sent before the block it
        /// builds on is here is refused then and good a block later, and peers send it again.
        /// </summary>
        internal const int MostStatesRead = 4;

        /// <summary>The most transactions waiting for a place; past that the one that would be read last is not judged now. (Tests lower it.)</summary>
        internal static int MostWaiting = 512;

        /// <summary>A transaction of <paramref name="Sender"/> waiting for a place: true once it has one, false when another took its turn.</summary>
        private sealed record Waiter(string Sender, long Arrived, TaskCompletionSource<bool> Placed);

        private static readonly object Line = new();
        private static readonly List<Waiter> Waiting = new();
        private static readonly Dictionary<string, int> ReadingFor = new(StringComparer.Ordinal);
        private static int _reading;
        private static long _arrivals;

        /// <summary>The transactions waiting for a place now (tests).</summary>
        internal static int WaitingForTests { get { lock (Line) return Waiting.Count; } }

        /// <summary>A sender's reads since <see cref="Since"/>: <see cref="Units"/> of its allowance used up, <see cref="Read"/> for all its transactions, pooled ones too.</summary>
        private sealed class SenderReads { public long Units; public long Read; public long Since; }

        /// <summary>
        /// How often one transaction was read for against the state <see cref="State"/>, against how many states, and what its sender's
        /// allowance (of the window begun at <see cref="Since"/>) is short by for it: the most read for it at one time (<see cref="Read"/>),
        /// or nothing while it is in the pool.
        /// </summary>
        private sealed class TransactionReads
        {
            public string Sender = "";
            public long Charged;
            public long Read;
            public long Since;
            public long State = -1;
            public int Times;
            public int States;

            /// <summary>Whether it was read for as often as it is, for one judged against <paramref name="state"/>.</summary>
            public bool AsOftenAsItIs(long state) => States > MostStatesRead || (state > State ? States == MostStatesRead : Times >= MostTimesRead);
        }

        private static readonly object Tally = new();
        private static readonly TwoGenerationCache<string, SenderReads> Senders = new(16_384, StringComparer.Ordinal);
        private static readonly TwoGenerationCache<string, TransactionReads> Transactions = new(16_384, StringComparer.Ordinal);

        /// <summary>
        /// What this node counted for a transaction it accepted: the <paramref name="Units"/> a block's producer counts for it
        /// (LedgerIntegrityRules.BlockReadRefusal), and whether the code read for it can answer otherwise later
        /// (LedgerIntegrityRules.ReadsCodeThatCanChange). <paramref name="Carried"/>: the units of the bodies it carries alone, null when
        /// not known, or when their code can answer otherwise later. <paramref name="Code"/>: the digest of the stored code it was judged
        /// with (LedgerIntegrityRules.StoredCodeDigest), null when not known. <paramref name="Height"/>: the block it was judged for.
        /// </summary>
        internal sealed record Judged(long Units, bool CanChange, long? Carried = null, string? Code = null, long Height = 0);

        /// <summary>What this node counted for the transactions it accepted, by hash.</summary>
        private static readonly TwoGenerationCache<string, Judged> BlockUnits = new(16_384, StringComparer.Ordinal);

        internal static void NoteBlockUnits(string hash, long units, bool codeCanChange) => BlockUnits.Set(hash, new(units, codeCanChange));

        /// <summary>
        /// <paramref name="tx"/> was judged for the block at <paramref name="height"/>, with the stored code <paramref name="code"/>, and counts
        /// <paramref name="units"/>, <paramref name="carried"/> of them for the bodies it carries.
        /// </summary>
        internal static void NoteBlockUnits(Transaction tx, long height, long units, long? carried, string? code) =>
            BlockUnits.Set(tx.Hash, new(units, LedgerIntegrityRules.ReadsCodeThatCanChange(tx, height),
                carried is { } own && !LedgerIntegrityRules.CarriesCodeThatCanChange(tx) ? own : null, code, height));

        /// <summary>What this node counted for the transaction <paramref name="hash"/> when it judged it last; null when it has not (it restarted).</summary>
        internal static Judged? JudgedBefore(string? hash) => hash != null && BlockUnits.TryGet(hash, out var known) ? known : null;

        /// <summary>
        /// The units of the bodies the transaction <paramref name="hash"/> carries, as they count at <paramref name="height"/>; null when not
        /// known, also when they were counted on the other side of Globals.ContractTextReadCountHeight, where a body counts for other reads.
        /// </summary>
        internal static long? CarriedUnitsOf(string? hash, long height) =>
            JudgedBefore(hash) is { Carried: { } carried } known
            && known.Height >= Globals.ContractTextReadCountHeight == height >= Globals.ContractTextReadCountHeight ? carried : null;

        /// <summary>Whether the contract the transaction <paramref name="hash"/> names has other code now (<paramref name="codeNow"/>, its digest) than it was judged with.</summary>
        internal static bool CodeReplaced(string? hash, string codeNow) => JudgedBefore(hash) is { Code: { } judgedWith } && judgedWith != codeNow;

        /// <summary>The units a block's producer counts for the transaction <paramref name="hash"/>; null when this node has not counted them (it restarted).</summary>
        internal static long? BlockUnitsOf(string? hash) => JudgedBefore(hash)?.Units;

        /// <summary>Whether the code read for the transaction <paramref name="hash"/> can answer otherwise later than it did; taken as so when this node has not read it.</summary>
        internal static bool CodeCanChange(string? hash) => JudgedBefore(hash)?.CanChange ?? true;

        private readonly Transaction _tx;
        private readonly long _height;
        private readonly ContractReadWork _work;
        private string? _code;
        private long _charged;
        private long _state;
        private bool _entered;
        private bool _holdsPlace;

        private ContractAdmissionReads(Transaction tx, long height)
        {
            (_tx, _height) = (tx, height);
            _work = ContractReadWork.BeginAdmission();
        }

        /// <summary>
        /// The reads of <paramref name="tx"/>, whose hash and signature have been checked, or null when it is not judged for
        /// admission alone or reads no contract code. Opened, not yet entered (<see cref="EnterAsync"/>).
        /// <paramref name="vaultChecks"/>: whether it names a contract whose code has yet to be read to tell whether it is a vault,
        /// which the first rules on it may ask.
        /// </summary>
        public static ContractAdmissionReads? For(Transaction tx, bool admission, long height, out bool vaultChecks)
        {
            vaultChecks = false;
            if (!admission || ContractReadWork.InBlock || tx.Data == null || VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)
                || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)) return null;
            vaultChecks = LedgerIntegrityRules.VaultChecksToRead(tx).Count > 0;
            return vaultChecks || LedgerIntegrityRules.MayReadContractCode(tx, height) || LedgerIntegrityRules.DispatchReadsContractCode(tx, height)
                ? new ContractAdmissionReads(tx, height) : null;
        }

        /// <summary>The transaction was accepted: what it counts is kept for this node's producer, with the code it was judged with, as read before its reads began.</summary>
        public void NoteAccepted(long units, long carried) => NoteBlockUnits(_tx, _height, units, carried, _code);

        /// <summary>Waits for a place to read in, held until <see cref="Leave"/>. Throws NodeStateFaultException when there is none, or the sender's allowance is used up.</summary>
        public async Task EnterAsync()
        {
            if (_holdsPlace) return;
            // Once its reading has begun its own reads are charged already, and it is judged to its end (all but ReadVaultChecksAsync).
            void WithinAllowance()
            {
                if (_entered) return;
                WithinSendersAllowance();
                if (ReadAsOftenAsItIs(_tx.Hash, _state = CacheTip.Current().AppliedCount))
                    throw new NodeStateFaultException($"This node has read contract code for transaction {_tx.Hash} as often as it does for now: send the transaction again later.");
            }
            WithinAllowance();
            if (!await PlaceAsync(_tx.FromAddress))
                throw new NodeStateFaultException("This node is reading as much contract code as it does at once: send the transaction again shortly.");
            _holdsPlace = true;
            try { WithinAllowance(); }
            catch { Leave(); throw; }
            _code ??= LedgerIntegrityRules.StoredCodeDigest(SmartContractDeployBinding.ReadPayload(_tx.Data, _height).ContractUID);
            _entered = true;
        }

        /// <summary>
        /// Reads, where a rule asks it of them (LedgerIntegrityRules.DispatchAsksWhetherVaults), whether the contracts the transaction
        /// names are vaults, a turn at a time (<see cref="MostUnitsPerTurn"/>): then the place goes to whoever is next in line, and
        /// what was read counts for the sender, which is read no more for once its allowance is used up. A transaction may name 25,
        /// and each may take a second. The rules find the answers kept. Nothing to read: nothing is done, and no place is taken.
        /// </summary>
        public async Task ReadVaultChecksAsync(long height)
        {
            if (!LedgerIntegrityRules.DispatchAsksWhetherVaults(_tx, height)) return;
            foreach (var named in LedgerIntegrityRules.VaultChecksToRead(_tx))
            {
                if (VBTCService.VaultAnswerKept(named)) continue; // the same code as one just read
                await EnterForNextAsync();
                VBTCService.IsVbtcV2ContractHeader(named);
            }
        }

        /// <summary>
        /// What BtcLegacyFreeze.Refusal says of <paramref name="tx"/> once the code of <paramref name="unread"/> is read, the vaults it had yet to
        /// know whether they are frozen (a transaction may name a lock and not its vault): in the same turns, for the sender, and in a place to
        /// the end, as code that fails is read again when it is asked about again. <paramref name="reads"/>: the transaction's own
        /// (<see cref="For"/>); null when no other rule reads code for it.
        /// </summary>
        public static async Task<string?> FreezeRefusalAsync(ContractAdmissionReads? reads, Transaction tx, IReadOnlyList<string> unread, long height)
        {
            using var own = reads == null ? new ContractAdmissionReads(tx, height) : null;
            foreach (var vault in unread)
            {
                if (!VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.HasCodeToRead(vault, height)) continue; // the same code as one just read
                await (reads ?? own!).EnterForNextAsync();
                VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.IsFrozenForItsCode(vault, height);
            }
            return VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.Refusal(tx, height);
        }

        /// <summary>Holds a place for the next contract's code: the one it has, or once a turn's worth was read in it (<see cref="MostUnitsPerTurn"/>) a new one in line.</summary>
        private async Task EnterForNextAsync()
        {
            if (_holdsPlace && Math.Max(_work.Units, _work.Spent) - _charged >= MostUnitsPerTurn)
            {
                Leave();
                if (!FromABridgeCaster) WithinSendersAllowance();
            }
            await EnterAsync();
        }

        /// <summary>
        /// Whether the transaction names the vault of each lock it draws on, a few hundred at most: one that names more than a few
        /// had its sender found in the bridge's committee before any read (TransactionValidatorService.ContractsNamedRefusal).
        /// </summary>
        private bool FromABridgeCaster => TransactionValidatorService.NamesAVaultForEachLock(_tx.TransactionType)
            && LedgerIntegrityRules.ReferencedContractUids(_tx).Count > VerifiedXCore.Privacy.PrivateTransactionValidatorService.MaxContractsNamed;

        private void WithinSendersAllowance()
        {
            if (UnitsOf(_tx.FromAddress) >= MostUnitsPerSender)
                throw new NodeStateFaultException($"This node has read as much contract code for transactions of {_tx.FromAddress} that were not taken as it does in {SenderWindowSeconds / 60} minutes: send the transaction again later.");
        }

        /// <summary>Gives the place back, with what was read in it counted for the sender; <see cref="EnterAsync"/> may take one again.</summary>
        public void Leave()
        {
            if (!_holdsPlace) return;
            _holdsPlace = false;
            ChargeRead();
            lock (Line)
            {
                if (ReadingFor[_tx.FromAddress] == 1) ReadingFor.Remove(_tx.FromAddress);
                else ReadingFor[_tx.FromAddress]--;
                _reading--;
                if (Waiting.Count == 0) return;
                var next = Waiting.MinBy(Next)!;
                Waiting.Remove(next);
                Take(next.Sender);
                next.Placed.SetResult(true);
            }
        }

        /// <summary>The order the waiting are read in: how many of the sender's transactions are read now, what was read for it lately, and who came first.</summary>
        private static (int, long, long) Next(Waiter waiter)
        {
            lock (Tally)
                return (ReadingFor.GetValueOrDefault(waiter.Sender), Senders.TryGet(waiter.Sender, out var reads) && TimeUtil.GetTime() - reads.Since < SenderWindowSeconds ? reads.Read : 0, waiter.Arrived);
        }

        private static void Take(string sender)
        {
            _reading++;
            ReadingFor[sender] = ReadingFor.GetValueOrDefault(sender) + 1;
        }

        private static async Task<bool> PlaceAsync(string sender)
        {
            Waiter waiter;
            lock (Line)
            {
                if (_reading < Places) // then nobody waits
                {
                    Take(sender);
                    return true;
                }
                waiter = new Waiter(sender, ++_arrivals, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                Waiting.Add(waiter);
                if (Waiting.Count > MostWaiting)
                {
                    var last = Waiting.MaxBy(Next)!;
                    Waiting.Remove(last);
                    last.Placed.SetResult(false);
                }
            }
            using var waited = new CancellationTokenSource();
            await Task.WhenAny(waiter.Placed.Task, Task.Delay(PlaceWaitMs, waited.Token));
            waited.Cancel();
            lock (Line)
                if (Waiting.Remove(waiter)) return false;
            return await waiter.Placed.Task;
        }

        /// <summary>
        /// Counts what was read since the last count: what the block's rules count for it, or what its reads really spent where
        /// that is more (a read a limit stopped, a check whether a contract is a vault).
        /// </summary>
        private void ChargeRead()
        {
            var read = Math.Max(_work.Units, _work.Spent);
            if (!_entered || read <= _charged) return;
            Charge(_tx.FromAddress, _tx.Hash, _state, _charged, read, WasTaken(_tx.Hash));
            _charged = read;
        }

        /// <summary>Whether this node's pool holds the transaction, or a recent block does: it was taken, so judging it again uses up nothing of its sender's.</summary>
        private static bool WasTaken(string? hash)
        {
            try { return !string.IsNullOrEmpty(hash) && (Globals.MemBlocks.ContainsKey(hash) || TransactionData.GetPool().Exists(x => x.Hash == hash)); }
            catch { return false; }
        }

        public void Dispose()
        {
            Leave();
            ChargeRead();
            _work.Dispose();
        }

        /// <summary>The units <paramref name="sender"/>'s transactions have used of its allowance now.</summary>
        internal static long UnitsOf(string sender)
        {
            lock (Tally)
                return Senders.TryGet(sender, out var reads) && TimeUtil.GetTime() - reads.Since < SenderWindowSeconds ? reads.Units : 0;
        }

        /// <summary>
        /// Whether the transaction <paramref name="hash"/>, judged against <paramref name="state"/>, has been read for as often as it is
        /// since it last reached the pool. A state is the count of blocks whose state was applied (<see cref="CacheTip"/>), not the tip's
        /// height: a block is the tip before its state is applied, and after a reorganisation the heights come again.
        /// </summary>
        private static bool ReadAsOftenAsItIs(string hash, long state)
        {
            lock (Tally)
                return Transactions.TryGet(hash, out var tx) && TimeUtil.GetTime() - tx.Since < SenderWindowSeconds && tx.AsOftenAsItIs(state);
        }

        /// <summary>
        /// What a producer's pass over its pool read for a transaction of <paramref name="sender"/> that was then not taken (PoolContractReads):
        /// used up, and not given back when it is pooled again. <paramref name="changed"/>: the transaction, where code that can
        /// change refused it after it was accepted: it is not judged again for admission in this window, or anyone could have it
        /// accepted and refused, and its sender's allowance used up, over and over.
        /// </summary>
        internal static void ChargeRefused(string sender, long units, string? changed = null)
        {
            lock (Tally)
            {
                var reads = ReadsOf(sender);
                reads.Units = ContractReadWork.Add(reads.Units, units);
                reads.Read = ContractReadWork.Add(reads.Read, units);
                if (!string.IsNullOrEmpty(changed)) ReadsOfOne(sender, changed, reads).States = MostStatesRead + 1;
            }
        }

        private static SenderReads ReadsOf(string sender)
        {
            var now = TimeUtil.GetTime();
            if (!Senders.TryGet(sender, out var reads) || now - reads.Since >= SenderWindowSeconds)
                Senders.Set(sender, reads = new SenderReads { Since = now });
            return reads;
        }

        private static TransactionReads ReadsOfOne(string sender, string hash, SenderReads reads)
        {
            if (!Transactions.TryGet(hash, out var tx) || tx.Since != reads.Since || tx.Sender != sender)
                Transactions.Set(hash, tx = new TransactionReads { Sender = sender, Since = reads.Since });
            return tx;
        }

        /// <summary>
        /// One judgement of the transaction, against <paramref name="state"/>, has read <paramref name="now"/> units, <paramref name="before"/>
        /// of them counted already. <paramref name="taken"/>: it is in the pool or in a block, and uses up nothing.
        /// </summary>
        private static void Charge(string sender, string hash, long state, long before, long now, bool taken)
        {
            lock (Tally)
            {
                var reads = ReadsOf(sender);
                var tx = ReadsOfOne(sender, hash, reads);
                if (before == 0 && state > tx.State) (tx.State, tx.Times, tx.States) = (state, 0, tx.States + 1);
                if (before == 0) tx.Times++;
                reads.Read = ContractReadWork.Add(reads.Read, now - before);
                tx.Read = Math.Max(tx.Read, now);
                if (taken || now <= tx.Charged) return;
                reads.Units = ContractReadWork.Add(reads.Units, now - tx.Charged);
                tx.Charged = now;
            }
        }

        /// <summary><paramref name="tx"/> is in the pool: what was read for it no longer counts against its sender.</summary>
        public static void NotePooled(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.Hash)) return;
            lock (Tally)
            {
                if (!Transactions.TryGet(tx.Hash, out var read)) return;
                if (Senders.TryGet(read.Sender, out var reads) && reads.Since == read.Since)
                    reads.Units = Math.Max(0, reads.Units - read.Charged);
                read.Charged = 0;
                (read.State, read.Times, read.States) = (-1, 0, 0);
            }
        }

        /// <summary>
        /// A copy of <paramref name="tx"/>, judged while another of its copies reached the pool, was refused, and it was taken out of the pool
        /// again. Where its code can answer otherwise later, what was read for it is used up and it is not judged again for
        /// admission in this window, as after a producer's pass (<see cref="ChargeRefused"/>): it could be pooled and refused over and over.
        /// One in a block already (<see cref="Globals.MemBlocks"/>) cannot be, and uses up nothing.
        /// </summary>
        public static void NoteRefusedFromPool(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx.Hash) || Globals.MemBlocks.ContainsKey(tx.Hash)) return;
            lock (Tally)
            {
                if (!CodeCanChange(tx.Hash) || !Transactions.TryGet(tx.Hash, out var read) || !Senders.TryGet(read.Sender, out var reads) || reads.Since != read.Since) return;
                reads.Units = ContractReadWork.Add(reads.Units, Math.Max(0, read.Read - read.Charged));
                (read.Charged, read.States) = (Math.Max(read.Charged, read.Read), MostStatesRead + 1);
            }
        }

        /// <summary>Tests only: forgets every sender's allowance and every transaction's units, as a restart does.</summary>
        internal static void Forget()
        {
            lock (Tally) { Senders.Clear(); Transactions.Clear(); }
            BlockUnits.Clear();
        }
    }
}
