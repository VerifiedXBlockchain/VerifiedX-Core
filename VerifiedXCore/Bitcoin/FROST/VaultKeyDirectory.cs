using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>vBTC V2 contracts on chain with the FROST group key each one's code carries, looked up by either.</summary>
    public sealed class VaultKeys
    {
        private readonly Dictionary<string, string> _keyOf = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _carrying = new(StringComparer.Ordinal);
        private readonly Func<string, bool> _onChain;

        /// <summary><paramref name="onChain"/>: whether a contract looked at earlier is still there when it is asked for.</summary>
        internal VaultKeys(Func<string, bool>? onChain = null) => _onChain = onChain ?? (_ => true);

        internal void Add(string scUid, string? groupKey)
        {
            lock (_keyOf)
            {
                // Looked at once more: a contract made again under the UID of one that was taken back.
                if (_keyOf.Remove(scUid, out var before) && _carrying.TryGetValue(FrostKeyShareBinding.NormalizeKey(before), out var carried)) carried.Remove(scUid);
                _keyOf[scUid] = groupKey ?? string.Empty;
                var key = FrostKeyShareBinding.NormalizeKey(groupKey);
                if (key.Length == 0) return;
                if (!_carrying.TryGetValue(key, out var vaults)) _carrying[key] = vaults = new List<string>(1);
                vaults.Add(scUid);
            }
        }

        /// <summary>The group key the contract's code carries, as it spells it; null when the contract is no vBTC V2 contract on chain.</summary>
        public string? KeyOf(string? scUid)
        {
            string? key = null;
            lock (_keyOf) if (scUid == null || !_keyOf.TryGetValue(scUid, out key)) return null;
            return _onChain(scUid) ? key : null;
        }

        /// <summary>The contracts whose code carries <paramref name="groupKey"/>, in any spelling (<see cref="FrostKeyShareBinding.NormalizeKey"/>), by UID.</summary>
        public List<string> Carrying(string? groupKey)
        {
            var key = FrostKeyShareBinding.NormalizeKey(groupKey);
            var carrying = new List<string>();
            lock (_keyOf) if (key.Length > 0 && _carrying.TryGetValue(key, out var vaults)) carrying.AddRange(vaults);
            return carrying.Where(_onChain).OrderBy(u => u, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Every group key carried (<see cref="FrostKeyShareBinding.NormalizeKey"/>), as it is now: what becomes of the state afterwards
        /// takes none out, as it does of the lookups above. The key of a contract that is gone can be among them.
        /// </summary>
        public List<string> All()
        {
            lock (_keyOf) return _carrying.Keys.ToList();
        }

        /// <summary>The same lookups over vaults and keys the caller has.</summary>
        public static implicit operator VaultKeys(List<(string ScUid, string GroupKey)> vaults)
        {
            var keys = new VaultKeys();
            foreach (var (scUid, groupKey) in vaults) keys.Add(scUid, groupKey);
            return keys;
        }
    }

    /// <summary>
    /// The <see cref="VaultKeys"/> of the chain, kept by this node. Which contracts carry a key can be answered only once every contract
    /// has been looked at, and how many there are, and what their code does, is up to whoever makes them. So the contracts are gone over
    /// once, in the order they were made, a step at a time with a rest after each, and from then on each question takes in only those
    /// made since: a vault's code never changes and no other contract becomes a vault (LedgerIntegrityRules.VaultCodeUnchanged,
    /// VaultNotCreatedByRewrite). A vault the chain watches is not read at all: its key was recorded when it was made.
    ///
    /// Until all have been looked at there is no answer (<see cref="NotReadYetException"/>), and a key share is bound to nothing:
    /// a list with one of two carriers missing names the other one as the only one.
    /// </summary>
    internal static class VaultKeyDirectory
    {
        /// <summary>Not every contract on chain has been looked at yet.</summary>
        internal sealed class NotReadYetException : InvalidOperationException
        {
            public NotReadYetException(string message) : base(message) { }
        }

        /// <summary>How long a step goes on for; it looks at one contract at least.</summary>
        internal const int StepMs = 250;
        /// <summary>After a step that did not finish nothing is read for this many times as long as it took, whoever asks: a quarter of one core at most.</summary>
        internal const int RestFactor = 3;
        /// <summary>
        /// How often code that fails to run is tried before it is taken as no vault's, that of the contracts there were when the pass began.
        /// A contract made since holds up no answer once it was looked at (failing code costs its maker one fee). All are tried again later.
        /// </summary>
        internal const int TriesAtOnce = 3;
        private const long FirstRetryMs = 60_000, LongestRetryMs = 3_600_000;

        /// <summary>This process's clock for the steps, the rests and the later tries. (Tests move it.)</summary>
        internal static Func<long> ClockMs = () => Environment.TickCount64;

        private static readonly object Gate = new();
        private static (object? Store, long TimesTakenBack) _of;
        private static VaultKeys _keys = Empty();
        private static long _lookedAtThrough;
        /// <summary>Contracts whose code failed to run, by when each is tried again: a fault of this node that passes must not hide a vault for good.</summary>
        private static readonly PriorityQueue<(string ScUid, int Tries, bool HoldsUp), long> _failed = new();
        /// <summary>How many of them there is no answer without: those there were when the pass began, not tried <see cref="TriesAtOnce"/> times yet.</summary>
        private static int _holdingUp;
        private static long _thereThrough;
        /// <summary>Every contract has been looked at.</summary>
        private static bool _all;
        /// <summary>There is something left to do now, a later try of a contract that failed included.</summary>
        private static bool _more;
        private static long _restUntil;

        /// <summary>
        /// The keys of every vBTC V2 contract on chain. Takes one step at most to get there, and throws <see cref="NotReadYetException"/>
        /// when that was not enough; <see cref="KeepReadingAsync"/> then goes on. A fault of this node while it reads is thrown on.
        /// </summary>
        public static VaultKeys Read()
        {
            lock (Gate)
            {
                if (_all || ClockMs() >= _restUntil) Step();
                if (_all) return _keys;
                throw new NotReadYetException($"this node has not looked at every contract on chain yet (it has up to number {_lookedAtThrough}); it goes on by itself, ask again in a while");
            }
        }

        private static VaultKeys Empty() => new(scUid => SmartContractStateTrei.GetSmartContractHeader(scUid) != null);

        private static (object? Store, long TimesTakenBack) StateNow() => (DbContext.DB_SmartContractStateTrei, StateData.TimesTakenBack);

        /// <summary>The state is being rebuilt or restored, or waits for it: contracts that are on chain are not in it. (Marked before the first is removed.)</summary>
        private static bool StateIsPartial() => StateTreiStatusService.GetStatus() is { } status && (status.RebuildInProgress == true || status.RestoreDestroyed == true);

        private static void Step()
        {
            var from = ClockMs();
            var resting = from < _restUntil;
            _all = false; // unless this step gets to the end: a fault on the way leaves it so
            _more = true;
            try
            {
                if (StateIsPartial()) return;
                var state = StateNow();
                if (!state.Equals(_of))
                {
                    // Taken back or replaced: gone over again from the first contract. What was read of each one's code is still kept.
                    (_of, _keys, _lookedAtThrough, _holdingUp, _thereThrough) = (state, Empty(), 0, 0, SmartContractStateTrei.LastId());
                    _failed.Clear();
                }
                var one = false;
                bool Another() => !one || ClockMs() - from < StepMs;

                foreach (var contract in SmartContractStateTrei.HeadersAfter(_lookedAtThrough))
                {
                    if (!Another()) return;
                    LookAt(contract, 0);
                    _lookedAtThrough = contract.Id;
                    one = true;
                }
                // Those that failed: at once while there is no answer without them, the others when they are due.
                bool Due() => _failed.TryPeek(out _, out var due) && due <= from;
                while (Due() && (_holdingUp > 0 || !resting) && Another())
                {
                    TryAgain(_failed.Dequeue());
                    one = true;
                }
                // Not when the state was taken back while it was read: the end of an emptied store is not the last contract.
                _all = _holdingUp == 0 && !StateIsPartial() && state.Equals(StateNow());
                _more = !_all || Due();
            }
            finally { if (_more) _restUntil = Math.Max(_restUntil, ClockMs() + RestFactor * (ClockMs() - from)); }
        }

        private static void TryAgain((string ScUid, int Tries, bool HoldsUp) contract)
        {
            if (contract.HoldsUp) _holdingUp--;
            try
            {
                if (SmartContractStateTrei.GetSmartContractHeader(contract.ScUid) is { } header) LookAt(header, contract.Tries);
            }
            catch
            {
                if (contract.HoldsUp) _holdingUp++;
                _failed.Enqueue(contract, 0);
                throw;
            }
        }

        private static void LookAt(SmartContractHeader contract, int triesBefore)
        {
            var failed = false;
            string? key = null;
            if (BtcAttestBalance.IsAttestedVault(contract.SmartContractUID))
                key = BtcAttestStore.ScriptRowsForVault(contract.SmartContractUID).FirstOrDefault()?.GroupKeyHex; // the key it was made with
            if (string.IsNullOrEmpty(key))
            {
                var vault = VBTCChainView.FromState(contract.CodeOnly(), out failed);
                if (vault == null && !failed) return;
                key = vault?.Feature.FrostGroupPublicKey;
            }
            if (!failed) { _keys.Add(contract.SmartContractUID, key); return; }
            var tries = triesBefore + 1;
            var holdsUp = tries < TriesAtOnce && contract.Id <= _thereThrough;
            if (holdsUp) _holdingUp++;
            _failed.Enqueue((contract.SmartContractUID, tries, holdsUp),
                holdsUp ? 0 : ClockMs() + (tries < TriesAtOnce ? 0 : Math.Min(FirstRetryMs << Math.Min(tries - TriesAtOnce, 20), LongestRetryMs)));
        }

        /// <summary>
        /// Goes on with what a question began (<see cref="Read"/>) until every contract has been looked at, a step at a time with its rest.
        /// A node nobody asks (it holds no key share) reads nothing.
        /// </summary>
        public static async Task KeepReadingAsync(CancellationToken cancellationToken = default)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var wait = 5_000L;
                if (Volatile.Read(ref _more))
                {
                    try
                    {
                        DbBackgroundWork.Run(() => { try { Read(); } catch (NotReadYetException) { } });
                        if (Volatile.Read(ref _more) && !StateIsPartial()) wait = Math.Clamp(Volatile.Read(ref _restUntil) - ClockMs(), 50, wait);
                    }
                    catch (Exception ex) { ErrorLogUtility.LogError($"The vaults' group keys could not be read: {ex.Message}", "VaultKeyDirectory.KeepReadingAsync()"); }
                }
                try { await Task.Delay((int)wait, cancellationToken); } catch (OperationCanceledException) { return; }
            }
        }

        internal static void ResetForTests()
        {
            lock (Gate)
            {
                (_of, _keys, _lookedAtThrough, _holdingUp, _thereThrough, _all, _more, _restUntil) = (default, Empty(), 0, 0, 0, false, false, 0);
                _failed.Clear();
            }
        }
    }
}
