using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A V6 validator change waits the contract's delay (48 hours) after it was approved, and a suspended seat can be back by
    /// then, or any time later. Two of them taken off and back leave the list to a group under a third of the seats, so no
    /// change takes a seat off that the reference still counts. The seats come from blocks applied to the state, over periods
    /// with production's ratios; the contract is played by <see cref="V6Contract"/>, which checks signatures, order,
    /// thresholds and the admin nonce as vBTCb.sol does.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseStaleValidatorChangeTests : IDisposable
    {
        private const long Day = 600;                         // one change point; the other periods keep production's ratios to it
        private const long Seats = 3 * Day;                   // the first change point
        private const string Address = "0x5a5a6eBf35F0aDAEeC02D06a0dE77E790F132D00";

        private sealed record V(PrivateKey Key, string Pub, string Vfx, string Base, string Ip);

        private readonly string _root;
        private readonly string? _priorPath = Globals.CustomPath;
        private readonly (string, Block, bool, bool, bool) _priorNode = (Globals.ValidatorAddress, Globals.LastBlock, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers);
        private readonly (string, int) _priorContract = (BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId);
        private readonly System.Net.Http.IHttpClientFactory? _priorFactory = Globals.HttpClientFactory;
        private readonly Func<DateTime> _priorClock = BaseValidatorSyncService.Clock;
        private readonly Dictionary<System.Reflection.FieldInfo, object?> _saved = new();
        private readonly Dictionary<string, string> _at = new();
        private readonly List<V> _all = new();
        private BaseSignerSetTests.ValidatorNetwork _network = null!;
        private V6Contract _contract = null!;
        private TimeSpan _clock = TimeSpan.Zero;
        private bool _seatSignatures = true;

        private void Set(string name, object v)
        {
            var f = typeof(Globals).GetField(name)!;
            if (!_saved.ContainsKey(f)) _saved[f] = f.GetValue(null);
            f.SetValue(null, v);
        }

        public BaseStaleValidatorChangeTests()
        {
            _root = Path.Combine(Path.GetTempPath(), $"stalechange_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            DbContext.Initialize();
            Set("ValidatorBondHeight", 200L); Set("ValidatorBondGrandfatherHeight", 180L);
            Set("VaultBurnRuleHeight", long.MaxValue); Set("BitcoinAttestationRecordHeight", long.MaxValue);
            Set("SeatPopulationHeight", Seats); Set("SeatAnchorHeight", 250L); Set("SeatAgeBlocks", 300L);
            Set("SeatChangePointBlocks", Day); Set("SeatSignOfLifeBlocks", 3 * Day); Set("SeatSuspendBlocks", 3 * Day); Set("SeatSuspendedExitBlocks", 28 * Day);
            foreach (var h in new[] { "TrustModelRepairHeight", "KeptSeatsHoldJoinsHeight", "BaseListReferenceRuleHeight", "CeremonyLivenessHeight", "ClockedReturnReferenceHeight",
                         "ExitClockTimeAwayHeight", "OutageRowsBoundHeight", "SeatReturnsUnpacedHeight", "BaseBridgeV6Height", "SeatRolesHeight" }) Set(h, Seats);
            Globals.LastBlock = new Block { Height = 148 };
            BaseBridgeService.ContractAddress = Address;
            BaseBridgeService.BaseChainId = 8453;
            BaseValidatorSyncService.Clock = () => DateTime.UtcNow + _clock;
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
        }

        public void Dispose()
        {
            System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
            BaseBridgeService.ReadSignerViewForTests = null;
            BaseBridgeService.ReadPendingRemovalForTests = null;
            BaseValidatorSyncService.SubmitForTests = null;
            BaseRemovalProposal.AttemptForTests = null;
            BaseRemovalProposal.ForgetForTests();
            BaseValidatorSyncService.PendingChangeEtaForTests = null;
            BaseValidatorSyncService.PendingChangeForTests = null;
            ForgetReads();
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            BaseValidatorSyncService.ForgetSeatsAhead();
            BaseValidatorSyncService.SeatsAheadKept = _priorKept;
            BaseValidatorSyncService.Clock = _priorClock;
            Globals.HttpClientFactory = _priorFactory;
            (BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId) = _priorContract;
            foreach (var (f, v) in _saved) f.SetValue(null, v);
            (Globals.ValidatorAddress, Globals.LastBlock, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers) = _priorNode;
            VBTCValidatorRegistry.InvalidateCache();
            BaseSignerSetPolicy.ForgetEjections();
            BaseSignerSetPolicy.ForgetContacts();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorPath;
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private readonly int _priorKept = BaseValidatorSyncService.SeatsAheadKept;

        private static void ForgetReads()
        {
            BaseValidatorSyncService.SignerViewCache = null;
            BaseValidatorSyncService.PendingCache = null;
            BaseValidatorSyncService.PendingChangeCache = null;
        }

        // ── The contract ────────────────────────────────────────────────────────────────────────────────────

        /// <summary>vBTCb.sol's validator change, removal and cancellation, as far as the list goes. Each call is signed for one admin nonce.</summary>
        private sealed class V6Contract
        {
            public const long Delay = 48 * 3600;
            public List<string> Validators = new();
            public BigInteger Nonce = 5;
            public List<string> Add = new(), Remove = new();
            public long Eta;
            public (List<string> Validators, long Eta)? Removal;
            public long RemovalHeight = 1;
            public BigInteger? RemovalNonce;                                          // RemovalProposed's; null for one a test puts there itself
            public readonly List<string> Calls = new();

            public static int Need(int n) => Math.Max(2, (n * 2 + 2) / 3);           // _recalculateThresholds
            public static int Veto(int n) => n - Need(n) + 1;                         // requiredVetoSignatures

            /// <summary>Time passes on Base: what is pending comes due that much sooner.</summary>
            public void Pass(TimeSpan time)
            {
                if (Eta != 0) Eta -= (long)time.TotalSeconds;
                if (Removal is { } r)
                {
                    Removal = (r.Validators, r.Eta - (long)time.TotalSeconds);
                    // Time goes by here in that the eta comes closer. A removal's own never changes, and what the nodes keep of one goes by it: it is the same one still.
                    var kept = DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.Models.BaseRemovalOverride>("rsrv_base_removal_override");
                    foreach (var row in kept.FindAll().Where(row => row.BoundTo != null).ToList()) { row.BoundTo = null; kept.Update(row); }
                    BaseRemovalProposal.ForgetForTests();
                }
                ForgetReads();
            }

            /// <summary>_countSignatures: a validator's signature above the last one counted.</summary>
            private int Signed(byte[] digest, List<byte[]> signatures)
            {
                var (last, count) = ("", 0);
                foreach (var s in signatures)
                {
                    var signer = ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(s), personalMessage: false)?.ToLowerInvariant() ?? "";
                    if (!Validators.Contains(signer) || string.CompareOrdinal(signer, last) <= 0) continue;
                    (last, count) = (signer, count + 1);
                }
                return count;
            }

            public Task<string?> Send(string function, object[] args)
            {
                ForgetReads();
                switch (function)
                {
                    case "proposeValidatorChange":
                    {
                        var (add, remove, height) = ((List<string>)args[0], (List<string>)args[1], (long)(BigInteger)args[2]);
                        if (Eta != 0) return Reverts("ChangeAlreadyPending");
                        if (Signed(VbtcbTypedData.ProposeValidatorChangeDigest(add, remove, height, Nonce, BaseBridgeService.BaseChainId, Address), (List<byte[]>)args[3]) < Need(Validators.Count)) return Reverts("NotEnoughSignatures");
                        var seats = (List<byte[]>)args[4];
                        for (var i = 0; i < add.Count; i++)
                            if (ValidatorEthKeyService.RecoverSigner(VbtcbTypedData.AcceptSeatDigest(add[i], height, Nonce, BaseBridgeService.BaseChainId, Address), "0x" + Convert.ToHexString(seats[i]), personalMessage: false)?.ToLowerInvariant() != add[i])
                                return Reverts("NewValidatorDidNotSign");
                        (Add, Remove, Eta) = (add, remove, TimeUtil.GetTime() + Delay);
                        break;
                    }
                    case "proposeRemoval":
                    {
                        var (names, height) = ((List<string>)args[0], (long)(BigInteger)args[1]);
                        if (Removal != null) return Reverts("RemovalAlreadyPending");
                        if (Signed(VbtcbTypedData.ProposeRemovalDigestV6(names.ToArray(), height, Nonce, BaseBridgeService.BaseChainId, Address), (List<byte[]>)args[2]) < Math.Max(2, Validators.Count / 2 + 1)) return Reverts("NotEnoughSignatures");
                        (Removal, RemovalHeight, RemovalNonce) = ((names, TimeUtil.GetTime() + Delay), height, Nonce);
                        break;
                    }
                    case "executeRemoval":
                        if (Removal is not { } due || TimeUtil.GetTime() < due.Eta) return Reverts("DelayNotElapsed");
                        (Validators, Removal) = (Validators.Except(due.Validators).ToList(), null);
                        break;
                    case "executeValidatorChange":
                        if (Eta == 0 || TimeUtil.GetTime() < Eta) return Reverts("DelayNotElapsed");
                        Execute();
                        break;
                    case "cancelPendingKinds":
                    {
                        var kinds = (int)(BigInteger)args[0];
                        if ((kinds & ((Eta != 0 ? 8 : 0) | (Removal != null ? 4 : 0))) == 0) return Reverts("NothingPending");
                        if (Signed(VbtcbTypedData.CancelPendingKindsDigest(kinds, Nonce, BaseBridgeService.BaseChainId, Address, 6), (List<byte[]>)args[1]) < Veto(Validators.Count)) return Reverts("NotEnoughSignatures");
                        if ((kinds & 8) != 0) (Add, Remove, Eta) = (new(), new(), 0);
                        if ((kinds & 4) != 0) Removal = null;
                        Calls.Add($"cancelled {kinds}");
                        Nonce++;
                        return Task.FromResult<string?>("0xtx");
                    }
                    default: return Reverts(function);
                }
                Calls.Add(function);
                Nonce++;
                return Task.FromResult<string?>("0xtx");
            }

            public void Execute()
            {
                Validators = Validators.Except(Remove).Union(Add).ToList();
                (Add, Remove, Eta) = (new(), new(), 0);
            }

            private Task<string?> Reverts(string why) { Calls.Add("reverted: " + why); throw new InvalidOperationException(why); }
        }

        // ── The chain ───────────────────────────────────────────────────────────────────────────────────────

        private V NewV()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var v = new V(key, pub, AccountData.GetHumanAddress(pub), BaseSignerSetPolicy.BaseAddressOf(pub).ToLowerInvariant(), $"10.3.{_all.Count / 200}.{_all.Count % 200 + 1}");
            AccountData.GetAccounts().InsertSafe(new Account { Address = v.Vfx, PublicKey = v.Pub, PrivateKey = "0" + key.secret.ToString("x") });
            _all.Add(v);
            _at[v.Ip] = v.Vfx;
            return v;
        }

        private List<V> New(int n) => Enumerable.Range(0, n).Select(_ => NewV()).ToList();

        private static Transaction Tx(V v, TransactionType type)
        {
            var tx = new Transaction { Timestamp = TimeUtil.GetTime(), FromAddress = v.Vfx, ToAddress = v.Vfx, Amount = 0M, Fee = 0M, Nonce = 0, TransactionType = type,
                Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Vfx, IPAddress = v.Ip, FrostPublicKey = v.Pub, IsS3C = false, Operator = "" }) };
            tx.Build();
            tx.Signature = "x";
            return tx;
        }

        private (long Height, string Hash) _mined = (0, "h0");

        /// <summary>A block at this height, linked to the chain below it: the heights since the last one hold empty blocks, as a chain has no gaps.</summary>
        private Block Mine(long height, IEnumerable<Transaction>? txs = null)
        {
            Block Next(long h, List<Transaction> with)
            {
                var b = new Block { Height = h, Hash = $"b{h}-{Guid.NewGuid():N}", PrevHash = _mined.Hash, StateRoot = "r" + h, Timestamp = TimeUtil.GetTime(), Transactions = with };
                _mined = (h, b.Hash);
                return b;
            }
            var blocks = new List<Block>();
            while (_mined.Height + 1 < height) blocks.Add(Next(_mined.Height + 1, new List<Transaction>()));
            blocks.Add(Next(height, (txs ?? Array.Empty<Transaction>()).ToList()));
            BlockchainData.GetBlocks().InsertBulk(blocks);
            return blocks[^1];
        }

        private async Task Apply(long height, IEnumerable<Transaction>? txs = null)
        {
            var b = Mine(height, txs);
            Assert.True(await StateData.UpdateTreis(b));
            Globals.LastBlock = b;
            ForgetReads();
        }

        private static IEnumerable<Transaction> Life(IEnumerable<V> who) => who.Select(v => Tx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
        private static long Tip => Globals.LastBlock.Height;
        private static HashSet<string> P() => ValidatorSeats.SetAt(ValidatorSeats.ChangePointAtOrBelow(Tip))!.Members.ToHashSet();
        private static ValidatorSeatRow Row(V v) => ValidatorSeats.Row(v.Vfx)!;

        /// <summary>The seats at the first change point, all of them on the contract; <paramref name="late"/> are bonded later and queue.</summary>
        private async Task Start(List<V> seats, List<V>? late = null)
        {
            late ??= new List<V>();
            Mine(150, seats.Select(v => Tx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)));
            foreach (var v in seats.Concat(late)) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Vfx, Balance = 5_010M, Nonce = 0 });
            await Apply(200); await Apply(201);
            await Apply(300, late.Select(v => Tx(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER)));
            Mine(Seats - 100, Life(seats));
            await Apply(Seats);
            Assert.Equal(seats.Count, P().Count);

            _contract = new V6Contract { Validators = seats.Select(v => v.Base).OrderBy(a => a, StringComparer.Ordinal).ToList() };
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(new BaseBridgeService.SignerView(
                _contract.Validators.ToList(), VbtcbTypedData.MessageVersionV6, V6Contract.Need(_contract.Validators.Count), _contract.Nonce, SeatSignatures: _seatSignatures));
            BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(_contract.Removal is { } r
                ? new BaseBridgeService.PendingRemoval(r.Validators, Array.Empty<string>(), r.Eta, _contract.RemovalHeight) { Nonce = 3 }
                : new BaseBridgeService.PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0));
            BaseValidatorSyncService.PendingChangeForTests = () => Task.FromResult<BaseValidatorSyncService.PendingChangeV6?>(new BaseValidatorSyncService.PendingChangeV6(_contract.Add, _contract.Remove, _contract.Eta));
            BaseValidatorSyncService.PendingChangeEtaForTests = () => Task.FromResult<BigInteger?>(_contract.Eta);
            BaseValidatorSyncService.SubmitForTests = (f, a) => _contract.Send(f, a);
            BaseRemovalProposal.AttemptForTests = _ => Task.FromResult(_contract.RemovalNonce);
            _network = new BaseSignerSetTests.ValidatorNetwork(_at);
            Globals.HttpClientFactory = _network;
        }

        /// <summary>The next change point, with a sign of life from <paramref name="live"/> shortly before it, and then the blocks that settle it.</summary>
        private async Task NextChangePoint(IEnumerable<V> live, bool settled = true)
        {
            var next = ValidatorSeats.ChangePointAtOrBelow(Tip) + Day;
            await Apply(next - 200, Life(live));
            await Apply(next);
            if (settled) await Apply(next + BaseSignerSetPolicy.SettleBlocks);
        }

        /// <summary>
        /// One pass of the validator loop on each of these nodes, as ValidatorSyncLoop runs it, every ten minutes until a pass sends
        /// something or <paramref name="hours"/> have gone by. The validators in turn come later in the change point's blocks.
        /// </summary>
        private async Task Loops(IEnumerable<V> nodes, double hours = 6)
        {
            var calls = _contract.Calls.Count;
            var running = nodes.ToList();
            for (var pass = 0; pass <= hours * 6 && _contract.Calls.Count == calls; pass++)
            {
                foreach (var v in running)
                {
                    // A node still answering an earlier question does so as Globals.ValidatorAddress, which the process has one of.
                    foreach (var step in new Func<Task>[] { BaseValidatorSyncService.CancelHostileRemovalAsync, BaseValidatorSyncService.SyncOnceAsync })
                    {
                        Globals.ValidatorAddress = v.Vfx;
                        await step();
                        Assert.True(System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10)));
                    }
                    if (_contract.Calls.Count > calls) break;
                }
                _clock += TimeSpan.FromMinutes(10);
                _contract.Pass(TimeSpan.FromMinutes(10));
                if (Tip + 50 < ValidatorSeats.ChangePointAtOrBelow(Tip) + Day - 300) await Apply(Tip + 50);
            }
        }

        private void Down(IEnumerable<V> nodes) { _network.Down.Clear(); foreach (var v in nodes) _network.Down.Add(v.Ip); }

        /// <summary>The other validators' signatures alone reach the contract's threshold.</summary>
        private bool Independent(IEnumerable<V> group) => _contract.Validators.Except(group.Select(v => v.Base)).Count() >= V6Contract.Need(_contract.Validators.Count);

        private static IEnumerable<string> Bases(IEnumerable<V> who) => who.Select(v => v.Base).OrderBy(a => a, StringComparer.Ordinal);

        /// <summary>The change every node computes now for this list.</summary>
        private BaseSignerSetPolicy.ChangeV6 Due(IEnumerable<string>? list = null, IEnumerable<string>? pendingRemoval = null)
        {
            var changePoint = ValidatorSeats.ChangePointAtOrBelow(Tip);
            return BaseSignerSetPolicy.ChangeTo(changePoint, BaseSignerSetPolicy.TargetV6(changePoint, Tip + 1)!, list ?? _contract.Validators, BaseSignerSetPolicy.DrawSeedV6(changePoint, _contract.Nonce)!, pendingRemoval);
        }

        /// <summary>
        /// One day: the change point, with a sign of life from all but <paramref name="away"/>, and the loops of the others that
        /// are there. The group's nodes answer only for a change that <paramref name="signs"/> picks; a change that is due anyone runs.
        /// </summary>
        private async Task OneDay(List<V> all, List<V> group, IReadOnlyCollection<V> away, Func<BaseSignerSetPolicy.ChangeV6, bool> signs)
        {
            await NextChangePoint(all.Except(away));
            var running = all.Except(group).Except(away).Where(v => _contract.Validators.Contains(v.Base)).ToList();
            for (var calls = -1; calls != _contract.Calls.Count;)
            {
                calls = _contract.Calls.Count;
                var due = _contract.Eta == 0 ? Due() : null;
                if (due is { Empty: true }) break;
                var with = due != null && signs(due);
                Down(away.Concat(with ? new List<V>() : group));
                await Loops(running, hours: due == null || with || running.Count >= V6Contract.Need(_contract.Validators.Count) ? 2 : 0.1);
                if (_contract.Calls.Count == calls && due == null && TimeUtil.GetTime() >= _contract.Eta) await _contract.Send("executeValidatorChange", Array.Empty<object>());
            }
            _contract.Pass(TimeSpan.FromHours(20));
        }

        /// <summary>What a group signs that wants the list for itself: whatever takes one of the others off, or seats only its own.</summary>
        private static Func<BaseSignerSetPolicy.ChangeV6, bool> OnlyWhatServes(List<V> group) => c =>
            c.Remove.Except(Bases(group)).Any() || (c.Remove.Count == 0 && c.Add.Count > 0 && !c.Add.Except(Bases(group)).Any());

        /// <summary>
        /// Days in which <paramref name="nodes"/> alone run the loop, until the list is <paramref name="target"/> and nothing is
        /// pending; <paramref name="wait"/> of them may be off it still. After every call the validators outside <paramref name="group"/> must still reach the threshold without it.
        /// </summary>
        private async Task Settle(List<V> nodes, List<V> group, List<V> live, IEnumerable<V> target, int days = 40, int wait = 0)
        {
            var wanted = Bases(target).ToHashSet();
            for (var day = 0; day < days; day++)
            {
                for (var call = 0; call < 3; call++)
                {
                    var calls = _contract.Calls.Count;
                    await Loops(nodes, hours: 2);
                    Assert.True(Independent(group), $"day {day}: {string.Join(", ", _contract.Calls)}: the list is {_contract.Validators.Count}, {_contract.Validators.Except(Bases(group)).Count()} without the group");
                    if (_contract.Calls.Count == calls) break;
                }
                if (_contract.Eta == 0 && _contract.Removal == null && wanted.IsSupersetOf(_contract.Validators) && wanted.Count - _contract.Validators.Count == wait) return;
                _contract.Pass(TimeSpan.FromHours(22));
                await NextChangePoint(live);
            }
            Assert.True(false, $"after {days} days the list is {_contract.Validators.Count}, not the {wanted.Count}: {string.Join(", ", _contract.Calls)}");
        }

        // ── Tests ───────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// One day in which one of <paramref name="late"/> may enter: the change point, the loops of <paramref name="nodes"/> with
        /// <paramref name="down"/> not answering, and what is due is carried out. The others must reach the threshold without
        /// <paramref name="group"/> after it, whatever is pending.
        /// </summary>
        private async Task NewSeatsDay(IEnumerable<V> live, IEnumerable<V> nodes, IEnumerable<V> down, List<V> group)
        {
            await NextChangePoint(live);
            Down(down);
            await NewSeatsLoops(nodes);
            if (_contract.Eta != 0 && TimeUtil.GetTime() >= _contract.Eta) await _contract.Send("executeValidatorChange", Array.Empty<object>());
            var (reference, counted) = (ValidatorSeats.AllRows().Count(ValidatorSeats.InReference), group.Count(v => ValidatorSeats.Row(v.Vfx) is { } row && ValidatorSeats.InReference(row)));
            Assert.True(3 * counted < reference, $"the group has {counted} of {reference} seats");
            Assert.True(Independent(group), $"the list is {_contract.Validators.Count}, {_contract.Validators.Except(Bases(group)).Count()} without the group: {string.Join(", ", _contract.Calls)}");
            _contract.Pass(TimeSpan.FromHours(22));
        }

        private Task NewSeatsLoops(IEnumerable<V> nodes) => Loops(nodes.Where(v => _contract.Validators.Contains(v.Base)).ToList(), hours: 1.2);

        /// <summary>
        /// Seven validators, two of them a group's, and three new seats: two of the others', which cannot be reached at first, and
        /// one of the group's, which signs. It is not seated without the two, by the loops or by a validator that asks for it itself:
        /// eight with three of the group's on it could change nothing without them again. Once the two answer they go on, and then
        /// the group's.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]                                             // the group's was there first, silent until the other two are there
        public async Task NewSeatsThatDoNotAnswer_AreWaitedFor_BeforeAGroupsGoesOn(bool groupsFirst)
        {
            var (honest, group, late) = (New(groupsFirst ? 8 : 5), New(2), New(3));
            var (theirNew, ourNew) = groupsFirst ? (late[0], late.Skip(1).ToList()) : (late[2], late.Take(2).ToList());
            var theirs = group.Append(theirNew).ToList();
            await Start(honest.Concat(group).ToList(), late);
            List<V> There(int day) => honest.Concat(group).Concat(late.Take(day + 1)).ToList();
            var day = 0;
            for (; day < 8; day++)
            {
                await NewSeatsDay(There(day), honest, group.Concat(day < 2 && groupsFirst ? late : ourNew), theirs);
                Assert.Equal((honest.Count + group.Count, 0), (_contract.Validators.Count, _contract.Add.Count));
            }

            // The group's validator asks for its own new one alone, then for all three, first without what shows that they are there.
            async Task<(string? Signature, string Reason)> Asked(IEnumerable<V> add, bool here = false)
            {
                var sorted = add.OrderBy(v => v.Base, StringComparer.Ordinal).ToArray();
                Globals.ValidatorAddress = group[0].Vfx;
                var request = BaseValidatorSyncService.SignedRequest("CHANGE", sorted.Select(v => v.Base).ToArray(), Array.Empty<string>(), ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString(),
                    here: here ? sorted.Select(v => HereOf(v)).ToArray() : null);
                Globals.ValidatorAddress = honest[0].Vfx;
                return await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
            }
            Assert.Equal((null, BaseValidatorSyncService.AdditionsWaitReason), await Asked(new[] { theirNew }));
            Assert.Equal((null, BaseValidatorSyncService.AdditionsWaitReason), await Asked(late));
            Assert.NotNull((await Asked(late, here: true)).Signature);
            // A contract on which a new validator signs the whole change does without the rule.
            _seatSignatures = false;
            ForgetReads();
            Assert.NotNull((await Asked(new[] { theirNew })).Signature);
            _seatSignatures = true;
            ForgetReads();

            for (var i = 0; i < 4; i++, day++) await NewSeatsDay(There(day), honest.Concat(ourNew), theirs, theirs);
            Assert.Equal(Bases(honest.Concat(group).Concat(ourNew)), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
            for (var i = 0; i < 4; i++, day++) await NewSeatsDay(There(day), honest.Concat(ourNew), group, theirs);
            Assert.Equal(Bases(_all), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// Seven validators and three new seats: one signs for the sender, one for the other validators that check but never for the sender, and
        /// one for nobody. The first alone would have to wait. The sender still asks the validators, is handed the second one's signature, and
        /// both go; at first too few validators sign that, and it is sent on the next pass.
        /// </summary>
        [Fact]
        public async Task WhenAllThatSignedHaveToWait_TheSenderStillAsksForTheOthers()
        {
            var (honest, late) = (New(7), New(3));
            await Start(honest, late);
            for (var day = 0; day < 3; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            Assert.Empty(RuleNow().Goes(new[] { late[0].Base }).Add);
            Down(late.Skip(2));
            _network.Refuses = (ip, _) => ip == late[1].Ip && !BaseSignerSetTests.ValidatorNetwork.AskedWhileAnswering;
            var sender = SenderOf(honest);
            Down(honest.Where(v => v != sender).Take(3).Append(late[2]));
            await Loops(new[] { sender }, hours: 0);
            Assert.Empty(_contract.Calls);
            Down(late.Skip(2));
            await Loops(new[] { sender }, hours: 0);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(Bases(late.Take(2)), _contract.Add);
        }

        /// <summary>
        /// Seven validators and three new seats, one of which signs and has to wait while the other two answer nobody. The sender asks the
        /// validators about it once, and again only half an hour later, or once the contract's nonce has moved. When another one signs too, both go.
        /// </summary>
        [Fact]
        public async Task WhileAllThatSignedHaveToWait_TheSenderAsksTheValidatorsNowAndThen()
        {
            var (honest, late) = (New(7), New(3));
            await Start(honest, late);
            for (var day = 0; day < 3; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            Down(late.Skip(1));
            var asked = 0;
            _network.Refuses = (ip, _) => { if (honest.Any(v => v.Ip == ip)) System.Threading.Interlocked.Increment(ref asked); return false; };
            async Task<bool> Asks()
            {
                asked = 0;
                await Loops(new[] { SenderOf(honest) }, hours: 0);        // ten minutes go by after it
                return asked > 0;
            }
            Assert.Equal(new[] { true, false, false, true, false }, new[] { await Asks(), await Asks(), await Asks(), await Asks(), await Asks() });
            _contract.Nonce++;
            Assert.Equal(new[] { true, false }, new[] { await Asks(), await Asks() });
            Assert.Empty(_contract.Calls);
            Down(late.Skip(2));
            Assert.True(await Asks());
            Assert.Equal(Bases(late.Take(2)), _contract.Add);
        }

        /// <summary>
        /// Nine validators and four new seats: one signs for the sender, one only for the other validators that check, two for nobody; the first
        /// two take turns. Both have to wait. The signature handed back changes nothing: the sender still asks only half an hour later.
        /// </summary>
        [Fact]
        public async Task ASignatureHandedBackThatChangesNothing_DoesNotMakeTheSenderAskMoreOften()
        {
            var (honest, late) = (New(9), New(4));
            await Start(honest, late);
            for (var day = 0; day < 4; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            Assert.Empty(RuleNow().Goes(Bases(late.Take(2)).ToArray()).Add);
            Down(late.Skip(2));
            var (asked, handed, i) = (0, 0, 0);
            _network.Refuses = (ip, _) =>
            {
                if (honest.Any(v => v.Ip == ip)) System.Threading.Interlocked.Increment(ref asked);
                if (ip != late[(i + 1) % 2].Ip) return false;
                if (BaseSignerSetTests.ValidatorNetwork.AskedWhileAnswering) System.Threading.Interlocked.Increment(ref handed);
                return !BaseSignerSetTests.ValidatorNetwork.AskedWhileAnswering;
            };
            var asks = new List<bool>();
            for (; i < 5; i++)
            {
                asked = 0;
                await Loops(new[] { SenderOf(honest) }, hours: 0);        // ten minutes go by after it
                asks.Add(asked > 0);
            }
            Assert.Equal(new[] { true, false, false, true, false }, asks);
            Assert.True(handed > 0);
            Assert.Empty(_contract.Calls);
        }

        // ── New seats that are away ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Four validators, one of them a group's, and six new seats, two of them the group's. Of the four others that are new, so many are
        /// away at the change point, and they signed for their seats while they ran. All that are there go on, and of those away as many as
        /// bring the list to nine: the group's three could block one of six, and not one of nine, once the others are back.
        /// </summary>
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task NewSeatsAwayAtOneChangePoint_LeaveNoGroupTheBlock(int silent)
        {
            var (honest, group, late) = (New(3), New(1), New(6));
            await Start(honest.Concat(group).ToList(), late);
            var (away, ours, theirs) = (late.Take(silent).ToList(), late.Take(4).ToList(), group.Concat(late.Skip(4)).ToList());
            for (var day = 0; day < 6; day++) await NextChangePoint(_all.Except(late.Skip(day + 1)));
            await Loops(away, hours: 0);
            Down(away);
            var there = Bases(late.Except(away)).ToArray();
            await Loops(honest, hours: 1.2);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Empty(there.Except(_contract.Add));
            Assert.Equal(5, _contract.Add.Count);
            _contract.Execute();
            Assert.True(Independent(theirs));

            // They are back, and the last of them goes on.
            for (var day = 0; day < 4; day++) await NewSeatsDay(_all, honest.Concat(ours), theirs, theirs);
            Assert.Equal(Bases(_all), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// The same, and the validators on the list are restarted while those that signed ahead of time are away: they still have what those gave them.
        /// </summary>
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task NewSeatsAwayWhileTheListRestarts_LeaveNoGroupTheBlock(int silent)
        {
            var (honest, group, late) = (New(3), New(1), New(6));
            await Start(honest.Concat(group).ToList(), late);
            var (away, theirs) = (late.Take(silent).ToList(), group.Concat(late.Skip(4)).ToList());
            for (var day = 0; day < 6; day++) await NextChangePoint(_all.Except(late.Skip(day + 1)));
            await Loops(away, hours: 0);
            Assert.Equal(4 * silent, BaseValidatorSyncService.SeatsAheadHeld);
            BaseValidatorSyncService.ForgetSeatsAhead();
            Down(away);
            await Loops(honest, hours: 1.2);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Empty(Bases(late.Except(away)).Except(_contract.Add));
            Assert.Equal(5, _contract.Add.Count);
            _contract.Execute();
            Assert.True(Independent(theirs));
        }

        /// <summary>
        /// Ten validators, three of them a group's. Two of the others leave, one a day, and still sign; the two new seats that take their place do not
        /// answer for five days, and never signed ahead of time. The second one that left stays on until they do: eight are blocked by the
        /// group's three, and nine are not.
        /// </summary>
        [Fact]
        public async Task RemovalsWhileNewSeatsDoNotAnswer_LeaveNoGroupTheBlock()
        {
            var (honest, group, late) = (New(7), New(3), New(2));
            await Start(honest.Concat(group).ToList(), late);
            for (var day = 0; day < 16; day++)
            {
                if (day < 2) await Apply(Tip + 10, new[] { Tx(honest[day], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NewSeatsDay(honest.Skip(Math.Min(day + 1, 2)).Concat(group).Concat(late.Take(day + 1)), honest.Skip(Math.Min(day + 1, 2)), group.Concat(day < 5 ? late : new List<V>()), group);
            }
            Assert.Equal(Bases(honest.Skip(2).Concat(group).Concat(late)), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// The same by the group's own hand: of seven validators two are its, one of which leaves on the day three of the others' new seats are
        /// away and two of its own are there. The change takes one of the three along: nine with three of the group's, and not eight.
        /// </summary>
        [Fact]
        public async Task AGroupsOwnThatLeaves_WhileNewSeatsAreAway_LeavesItNoBlock()
        {
            var (honest, group, late) = (New(5), New(2), New(5));
            await Start(honest.Concat(group).ToList(), late);
            var (away, theirs) = (late.Take(3).ToList(), group.Concat(late.Skip(3)).ToList());
            for (var day = 0; day < 5; day++) await NextChangePoint(_all.Except(late.Skip(day + 1)));
            await Loops(away, hours: 0);
            await Apply(Tip + 10, new[] { Tx(group[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            await NextChangePoint(_all.Except(group.Take(1)));
            Down(away);
            await Loops(honest, hours: 1.2);
            Assert.Equal((3, 1), (_contract.Add.Count, _contract.Remove.Count));
            Assert.Single(_contract.Add.Intersect(Bases(away)));
            _contract.Execute();
            Assert.True(Independent(theirs));
        }

        /// <summary>
        /// Of two new seats that are away and signed ahead of time as many go on as the list needs, no more, whoever asks: eight that sign
        /// for it now would need the away ones' signatures for nothing.
        /// </summary>
        [Theory]
        [InlineData(1, 1)]                                              // eight of ten could be blocked by a group's three, nine could not
        [InlineData(2, 0)]                                              // nine of eleven hold without them
        public async Task NewSeatsThatAreAway_GoOnOnlyWhereTheListNeedsThem(int there, int needed)
        {
            var (listed, late) = (New(7), New(2 + there));
            await Start(listed, late);
            for (var day = 0; day < late.Count; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            var (away, here) = (late.Take(2).ToList(), late.Skip(2).ToList());
            await Loops(away, hours: 0);
            Down(away);
            // A validator on the list asks for more of them, for fewer, and says that one is there which is not.
            async Task<string?> Refused(IEnumerable<V> add, Func<V, string>? proof = null)
            {
                var sorted = add.OrderBy(v => v.Base, StringComparer.Ordinal).ToArray();
                Globals.ValidatorAddress = listed[1].Vfx;
                var request = BaseValidatorSyncService.SignedRequest("CHANGE", sorted.Select(v => v.Base).ToArray(), Array.Empty<string>(), ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString(),
                    here: proof == null ? null : sorted.Select(proof).ToArray());
                Globals.ValidatorAddress = listed[0].Vfx;
                var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
                return signature == null ? reason : null;
            }
            var goes = here.Concat(InDrawOrder(away).Take(needed)).ToList();
            Assert.Equal(BaseValidatorSyncService.AdditionsWaitReason, await Refused(late));
            if (needed > 0) Assert.StartsWith(BaseValidatorSyncService.LeftOutSignsReason, await Refused(here));
            if (needed > 0) Assert.NotNull(await Refused(here.Append(InDrawOrder(away)[1])));     // the draw says which of them
            var at = ValidatorSeats.ChangePointAtOrBelow(Tip);
            foreach (var proof in new Func<V, string>[]
            {
                v => HereOf(v, changePoint: at - Day), v => HereOf(v, nonce: _contract.Nonce - 1), _ => HereOf(here[0]), _ => HereOf(listed[1]), _ => "", _ => "0x00", _ => new string('f', 5_000),
                v => SignedWith(v, VbtcbTypedData.AcceptSeatDigest(v.Base, at, _contract.Nonce, BaseBridgeService.BaseChainId, Address)),
            })
                Assert.Equal(BaseValidatorSyncService.AdditionsWaitReason, await Refused(late, v => away.Contains(v) ? proof(v) : HereOf(v)));
            Assert.Null(await Refused(goes));
            Assert.Null(await Refused(goes, v => away.Contains(v) ? "" : HereOf(v)));
            // The one that is there showed it to the sender alone: the validator that cannot reach it takes the sender's word for nothing, and the proof for it.
            // By its word alone all of them count as away, and the draw says which two the list takes.
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            Down(late);
            Assert.Equal(InDrawOrder(late).Take(2).ToHashSet().SetEquals(here), await Refused(here) == null);
            Assert.Null(await Refused(goes, v => away.Contains(v) ? "" : HereOf(v)));
            Assert.Null(await Refused(late, v => HereOf(v)));
            // A wrong one ends it, and one that held does not hold for another nonce.
            Assert.Equal(BaseValidatorSyncService.AdditionsWaitReason, await Refused(late, v => v.Base == Bases(late).First() ? "0x00" : HereOf(v)));
            var held = late.ToDictionary(v => v, v => HereOf(v));
            _contract.Nonce++; ForgetReads();
            Assert.Equal(BaseValidatorSyncService.AdditionsWaitReason, await Refused(late, v => held[v]));
            _contract.Nonce--; ForgetReads();

            BaseValidatorSyncService.ForgetLeftOutAnswers();
            Down(away);
            await Loops(listed, hours: 1.2);
            Assert.Equal(Bases(goes), _contract.Add);
        }

        /// <summary>
        /// A new seat that signs for its seat and does not show that it is there, as the release before does not, counts like one that is
        /// away: it goes on where the list needs it and waits where it does not.
        /// </summary>
        [Theory]
        [InlineData(1, 0)]
        [InlineData(3, 2)]
        public async Task ANewSeatThatDoesNotShowThatItIsThere_CountsAsAway(int come, int go)
        {
            var (listed, late) = (New(7), New(come));
            await Start(listed, late);
            for (var day = 0; day < come; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            Down(Array.Empty<V>());
            foreach (var v in late) _network.Older.Add(v.Ip);
            await Loops(listed, hours: 1.2);
            Assert.Equal(go, _contract.Add.Count);
        }

        /// <summary>
        /// The sender did not get what two new seats that are away signed ahead of time, and the validators did; or the sender alone did. They go on,
        /// with the one that is there.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatWasSignedAheadOfTime_Counts_WhoeverHasIt(bool onlyTheSender)
        {
            var (honest, late) = (New(6), New(4));
            await Start(honest, late);
            for (var day = 0; day < 4; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            var sender = SenderOf(honest);
            Down(onlyTheSender ? honest.Where(v => v != sender) : new[] { sender });
            await Loops(late.Take(2), hours: 0);
            Down(late.Take(2));
            var drawn = InDrawOrder(late.Take(2))[0];
            await Loops(new[] { sender }, hours: 0);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(Bases(late.Skip(2).Append(drawn)), _contract.Add);
        }

        /// <summary>
        /// Two new seats are there, one of them for the validators that check but not for the sender, and the list holds without it. It goes on
        /// all the same: they hand back that it is there, not only what it signed for its seat.
        /// </summary>
        [Fact]
        public async Task ANewSeatThatIsThereForTheCheckersAlone_GoesOn()
        {
            var (honest, late) = (New(7), New(2));
            await Start(honest, late);
            for (var day = 0; day < 2; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            Down(Array.Empty<V>());
            _network.Refuses = (ip, _) => ip == late[0].Ip && !BaseSignerSetTests.ValidatorNetwork.AskedWhileAnswering;
            await Loops(new[] { SenderOf(honest) }, hours: 0);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(Bases(late), _contract.Add);
        }

        /// <summary>
        /// Two new seats are there, but the validator in turn reaches neither, and the list holds without them. It asks the validators that check, whether
        /// it holds what they signed ahead of time or nothing, and those that reach them hand back what it lacks: also one that signs what it is asked.
        /// </summary>
        [Theory]
        [InlineData(true, 5)]
        [InlineData(true, 1)]
        [InlineData(false, 5)]
        [InlineData(false, 1)]
        public async Task NewSeatsThatTheSenderDoesNotReach_GoOn_WhereOthersReachThem(bool signedAhead, int reachedBy)
        {
            var (listed, late) = (New(7), New(2));
            await Start(listed, late);
            for (var day = 0; day < 2; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            var sender = SenderOf(listed);
            var others = listed.Where(v => v != sender).ToList();
            Down(others.Skip(5));       // the contract needs five: a sixth would still be answering, as the process's one ValidatorAddress, when the sender goes on
            if (signedAhead) await Loops(late, hours: 0);
            var reach = others.Take(reachedBy).Select(v => v.Vfx).ToHashSet();
            _network.Refuses = (ip, _) => late.Any(v => v.Ip == ip) && !(BaseSignerSetTests.ValidatorNetwork.AskedWhileAnsweringBy is { } by && reach.Contains(by));
            await Loops(new[] { sender }, hours: 0);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(Bases(late), _contract.Add);
        }

        /// <summary>
        /// Of two new seats the validator in turn reaches one, and so do all but one of those that check. They sign the change with that one alone, as
        /// many as the contract needs, but the last one hands back that the other is there: the change goes with both. When the validators
        /// do not sign that any more, the one they signed goes.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANewSeatHandedBackBesideASignedChange_GoesOnWithIt(bool signedAgain)
        {
            var (listed, late) = (New(7), New(2));
            await Start(listed, late);
            for (var day = 0; day < 2; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            var sender = SenderOf(listed);
            var others = listed.Where(v => v != sender).OrderBy(v => v.Base, StringComparer.Ordinal).ToList();    // the order they are asked and answer in
            Down(others.Skip(5));
            var asked = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            _network.Refuses = (ip, _) =>
            {
                if (ip == late[1].Ip) return BaseSignerSetTests.ValidatorNetwork.AskedWhileAnsweringBy != others[0].Vfx;
                return others.Any(v => v.Ip == ip) && asked.AddOrUpdate(ip, 1, (_, n) => n + 1) > 1 && !signedAgain;
            };
            await Loops(new[] { sender }, hours: 0);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(signedAgain ? Bases(late) : new[] { late[0].Base }, _contract.Add);
            Assert.All(others.Take(5), v => Assert.Equal(2, asked[v.Ip]));
        }

        /// <summary>
        /// Four validators, and four new seats: two of the others' that signed ahead of time and are away until they are suspended, and two of a
        /// group's that answer nobody until one of the four leaves. Then the two go on, as the floor needs them, and the one that left stays:
        /// a list of five is blocked by the group's two, one of six is not and needs as many signatures.
        /// </summary>
        [Fact]
        public async Task OneThatLeft_StaysBesideNewOnes_WhereTheListIsHarderToBlockWithIt()
        {
            var (honest, late) = (New(4), New(4));
            var (away, theirs) = (late.Take(2).ToList(), late.Skip(2).ToList());
            await Start(honest, late);
            await NextChangePoint(honest.Concat(away));
            await Loops(away, hours: 0);
            for (var day = 1; day < 12; day++)
            {
                if (day == 4) await Apply(Tip + 10, new[] { Tx(honest[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                var back = day >= 6 ? away : new List<V>();
                await NewSeatsDay(honest.Skip(day >= 4 ? 1 : 0).Concat(theirs.Take(Math.Clamp(day - 2, 0, 2))).Concat(back), honest.Concat(back), away.Except(back).Concat(day == 4 ? new List<V>() : theirs), theirs);
                if (day == 4) Assert.Equal((2, 0), (_contract.Add.Count, _contract.Remove.Count));
            }
            Assert.Equal(Bases(honest.Skip(1).Concat(late)), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// The V6 height finds a list of four, one of them a group's, and 22 seats, seven of them the group's. Some of the others' are down
        /// when it comes and at the change point after it, and up for a while in between. Nobody changes the list before that change point, so they have
        /// signed ahead of time by then, and the first change leaves the group no block.
        /// </summary>
        [Theory]
        [InlineData(2, false)]                                          // the height in the middle of a day
        [InlineData(2, true)]                                           // and at a change point
        [InlineData(4, true)]
        public async Task TheListIsFirstChanged_AtTheChangePointAfterTheV6Height(int down, bool atAChangePoint)
        {
            var (honest, group) = (New(15), New(7));
            await Start(honest.Concat(group).ToList());
            var height = ValidatorSeats.ChangePointAtOrBelow(Tip) + (atAChangePoint ? 2 * Day : 3 * Day / 2);
            Set("BaseBridgeV6Height", height); Set("BaseListReferenceRuleHeight", height);
            var (listed, away) = (honest.Take(3).Concat(group.Take(1)).ToList(), honest.TakeLast(down).ToList());
            _contract.Validators = Bases(listed).ToList();
            await NextChangePoint(_all);
            if (atAChangePoint) await NextChangePoint(_all); else await Apply(height);
            Down(away);
            var asked = 0;
            _network.Refuses = (_, _) => { System.Threading.Interlocked.Increment(ref asked); return false; };
            await Loops(listed, hours: 1.2);
            Assert.Empty(_contract.Calls);
            Assert.Equal(0, asked);
            var due = Due().Add.Except(Bases(away)).ToArray();
            Globals.ValidatorAddress = listed[1].Vfx;
            var request = BaseValidatorSyncService.SignedRequest("CHANGE", due, Array.Empty<string>(), ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString());
            Globals.ValidatorAddress = listed[0].Vfx;
            Assert.Equal((null, "The list is first changed at the change point after the V6 height"), await BaseValidatorSyncService.SignValidatorUpdateAsync(request));

            Down(Array.Empty<V>());
            await Loops(away, hours: 0);
            await NextChangePoint(_all);
            Down(away);
            await Loops(listed, hours: 1.2);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            _contract.Execute();
            Assert.True(Independent(group));
            for (var day = 0; day < 4; day++) await NewSeatsDay(_all, honest, group, group);
            Assert.Equal(Bases(_all), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// The validator in turn holds nothing of the new seats' (it was down when they signed ahead of time), and one of them at most is there now. The
        /// validators that check hand it what they hold, those that go first: with more than fit in one answer it still gets on.
        /// </summary>
        [Theory]
        [InlineData(4, 0, 3)]
        [InlineData(70, 1, 69)]
        public async Task ASenderThatHoldsNothingOfTheNewSeats_IsGivenItByTheOthers(int away, int there, int goes)
        {
            var (listed, late) = (New(6), New(away + there));
            await Start(listed.Concat(late).ToList());
            _contract.Validators = Bases(listed).ToList();
            await NextChangePoint(_all);
            var sender = SenderOf(listed);
            Down(new[] { sender });
            await Loops(late.Take(away), hours: 0);
            Down(late.Take(away));
            await Loops(new[] { sender }, hours: 0);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(goes, _contract.Add.Count);
        }

        /// <summary>Only a validator on the list has the others look into who of the new ones is there: for anybody else's request no seat is asked.</summary>
        [Fact]
        public async Task ARequestOfNoValidatorOnTheList_AsksNoNewSeat()
        {
            var (listed, late) = (New(7), New(2));
            await Start(listed, late);
            for (var day = 0; day < 2; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            var asked = 0;
            _network.Refuses = (_, _) => { System.Threading.Interlocked.Increment(ref asked); return false; };
            async Task<string?> Refused(V by, Action<BaseValidatorSyncService.ValidatorUpdateSignRequest>? with = null)
            {
                Globals.ValidatorAddress = by.Vfx;
                var request = BaseValidatorSyncService.SignedRequest("CHANGE", Bases(late).ToArray(), Array.Empty<string>(), ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString());
                with?.Invoke(request);
                Globals.ValidatorAddress = listed[0].Vfx;
                var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
                return signature == null ? reason : null;
            }
            Assert.NotNull(await Refused(late[0]));
            Assert.NotNull(await Refused(listed[1], r => r.RequesterSignature = ""));
            Assert.Equal(0, asked);
            Assert.Null(await Refused(listed[1]));
            Assert.Equal(2, asked);
        }

        /// <summary>
        /// Of four new seats two signed ahead of time and are away, and the list needs one of them. The one the draw takes first was ejected by
        /// evidence since: the other goes on. So it is where the ejected one runs and answers: it is not due to come on any more.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANewSeatThatWasEjected_DoesNotGoOn(bool runs)
        {
            Set("SlashBurnHeight", Seats);
            var (honest, late) = (New(6), New(4));
            await Start(honest, late);
            for (var day = 0; day < 4; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            var away = late.Take(2).ToList();
            await Loops(away, hours: 0);
            var (first, other) = (InDrawOrder(away)[0], InDrawOrder(away)[1]);
            Down(runs ? new[] { other } : away);
            Assert.Contains(first.Base, Due().Add);
            await Eject(first);
            Assert.DoesNotContain(first.Base, Due().Add);
            await Loops(honest, hours: 0);
            Assert.Equal(Bases(late.Skip(2).Append(other)), _contract.Add);
        }

        /// <summary>Evidence in the block at the tip ejects <paramref name="v"/>.</summary>
        private async Task Eject(V v)
        {
            var bond = ValidatorBond.Row(v.Vfx)!;
            bond.SlashedAtHeight = Tip;
            ValidatorBond.PutBack(bond, null);
            await Apply(Tip + 1);
            BaseSignerSetPolicy.ForgetEjections();
            Assert.Contains(v.Base, BaseSignerSetPolicy.EjectionsAt(Tip).Keys);
        }

        /// <summary>
        /// Ten validators, three of them a group's, and two new seats that never signed. One of the others leaves and another is ejected by
        /// evidence: before the change point, so that both are due to leave, or after it. Its removal is proposed by itself and takes it off, whatever
        /// the change says. So the one that left is the one that stays, whichever of the two has the higher address: with eight on the list the group's
        /// three could block it, with nine they cannot. When the new ones sign, it goes.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public async Task OneThatLeft_StaysWhereAnotherIsEjected(bool ejectedIsLast, bool beforeTheChangePoint)
        {
            Set("SlashBurnHeight", Seats);
            var (honest, group, late) = (New(7), New(3), New(2));
            await Start(honest.Concat(group).ToList(), late);
            for (var day = 0; day < 2; day++) await NextChangePoint(honest.Concat(group).Concat(late.Take(day + 1)));
            var two = honest.Take(2).OrderBy(v => v.Base, StringComparer.Ordinal).ToList();
            var (left, ejected) = ejectedIsLast ? (two[0], two[1]) : (two[1], two[0]);
            var (live, log) = (honest.Except(two).Concat(group).Concat(late).ToList(), new List<string>());
            var certified = BaseSignerSetPolicy.HasValidV2Certificate;
            try
            {
                BaseSignerSetPolicy.HasValidV2Certificate = _ => true;
                await Apply(Tip + 10, new[] { Tx(left, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                if (beforeTheChangePoint) await Eject(ejected);
                for (var day = 0; day < 12; day++)
                {
                    await NextChangePoint(live);
                    if (day == 0 && !beforeTheChangePoint) await Eject(ejected);
                    // The group signs the first day's change if it likes it, and nothing after that; the new ones answer from day 7 on.
                    Down((day == 0 ? new List<V>() : group).Append(ejected).Concat(day < 7 ? late : new List<V>()));
                    for (var i = 0; i < 3; i++)
                    {
                        var calls = _contract.Calls.Count;
                        await Loops(honest.Where(v => v != ejected && _contract.Validators.Contains(v.Base)).ToList(), hours: 1);
                        if (_contract.Calls.Count == calls) break;
                    }
                    log.Add($"day {day}: list {_contract.Validators.Count}, left {_contract.Validators.Contains(left.Base)}, ejected {_contract.Validators.Contains(ejected.Base)}, {string.Join(",", _contract.Calls)}");
                    Assert.True(Independent(group), string.Join("\n", log));
                    _contract.Pass(TimeSpan.FromHours(22));
                }
            }
            finally { BaseSignerSetPolicy.HasValidV2Certificate = certified; BaseSignerSetPolicy.ForgetCertifiedAbove(); }
            Assert.Equal(Bases(live), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// 18 validators, six of them a group's, and two new seats that never signed. Three of the others leave and one of the group's, and one of the
        /// four stays. Which one is drawn by the change point at which the newest of them left, whose seed nobody knows when they ask to leave: a draw
        /// that is known before would let the group pick the one of its six that then stays. And it lasts: no day and no nonce brings another draw, or
        /// the group could wait for one that suits it. Nor does it when the newest of them stops its node, so that its key alone is not looked up any
        /// more, or when all have been gone for that long. Others that leave do.
        /// </summary>
        [Fact]
        public async Task WhichOfThoseThatLeftStays_IsDrawnAfterTheyAskedToLeave()
        {
            var (honest, group, late) = (New(12), New(6), New(2));
            await Start(honest.Concat(group).ToList(), late);
            for (var day = 0; day < 2; day++) await NextChangePoint(honest.Concat(group).Concat(late.Take(day + 1)));
            var (leave, newest) = (honest.Take(3).Append(group[0]).ToList(), group[0]);
            await Apply(Tip + 10, leave.Except(new[] { newest }).Select(v => Tx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT)));
            await Apply(Tip + 10, new[] { Tx(newest, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            // The group's asks last and soon stops its node; the others run on until they are out.
            for (var day = 0; day < 12 && leave.Any(v => ValidatorSeats.InReference(Row(v))); day++)
                await NextChangePoint(_all.Where(v => !leave.Contains(v) || ValidatorSeats.InReference(Row(v)) && (v != newest || day == 0)));
            Assert.All(leave.Except(new[] { newest }), v => Assert.InRange(Row(v).ExitPointHeight, 1, Row(newest).ExitPointHeight - Day));
            string Stays() => Assert.Single(Bases(leave).Except(RuleNow().Goes(Array.Empty<string>()).Remove));
            var (nonce, hash, mix, stays) = (_contract.Nonce, VrfSeed.BlockHashAt, VrfSeed.MixAt, new Dictionary<string, int>());
            try
            {
                for (var i = 0; i < 100; i++)
                {
                    VrfSeed.BlockHashAt = VrfSeed.MixAt = height => $"{height}|{i}";           // other blocks
                    stays[Stays()] = stays.GetValueOrDefault(Stays()) + 1;
                }
            }
            finally { (VrfSeed.BlockHashAt, VrfSeed.MixAt) = (hash, mix); }
            Assert.Equal(4, stays.Count);
            Assert.All(stays.Values, times => Assert.InRange(times, 5, 50));

            var (point, known) = (Row(newest).ExitPointHeight, new List<string>());
            for (var day = 0; day < 40; day++)
            {
                try
                {
                    for (var i = 0; i < 6; i++)
                    {
                        (_contract.Nonce, VrfSeed.BlockHashAt, VrfSeed.MixAt) = (nonce + i % 3, height => $"{height}|{i}", height => $"{height}|{i}");
                        Assert.Equal(InDrawOrderOfLeaving(leave, point).Last().Base, Stays());
                    }
                }
                finally { (_contract.Nonce, VrfSeed.BlockHashAt, VrfSeed.MixAt) = (nonce, hash, mix); }
                var contacts = BaseSignerSetPolicy.SeatContactsV6(Tip);
                known.Add($"{(contacts.ContainsKey(newest.Vfx) ? "the newest, " : "")}{(leave.Any(v => v != newest && contacts.ContainsKey(v.Vfx)) ? "others" : "none")}");
                await NextChangePoint(_all.Except(leave));
            }
            Assert.Equal(new[] { "the newest, others", "others", "none" }, known.Distinct());
            var before = leave.Max(v => Row(v).ExitPointHeight);
            var more = honest.Skip(3).Take(3).ToList();
            await Apply(Tip + 10, more.Select(v => Tx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT)));
            leave.AddRange(more);
            for (var day = 0; day < 12 && more.Any(v => ValidatorSeats.InReference(Row(v))); day++) await NextChangePoint(_all.Except(leave));
            Assert.True(leave.Max(v => Row(v).ExitPointHeight) > before);
            var goes = RuleNow().Goes(Array.Empty<string>()).Remove;
            Assert.InRange(goes.Length, 1, leave.Count - 1);
            Assert.Equal(Bases(InDrawOrderOfLeaving(leave).Take(goes.Length)), goes);
            Down(late);
            await Loops(honest.Concat(group).ToList(), hours: 3);
            Assert.Equal(goes, _contract.Remove);
        }

        /// <summary>By the draw as every node makes it for those that leave: by the newest change point at which one left by request.</summary>
        private List<V> InDrawOrderOfLeaving(IReadOnlyCollection<V> who, long? point = null)
        {
            var seed = VrfSeed.SeedMaterialAt(point ?? who.Max(v => Row(v).ExitPointHeight))!;
            return who.OrderBy(v => BaseSignerSetPolicy.RankOf(seed, v.Base), StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Small lists with a pending removal beside the change, of validators that are due to leave and of others: where a group could block what both
        /// leave and a list with one more it could not, nobody goes that could have stayed. Everybody works out the same from any part of the signatures that has all of it.
        /// </summary>
        [Fact]
        public void BesideAPendingRemoval_OneThatWouldStayOtherwise_IsTheOneThatStays()
        {
            var (draw, bad, disagree) = (new Random(3), new List<string>(), new List<string>());
            foreach (var listed in new[] { 5, 8, 10, 11, 12 })
                for (var leavers = 0; leavers <= 3; leavers++)
                    for (var pend = 0; pend < 16; pend++)               // bits 0 to 2: that leaver is in the removal; bit 3: one that is not due to leave
                        for (var here = 0; here <= 2; here++)
                            for (var away = 0; away <= 2; away++)
                                for (var silent = 0; silent <= 3; silent++)
                                    foreach (var floor in new[] { 3, listed - 2 })
                                    {
                                        if ((pend & 7) >> leavers != 0) continue;
                                        var on = Enumerable.Range(0, listed).Select(i => Numbered('a', i)).ToList();
                                        var pending = Enumerable.Range(0, 3).Where(i => (pend >> i & 1) == 1).Select(i => on[i]).Concat((pend & 8) != 0 ? new[] { on[^1] } : Array.Empty<string>()).ToList();
                                        var seats = on.Skip(leavers).Concat(Enumerable.Range(0, here + away).Select(i => Numbered('b', i))).Concat(Enumerable.Range(0, silent).Select(i => Numbered('c', i))).ToList();
                                        var rule = new BaseSignerSetPolicy.BySignaturesV6(floor, $"seed|{draw.Next()}", on, on.Take(leavers).ToList(), pending, seats, leaversSeed: $"day|{draw.Next()}");
                                        string[] B(IEnumerable<int> i) => i.Select(x => Numbered('b', x)).ToArray();
                                        var (add, remove) = rule.Goes(B(Enumerable.Range(0, here)), B(Enumerable.Range(here, away)));
                                        var state = Enumerable.Range(0, here + away).ToDictionary(i => i, i => add.Contains(Numbered('b', i)) ? (i < here ? 2 : 1) : draw.Next(i < here ? 3 : 2));
                                        var part = rule.Goes(B(state.Where(s => s.Value == 2).Select(s => s.Key)), B(state.Where(s => s.Value == 1).Select(s => s.Key)));
                                        var what = $"list {listed}, {leavers} leave, removal [{string.Join(",", pending.Select(a => a[^1..]))}], {here} there, {away} away, {silent} silent, floor {floor}: +{add.Length} -[{string.Join(",", remove.Select(a => a[^1..]))}]";
                                        if (!add.SequenceEqual(part.Add) || !remove.SequenceEqual(part.Remove)) disagree.Add(what);
                                        // One that is due to leave and in the removal goes with the change too, as far as the floor lets it: the removal may never run.
                                        if (listed - on.Take(leavers).Union(pending).Count() >= floor && on.Take(leavers).Intersect(pending).Except(remove).Any()) bad.Add("kept " + what);
                                        var after = on.Except(remove).Except(pending).Concat(add).ToList();
                                        if (after.Count % 3 == 2 && !BaseSignerSetPolicy.HoldsWithout(after.Count, seats.Except(after).Count()) && remove.Except(pending).Any()) bad.Add(what);
                                    }
            Assert.True(bad.Count + disagree.Count == 0, $"{bad.Count} bad, {disagree.Count} disagree\n{string.Join("\n", bad.Take(5).Concat(disagree.Take(5)))}");
        }

        /// <summary>What a new seat signed ahead of time no longer counts once it has asked to leave, though it is due to come on until the next change point.</summary>
        [Fact]
        public async Task ANewSeatThatAskedToLeave_DoesNotGoOnByWhatItSignedBefore()
        {
            var (honest, late) = (New(6), New(4));
            await Start(honest, late);
            for (var day = 0; day < 4; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            await Loops(late.Take(2), hours: 0);
            Down(late.Take(2));
            var first = InDrawOrder(late.Take(2))[0];
            await Apply(Tip + 10, new[] { Tx(first, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            Assert.Contains(first.Base, Due().Add);
            await Loops(honest, hours: 0);
            Assert.Equal(Bases(late.Except(new[] { first })), _contract.Add);
        }

        /// <summary>
        /// Ten validators, three of them a group's. One of the others leaves while one new seat is silent, and goes. The next day a second one leaves
        /// and another seat is new. Taken off by hand it would leave eight with three of the group's: no operator signs that, and no node leaves it
        /// to run, unless its operator names the validator as not signing.
        /// </summary>
        [Fact]
        public async Task ARemovalByHand_ThatWouldGiveAGroupTheBlock_IsNotSigned_AndIsCancelled()
        {
            var (honest, group, late) = (New(7), New(3), New(2));
            await Start(honest.Concat(group).ToList(), late);
            for (var day = 0; day < 4 && _contract.Validators.Count == 10; day++)
            {
                if (day == 0) await Apply(Tip + 10, new[] { Tx(honest[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NewSeatsDay(_all.Except(honest.Take(1)).Except(late.Skip(1)), honest.Skip(1), group.Concat(late), group);
            }
            Assert.Equal(9, _contract.Validators.Count);
            var leaves = honest[1];
            var there = honest.Skip(2).ToList();
            await Apply(Tip + 10, new[] { Tx(leaves, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            await NextChangePoint(there.Concat(group).Concat(late));
            Assert.Contains("could block", await TakeOff(there, leaves.Base));

            async Task<bool> Given(V v, bool named)
            {
                Globals.ValidatorAddress = v.Vfx;
                return (await BaseAdminSigningService.SignAsync(new BaseAdminSigningService.Request
                {
                    Action = BaseAdminSigningService.ProposeRemoval, Validators = new[] { leaves.Base }, VfxBlockHeight = Tip, NotSigningOnBase = named ? new[] { leaves.Base } : null
                })).Success;
            }
            // One is pending all the same: whoever's operator did not sign it takes part in the veto.
            (_contract.Removal, _contract.RemovalHeight) = ((new List<string> { leaves.Base }, TimeUtil.GetTime() + V6Contract.Delay), Tip);
            _contract.Nonce++;
            ForgetReads();
            Down(group);
            for (var sent = 0; sent < 2; sent++) await Loops(there, hours: 1.2);     // and then the loops' own change, with the two new seats
            Assert.Equal(new[] { "cancelled 4", "proposeValidatorChange" }, _contract.Calls.TakeLast(2));
            Assert.Null(_contract.Removal);
            Assert.Equal((2, 1), (_contract.Add.Count, _contract.Remove.Count));
            Assert.Equal(new[] { false, true }, new[] { await Given(there[0], named: false), await Given(there[0], named: true) });
        }

        /// <summary>
        /// A new validator gives its signatures to every validator on the list by itself, again after half an hour and at once when the
        /// contract's nonce has moved or it has been restarted. One that left gives none.
        /// </summary>
        [Fact]
        public async Task ANewValidator_GivesItsSignatures_ToEveryoneOnTheList()
        {
            var (listed, late) = (New(4), New(2));
            await Start(listed, late);
            await NextChangePoint(_all);
            var given = new System.Collections.Concurrent.ConcurrentQueue<string>();
            _network.Refuses = (ip, _) => { given.Enqueue(ip); return false; };
            async Task<IEnumerable<string>> GivenBy(V v)
            {
                given.Clear();
                await Loops(new[] { v }, hours: 0);                       // ten minutes go by after it
                return given.OrderBy(ip => ip, StringComparer.Ordinal).ToList();
            }
            var all = listed.Select(v => v.Ip).OrderBy(ip => ip, StringComparer.Ordinal);
            Assert.Equal(all, await GivenBy(late[1]));
            Assert.Empty(await GivenBy(late[1]));
            Assert.Empty(await GivenBy(late[1]));
            Assert.Equal(all, await GivenBy(late[1]));
            _contract.Nonce++;
            Assert.Equal(all, await GivenBy(late[1]));
            Assert.Equal(all, await GivenBy(late[0]));
            BaseValidatorSyncService.ForgetSeatsAhead();                  // a restart
            Assert.Equal(all, await GivenBy(late[0]));
            await Apply(Tip + 10, new[] { Tx(late[1], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            _contract.Nonce++;
            Assert.Empty(await GivenBy(late[1]));
        }

        /// <summary>
        /// Kept for five change points and ten nonces, no longer. Only what the validator itself gave is kept, for the change point that is, and
        /// never in place of something newer; past the limit only for one that has its seat.
        /// </summary>
        [Fact]
        public async Task WhatIsKeptOfASeatSignedAheadOfTime()
        {
            var (listed, late, stranger) = (New(7), New(3), NewV());
            await Start(listed, late);
            for (var day = 0; day < 2; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            BaseValidatorSyncService.ValidatorUpdateSignRequest By(V v, long nonce, long? changePoint = null, string? signatures = null)
            {
                Globals.ValidatorAddress = v.Vfx;
                var from = changePoint ?? ValidatorSeats.ChangePointAtOrBelow(Tip);
                var all = string.Concat(Enumerable.Range(0, 5).SelectMany(c => Enumerable.Range(0, 10).Select(n => SignedWith(v,
                    VbtcbTypedData.AcceptSeatDigest(v.Base, from + c * Day, nonce + n, BaseBridgeService.BaseChainId, Address))[2..])));
                return BaseValidatorSyncService.SignedRequest(BaseValidatorSyncService.SeatAhead, Array.Empty<string>(), null, from, nonce.ToString(), signatures ?? all);
            }
            async Task<string?> Given(BaseValidatorSyncService.ValidatorUpdateSignRequest request)
            {
                Globals.ValidatorAddress = listed[0].Vfx;
                var (taken, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
                return taken == null ? reason : null;
            }
            // Whether the first validator holds one that is good now.
            bool Holds(V v)
            {
                Globals.ValidatorAddress = listed[0].Vfx;
                var changePoint = ValidatorSeats.ChangePointAtOrBelow(Tip);
                return BaseValidatorSyncService.SignedAhead(v.Base, changePoint, _contract.Nonce, VbtcbTypedData.AcceptSeatDigest(v.Base, changePoint, _contract.Nonce, BaseBridgeService.BaseChainId, Address)) != null;
            }

            var now = (long)_contract.Nonce;
            Assert.Null(await Given(By(late[0], now)));
            Assert.True(Holds(late[0]));
            Assert.Contains("Older", await Given(By(late[0], now - 1)));
            Assert.Contains("current change point", await Given(By(late[0], now, ValidatorSeats.ChangePointAtOrBelow(Tip) - Day)));
            Assert.Contains("one signature for each", await Given(By(late[0], now, signatures: new string('0', 130))));
            Assert.Contains("No seat", await Given(By(stranger, now)));
            var altered = By(late[1], now);
            altered.AdminNonce = (now + 1).ToString();
            Assert.Contains("Not signed by the validator", await Given(altered));
            var copied = By(late[0], now);                               // another validator's signatures under its own name: not good for its seat
            Assert.Null(await Given(By(late[1], now, signatures: copied.SeatSignatures)));
            Assert.False(Holds(late[1]));
            Assert.True(Holds(late[0]));

            _contract.Nonce += 9;
            Assert.True(Holds(late[0]));
            _contract.Nonce += 1;
            Assert.False(Holds(late[0]));
            _contract.Nonce = now;
            for (var day = 0; day < 4; day++) await NextChangePoint(listed.Concat(late.Take(2)));
            Assert.True(Holds(late[0]));
            _contract.Nonce += 10;
            Assert.False(Holds(late[0]));
            _contract.Nonce = now;
            await NextChangePoint(listed.Concat(late.Take(2)));
            Assert.False(Holds(late[0]));
            Assert.Equal(2, BaseValidatorSyncService.SeatsAheadHeld);
            Assert.Null(await Given(By(late[1], now)));
            Assert.Equal(1, BaseValidatorSyncService.SeatsAheadHeld);

            BaseValidatorSyncService.SeatsAheadKept = 0;
            Assert.Contains("No room", await Given(By(late[2], now)));     // aged, and not in yet
            Assert.Null(await Given(By(late[1], now)));
            Assert.True(Holds(late[1]));

            // A restart loses none of it, and what has run out is gone from the disk too. Whatever nonce one gives does not stop the others from being read.
            BaseValidatorSyncService.SeatsAheadKept = _priorKept;
            Globals.ValidatorAddress = late[0].Vfx;
            Assert.Null(await Given(BaseValidatorSyncService.SignedRequest(BaseValidatorSyncService.SeatAhead, Array.Empty<string>(), null, ValidatorSeats.ChangePointAtOrBelow(Tip),
                ulong.MaxValue.ToString(), copied.SeatSignatures)));
            BaseValidatorSyncService.ForgetSeatsAhead();
            Assert.Equal(2, BaseValidatorSyncService.SeatsAheadHeld);
            Assert.True(Holds(late[1]));

            // However often one gives it, it is written once in ten minutes; what was given last counts until then.
            long OnDisk() => long.Parse(VerifiedXCore.Bitcoin.Models.BaseSeatAhead.All().Single(r => r.Id.EndsWith(late[1].Base)).AdminNonce);
            Assert.Null(await Given(By(late[1], now + 1)));
            Assert.Null(await Given(By(late[1], now + 2)));
            Assert.False(Holds(late[1]));
            Assert.Equal(now + 1, OnDisk());
            _clock += TimeSpan.FromMinutes(10);
            Assert.Null(await Given(By(late[1], now + 2)));
            Assert.Equal(now + 2, OnDisk());

            // A write that fails does not count as one: what is given next is written, though ten minutes have not passed.
            _clock += TimeSpan.FromMinutes(10);
            var (disk, broken) = (DbContext.DB_vBTC, new LiteDB.LiteDatabase(new MemoryStream()));
            broken.Dispose();
            var again = By(late[1], now + 3);
            DbContext.DB_vBTC = broken;
            try { await Assert.ThrowsAnyAsync<Exception>(() => Given(again)); }
            finally { DbContext.DB_vBTC = disk; }
            Assert.Equal(now + 2, OnDisk());
            Assert.Null(await Given(again));
            Assert.Equal(now + 3, OnDisk());
            Assert.Null(await Given(By(late[1], now + 4)));
            Assert.Equal(now + 3, OnDisk());

            // Of many that arrive together one is written, the first that was taken, and none that is older than what is kept is taken after it.
            for (var round = 1; round <= 25; round++)
            {
                _clock += TimeSpan.FromMinutes(10);
                Globals.ValidatorAddress = late[1].Vfx;
                var together = Enumerable.Range(1, 8).Select(i => now + round * 10 + i).Select(n => (Nonce: n, Request: BaseValidatorSyncService.SignedRequest(
                    BaseValidatorSyncService.SeatAhead, Array.Empty<string>(), null, ValidatorSeats.ChangePointAtOrBelow(Tip), n.ToString(), copied.SeatSignatures))).ToList();
                Globals.ValidatorAddress = listed[0].Vfx;
                var taken = new System.Collections.Concurrent.ConcurrentBag<long>();
                using var start = new System.Threading.Barrier(together.Count);
                await Task.WhenAll(together.Select(g => Task.Factory.StartNew(() =>
                {
                    start.SignalAndWait();
                    if (BaseValidatorSyncService.SignValidatorUpdateAsync(g.Request).GetAwaiter().GetResult().Signature != null) taken.Add(g.Nonce);
                }, TaskCreationOptions.LongRunning)));
                Assert.Equal(taken.Min(), OnDisk());
                Assert.Contains(now + round * 10 + 8, taken);
            }
        }

        private static string SignedWith(V v, byte[] digest) => ValidatorEthKeyService.SignDigestHex(digest, Convert.FromHexString(v.Key.secret.ToString("x").PadLeft(64, '0')[^64..]));

        /// <summary>What a new seat signs to show that it is there, for the change point and the contract's nonce now unless given.</summary>
        private string HereOf(V v, long? changePoint = null, BigInteger? nonce = null)
        {
            var at = changePoint ?? ValidatorSeats.ChangePointAtOrBelow(Tip);
            return SignedWith(v, BaseValidatorSyncService.SeatHereDigest(v.Base, at, BaseSignerSetPolicy.DrawSeedV6(at, nonce ?? _contract.Nonce)!));
        }

        /// <summary>The validator whose turn to send comes first at the change point.</summary>
        private static V SenderOf(IEnumerable<V> listed) =>
            listed.OrderBy(v => BaseSignerSetPolicy.RankOf(VrfSeed.SeedMaterialAt(ValidatorSeats.ChangePointAtOrBelow(Tip))!, v.Base), StringComparer.Ordinal).First();

        /// <summary>One new seat that does not answer holds nobody back: the one that does goes on at the change point it enters at.</summary>
        [Theory]
        [InlineData(6, 2)]
        [InlineData(7, 2)]
        [InlineData(7, 3)]
        public async Task OneSilentNewSeat_HoldsNobodyBack(int others, int inGroup)
        {
            var (honest, group, late) = (New(others), New(inGroup), New(2));
            await Start(honest.Concat(group).ToList(), late);
            var theirs = group.Append(late[0]).ToList();
            if (3 * theirs.Count >= _all.Count) theirs = group;
            await NewSeatsDay(_all.Except(late.Skip(1)), honest, group.Append(late[0]), group);
            Assert.Empty(_contract.Calls);
            await NewSeatsDay(_all, honest, group.Append(late[0]), group);
            Assert.Equal(new[] { late[1].Base }, _contract.Add);
        }

        /// <summary>
        /// Three of a group's seats never sign. Of the others' new seats that do, one waits, then two, as neither makes the list of twelve
        /// harder to block; with a third all go. Or a validator leaves meanwhile: that waits for nobody, and takes along the one that brings
        /// the list back to twelve.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NoMoreThanTwoThatSign_WaitForSeatsThatNeverDo(bool leaves)
        {
            var (honest, group, late) = (New(11), New(1), New(6));
            await Start(honest.Concat(group).ToList(), late);
            var theirs = group.Concat(late.Take(3)).ToList();
            var last = leaves ? 5 : 10;
            for (var day = 0; day <= last; day++)
            {
                if (leaves && day == last) await Apply(Tip + 10, new[] { Tx(honest[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                var there = honest.Skip(leaves && day == last ? 1 : 0).ToList();
                await NewSeatsDay(there.Concat(group).Concat(late.Where((_, i) => day >= new[] { 0, 1, 2, 3, 7, 10 }[i])), there, theirs, theirs);
                if (day < last) Assert.Empty(_contract.Calls);
            }
            Assert.Equal(Bases(late.Skip(3).Take(leaves ? 1 : 3)), _contract.Add);
            Assert.Equal(Bases(honest.Take(leaves ? 1 : 0)), _contract.Remove);
        }

        /// <summary>
        /// Two of the others' new seats answer at every change point from the day they enter but the tenth. Until then a group's four silent
        /// seats keep them off the list. On that day the group's five sign: they do not all go on. Twenty with seven of the group's on it
        /// could change nothing without the others.
        /// </summary>
        [Fact]
        public async Task SeatsThatHadToWait_CountAsMissing_OnceTheyDoNotAnswer()
        {
            var (honest, group, late) = (New(13), New(2), New(7));
            await Start(honest.Concat(group).ToList(), late);
            var ours = late.Skip(4).Take(2).ToList();
            var theirs = group.Concat(late.Except(ours)).ToList();
            for (var day = 0; day < 14; day++)
                await NewSeatsDay(honest.Concat(group).Concat(late.Take(day + 1)), honest.Concat(day == 9 ? Array.Empty<V>() : ours), day == 9 ? ours : theirs, theirs);
            Assert.Equal((18, 5), (_contract.Validators.Count, _contract.Validators.Count(Bases(theirs).Contains)));
        }

        /// <summary>
        /// Four new seats of a group that sign for some validators and not for others, and in turn, so that no two validators see the
        /// same: one signs for some of them alone, the other three for the rest, one a day, so two are always missing. A validator that
        /// leaves is taken off, and the three of the others' that sign for everybody go on.
        /// </summary>
        [Fact]
        public async Task SeatsThatAnswerSomeOfTheTime_KeepNobodyWaitingForGood()
        {
            var (listed, group, ours) = (New(14), New(4), New(3));
            await Start(listed, group.Concat(ours).ToList());
            var half = listed.Take(5).Select(v => v.Vfx).ToHashSet();
            var (day, there) = (0, listed.Skip(1).ToList());
            _network.Refuses = (ip, caller) => group.FindIndex(v => v.Ip == ip) switch { -1 => false, 0 => !half.Contains(caller), var i => half.Contains(caller) || day % 3 != i - 1 };
            for (; day < 20; day++)
            {
                if (day == 12) await Apply(Tip + 10, new[] { Tx(listed[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NewSeatsDay((day < 12 ? listed : there).Concat(group.Concat(ours).Take(day + 1)), there, listed.Take(1), group);
            }
            Assert.DoesNotContain(listed[0].Base, _contract.Validators);
            Assert.Empty(Bases(ours).Except(_contract.Validators));
        }

        /// <summary>
        /// A validator that leaves is replaced by one of two new seats that sign, the drawn one; three more do not. The other has signed its seat for
        /// the validators that checked it. That holds for the change point, though it answers nobody any more when they check again
        /// minutes later: once the drawn one is silent as well, they do not sign the removal without it.
        /// </summary>
        [Fact]
        public async Task ASignatureASeatGaveTheCheckers_HoldsForTheChangePoint()
        {
            var (honest, late) = (New(12), New(5));
            await Start(honest, late);
            var there = honest.Skip(1).ToList();
            for (var day = 0; day < 4; day++) await NewSeatsDay(honest.Concat(late.Take(day + 1)), Array.Empty<V>(), late, new List<V>());
            await Apply(Tip + 10, new[] { Tx(honest[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            await NextChangePoint(_all.Skip(1));
            var sign = InDrawOrder(late.Skip(3));
            Down(late.Take(3));
            Assert.True(await AllSign(there[0], there.Skip(1), sign[0]));
            var held = (System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, string? Signature, long Epoch, string? Here)>)typeof(BaseValidatorSyncService)
                .GetField("_leftOutAnswers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            foreach (var (key, answer) in held.ToArray()) held[key] = answer with { At = answer.At.AddMinutes(-2) };
            Down(late.Except(sign.Take(1)));
            Assert.True(await AllSign(there[0], there.Skip(1), sign[0]));
            Down(late);
            Assert.False(await AllSign(there[0], there.Skip(1)));
        }

        /// <summary>
        /// A validator leaves; one new seat answers, one answers the validators that check it but not the one that sends the change,
        /// and one nobody. The removal alone is not signed, because the list holds with the two that answer: the sender gets the
        /// second one's signature from those that checked, and the change goes with both.
        /// </summary>
        [Fact]
        public async Task ANewSeatThatAnswersOnlyTheCheckers_HoldsNoRemovalBack()
        {
            var (honest, group, late) = (New(12), New(2), New(3));
            await Start(honest.Concat(group).ToList(), late);
            var (silent, choosy, ours, leaves) = (late[0], late[1], late[2], honest[0]);
            var there = honest.Skip(1).ToList();
            for (var day = 0; day < 2; day++) await NewSeatsDay(honest.Concat(group).Concat(late.Take(day + 1)), honest, late, group);
            Assert.DoesNotContain("proposeValidatorChange", _contract.Calls);
            await Apply(Tip + 10, new[] { Tx(leaves, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            await NextChangePoint(_all.Except(new[] { leaves }));
            var seed = VrfSeed.SeedMaterialAt(ValidatorSeats.ChangePointAtOrBelow(Tip));
            var sender = there.OrderBy(v => BaseSignerSetPolicy.RankOf(seed!, v.Base), StringComparer.Ordinal).First();
            Down(new[] { silent });
            _network.Refuses = (ip, caller) => ip == choosy.Ip && caller == sender.Vfx;
            await Loops(new[] { sender }, hours: 2);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(Bases(new[] { choosy, ours }), _contract.Add);
            Assert.Equal(new[] { leaves.Base }, _contract.Remove);
        }

        /// <summary>
        /// A validator leaves, two new seats sign and three do not. The drawn one of the two does not answer the sender but the validators
        /// that check, and they hand its signature back. The sender then works out anew who goes: that one alone, and not both.
        /// </summary>
        [Fact]
        public async Task WhenASignatureIsHandedBack_TheRuleSaysAnewWhoGoes()
        {
            var (honest, late) = (New(15), New(5));
            await Start(honest, late);
            for (var day = 0; day < 4; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            await Apply(Tip + 10, new[] { Tx(honest[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            await NextChangePoint(_all.Skip(1));
            var changePoint = ValidatorSeats.ChangePointAtOrBelow(Tip);
            var drawn = InDrawOrder(late.Skip(3))[0];
            var sender = SenderOf(honest.Skip(1));
            Down(late.Take(3));
            var asked = 0;
            _network.Refuses = (ip, _) => ip == drawn.Ip && System.Threading.Interlocked.Increment(ref asked) == 1;
            for (var pass = 0; pass < 12 && _contract.Calls.Count == 0; pass++)
            {
                asked = 0;                                               // the sender is the first to ask in each pass
                await Loops(new[] { sender }, hours: 0);
            }
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(new[] { drawn.Base }, _contract.Add);
            Assert.Equal(new[] { honest[0].Base }, _contract.Remove);
        }

        /// <summary>
        /// Two of the others' new seats do not answer for a week, three more do throughout, and two of the others leave meanwhile.
        /// The first removal goes alone, which costs the list nothing (12 need as many to refuse as 13). The second would, so
        /// it takes one of the three along, and no validator signs it without: 11 with the group's four on it could change nothing
        /// without them again.
        /// </summary>
        [Fact]
        public async Task ARemovalThatWeakensTheList_TakesAlongThoseThatAnswer()
        {
            var (honest, group, late) = (New(9), New(4), New(5));
            await Start(honest.Concat(group).ToList(), late);
            var (silent, answer) = (late.Take(2).ToList(), late.Skip(2).ToList());
            var sizes = new List<(int Add, int Remove)>();
            for (var day = 0; day < 20; day++)
            {
                if (day is 3 or 4) await Apply(Tip + 10, new[] { Tx(honest[day - 3], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                var there = honest.Skip(day < 3 ? 0 : day - 2 > 2 ? 2 : day - 2).ToList();
                var live = there.Concat(group).Concat(late.Take(day + 1)).ToList();
                if (_contract.Validators.Count == 12 && _contract.Eta == 0 && sizes.Count == 1)
                {
                    await NextChangePoint(live);
                    Down(group.Concat(silent));
                    Globals.ValidatorAddress = group[0].Vfx;
                    var request = BaseValidatorSyncService.SignedRequest("CHANGE", Array.Empty<string>(), new[] { honest[1].Base }, ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString());
                    foreach (var v in there)
                    {
                        Globals.ValidatorAddress = v.Vfx;
                        var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
                        Assert.Null(signature);
                        Assert.StartsWith(BaseValidatorSyncService.LeftOutSignsReason, reason);
                    }
                }
                await NewSeatsDay(live, live.Except(group), group.Concat(day < 8 ? silent : new List<V>()), group);
                if (_contract.Eta != 0 && (sizes.Count == 0 || sizes[^1] != (_contract.Add.Count, _contract.Remove.Count))) sizes.Add((_contract.Add.Count, _contract.Remove.Count));
            }
            Assert.Equal(new[] { (0, 1), (1, 1) }, sizes.Take(2));
            Assert.Equal(Bases(honest.Skip(2).Concat(group).Concat(late)), _contract.Validators.OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// What <paramref name="nodes"/> answer when <paramref name="member"/> asks each of them for the change that adds
        /// <paramref name="add"/> and takes off the validators due to leave: whether all sign it (null: they differ).
        /// </summary>
        private async Task<bool?> AllSign(V member, IEnumerable<V> nodes, params V[] add)
        {
            Globals.ValidatorAddress = member.Vfx;
            var request = BaseValidatorSyncService.SignedRequest("CHANGE", Bases(add).ToArray(), Due().Remove.ToArray(), ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString());
            var signed = new List<bool>();
            foreach (var v in nodes)
            {
                Globals.ValidatorAddress = v.Vfx;
                signed.Add((await BaseValidatorSyncService.SignValidatorUpdateAsync(request)).Signature != null);
            }
            return signed.Distinct().Count() == 1 ? signed[0] : null;
        }

        /// <summary>
        /// Twelve validators, three of them a group's. Two of the others leave, two of their new seats do not answer, and the group's
        /// new one does. It does not go along: eleven with four of the group's on it would be blocked by them, and the ten that the removal
        /// alone leaves with three are not.
        /// </summary>
        [Fact]
        public async Task RemovalsGoAlone_WhenTheOneThatSignsWouldMakeTheListEasierToBlock()
        {
            var (honest, group, late) = (New(9), New(3), New(3));
            await Start(honest.Concat(group).ToList(), late);
            var there = honest.Skip(2).ToList();
            for (var day = 0; day < 2; day++) await NewSeatsDay(honest.Concat(group).Concat(late.Take(day + 1)), Array.Empty<V>(), late, group);
            foreach (var leaver in honest.Take(2))                       // one a change point; no change could be sent at the first
            {
                await Apply(Tip + 10, new[] { Tx(leaver, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NextChangePoint(there.Concat(group).Concat(late));
            }
            Down(late.Take(2));
            Assert.Equal(2, Due().Remove.Count);
            Assert.False(await AllSign(group[0], there, late[2]));
            await NewSeatsLoops(there);
            Assert.Equal((0, 2), (_contract.Add.Count, _contract.Remove.Count));
            _contract.Execute();
            Assert.True(Independent(group.Append(late[2])));
        }

        /// <summary>
        /// Twelve validators, four of them a group's; one leaves, of the others or of the group itself. Two new seats sign, one of them the
        /// group's, and three of the others' do not. One goes along, and the draw says which: the validators sign it with that
        /// one and with nothing else, whoever asks. The group cannot take its own seat off to have two others come on.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheDrawSaysWhoGoesWithARemoval_NotTheSender(bool theirsLeaves)
        {
            var (honest, group, late) = (New(9), New(3), New(5));
            if (theirsLeaves) (honest, group) = (honest.Take(8).ToList(), group.Append(honest[8]).ToList());
            await Start(honest.Concat(group).ToList(), late);
            var (leaver, sign) = (theirsLeaves ? group[^1] : honest[0], late.Skip(3).ToList());
            var there = honest.Except(new[] { leaver }).ToList();
            for (var day = 0; day < 4; day++) await NewSeatsDay(honest.Concat(group).Concat(late.Take(day + 1)), Array.Empty<V>(), late, group);
            await Apply(Tip + 10, new[] { Tx(leaver, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            await NextChangePoint(_all.Except(new[] { leaver }));
            Down(late.Take(3));
            var drawn = InDrawOrder(sign);
            var asks = group.First(v => v != leaver);
            Assert.False(await AllSign(asks, there, drawn[1]));
            Assert.False(await AllSign(asks, there, sign.ToArray()));
            Assert.False(await AllSign(asks, there));
            Assert.True(await AllSign(asks, there, drawn[0]));
            await NewSeatsLoops(there);
            Assert.Equal(new[] { drawn[0].Base }, _contract.Add);
            Assert.Equal(new[] { leaver.Base }, _contract.Remove);
        }

        /// <summary>
        /// Nine validators and five new seats, four of which never answer. One validator leaves, and the list may not get shorter than two
        /// thirds of the seats, nine: the new seat that signs takes its place in the same change.
        /// </summary>
        [Fact]
        public async Task AValidatorThatLeft_IsReplacedInOneChange_WhereTheFloorKeepsItsRemovalBack()
        {
            var (honest, group, late) = (New(7), New(2), New(5));
            await Start(honest.Concat(group).ToList(), late);
            var there = honest.Skip(1).ToList();
            for (var day = 0; day <= 5; day++)
            {
                if (day == 5) await Apply(Tip + 10, new[] { Tx(honest[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NewSeatsDay((day < 5 ? honest : there).Concat(group).Concat(late.Take(day + 1)), there.Concat(group), late.Take(4).Concat(day < 5 ? Array.Empty<V>() : honest.Take(1)), group);
            }
            Assert.Empty(Due().Remove);                                  // none may go by itself
            Assert.Equal((late[4].Base, honest[0].Base), (Assert.Single(_contract.Add), Assert.Single(_contract.Remove)));
        }

        /// <summary>Fourteen validators, <paramref name="leavers"/> of which leave while as many new seats enter.</summary>
        private async Task<(List<V> There, List<V> Late)> ManyLeave(int leavers)
        {
            var (listed, late) = (New(14), New(leavers));
            await Start(listed, late);
            for (var day = 0; day < leavers; day++)
            {
                await Apply(Tip + 10, new[] { Tx(listed[day], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NextChangePoint(listed.Skip(day + 1).Concat(late.Take(day + 1)));
            }
            return (listed.Skip(leavers).ToList(), late);
        }

        /// <summary>Saves a seat past its exit clock, out of the change point's set and its number of seats as a change point leaves it.</summary>
        private static void NotCounted(ValidatorSeatRow row, long changePoint)
        {
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Update(row);
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            var set = sets.FindById(changePoint);
            Assert.True(set.Members.Remove(row.Address));
            set.Reference--;
            sets.Update(set);
            Assert.False(ValidatorSeats.CountsInReference(row, changePoint));
        }

        /// <summary>By the draw as every node makes it now: by the change point at which the newest of the seats off the list first came in.</summary>
        private List<V> InDrawOrder(IEnumerable<V> who)
        {
            var seed = VrfSeed.SeedMaterialAt(SeatsOffTheList().Max(FirstIn))!;
            return who.OrderBy(v => BaseSignerSetPolicy.RankOf(seed, v.Base), StringComparer.Ordinal).ToList();
        }

        private List<V> SeatsOffTheList() => _all.Where(v => ValidatorSeats.Row(v.Vfx) is { } row && ValidatorSeats.InReference(row) && !_contract.Validators.Contains(v.Base)).ToList();

        /// <summary>The first change point whose set holds a seat.</summary>
        private static long FirstIn(V v)
        {
            var at = Seats;
            while (!ValidatorSeats.SetAt(at)!.Members.Contains(v.Vfx)) at += Day;
            return at;
        }

        /// <summary>
        /// Two of the others' seats are off the list and signed for nobody, two more are there and wait: with them the list would be no harder to block. A
        /// group's three keep silent too, or let one of them be suspended and come back, or have the contract's nonce go up. That brings them no
        /// other draw. When they sign at last, the three go that would have gone on the first day, and the others can do without the group.
        /// </summary>
        [Theory]
        [InlineData(5, 1, false)]
        [InlineData(5, 1, true)]
        [InlineData(9, 3, true)]
        public async Task ASilentGroup_GetsNoNewDraw_HoweverLongItWaits(int others, int inGroup, bool returns)
        {
            var (honest, group, late) = (New(others), New(inGroup), New(7));
            await Start(honest.Concat(group).ToList(), late);
            var (away, five) = (late.Take(2).ToList(), late.Skip(2).ToList());
            for (var day = 0; day < 7; day++) await NextChangePoint(honest.Concat(group).Concat(late.Take(day + 1).Except(day > 1 ? away : new List<V>())));
            List<string> Drawn() => RuleNow().Goes(five.Select(v => v.Base).ToList()).Add.ToList();
            var first = Drawn();
            Assert.Equal(Bases(InDrawOrder(five).Take(3)), first);
            // Whose they are is told only now, so that the draw does not suit the group.
            var drawn = five.Where(v => first.Contains(v.Base)).ToList();
            var there = drawn.Take(2).ToList();
            var theirs = group.Concat(five.Except(there)).ToList();
            var newest = late[^1];
            for (var day = 0; day < 11; day++)
            {
                var goneQuiet = returns && day is > 1 and < 6;
                var live = _all.Except(away).Except(goneQuiet ? new[] { newest } : Array.Empty<V>()).ToList();
                if (day % 10 == 0) await NewSeatsDay(live, honest.Concat(there), theirs.Concat(away), theirs);
                else await NextChangePoint(live);
                Assert.Empty(_contract.Calls);
                _contract.Nonce++;
                if (Row(newest).State == SeatState.Seat) Assert.Equal(first, Drawn());
            }
            Assert.Equal(returns, Row(newest).EnteredAtHeight > FirstIn(newest));
            await NewSeatsDay(_all.Except(away), honest.Concat(there), away, theirs);
            Assert.Equal(first, _contract.Add);
            _contract.Execute();
            Assert.True(Independent(theirs));
        }

        /// <summary>
        /// The same group waits for a moment at which those of the others that are there do not answer, one that the draw takes or both. It signs just
        /// then, and its own validators send the change. The two signed ahead of time, so the draw holds for them all the same: the three go that would
        /// have gone with everybody there, and the others can do without the group.
        /// </summary>
        [Theory]
        [InlineData(5, 1, 1)]
        [InlineData(5, 1, 2)]
        [InlineData(9, 3, 2)]
        public async Task ASilentGroup_GainsNothingByAMoment_AtWhichOthersDoNotAnswer(int others, int inGroup, int notAnswering)
        {
            var (honest, group, late) = (New(others), New(inGroup), New(7));
            await Start(honest.Concat(group).ToList(), late);
            var (away, five) = (late.Take(2).ToList(), late.Skip(2).ToList());
            for (var day = 0; day < 7; day++) await NextChangePoint(honest.Concat(group).Concat(late.Take(day + 1).Except(day > 1 ? away : new List<V>())));
            var order = InDrawOrder(five);
            var there = notAnswering == 1 ? new List<V> { order[2], order[4] } : order.Take(2).ToList();
            var theirs = group.Concat(five.Except(there)).ToList();
            await NewSeatsDay(_all.Except(away), honest.Concat(there), theirs.Concat(away), theirs);
            foreach (var v in there) { Globals.ValidatorAddress = v.Vfx; await BaseValidatorSyncService.SyncOnceAsync(); }
            Assert.True(System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10)));
            Assert.Empty(_contract.Calls);

            await NextChangePoint(_all.Except(away));
            Down(away.Concat(there.Take(notAnswering)));
            // By this block it has been the turn of one of the group's to send, wherever its turns come.
            await Apply(Tip + 9 * BaseValidatorSyncService.SubmitTurnBlocks);
            await Loops(group, hours: 0.5);
            Assert.Equal(Bases(order.Take(3)), _contract.Add);
            _contract.Execute();
            Assert.True(Independent(theirs));
        }

        /// <summary>
        /// The draw is made anew by another new seat, by nothing that a seat does which has been one. The change point it goes by is the first that held the newest
        /// of the seats off the list with the bond it has now: not the one of a return, and not that of a bond given up since.
        /// </summary>
        [Fact]
        public async Task TheDraw_IsMadeAnew_OnlyByAnotherNewSeat()
        {
            var (honest, late) = (New(6), New(3));
            await Start(honest, late);
            long Newest() => ValidatorSeats.NewestFirstEntry(SeatsOffTheList().Select(Row).ToList());
            async Task<long> Point(IEnumerable<V> live) { await NextChangePoint(live, settled: false); return ValidatorSeats.ChangePointAtOrBelow(Tip); }

            var entered = await Point(honest.Append(late[0]));
            Assert.Equal(entered, Newest());
            var second = await Point(honest.Concat(late.Take(2)));
            Assert.Equal(second, Newest());
            for (var day = 0; day < 4; day++) await Point(honest.Append(late[0]));
            Assert.Equal((SeatState.Suspended, second), (Row(late[1]).State, Newest()));
            var back = await Point(honest.Concat(late.Take(2)));
            Assert.Equal((SeatState.Seat, back, second), (Row(late[1]).State, Row(late[1]).EnteredAtHeight, Newest()));
            // The first one too, so that it came in last: what counts is still when each was new.
            for (var day = 0; day < 4; day++) await Point(honest.Append(late[1]));
            back = await Point(honest.Concat(late.Take(2)));
            Assert.Equal((back, second), (Row(late[0]).EnteredAtHeight, Newest()));
            Assert.Equal(entered, ValidatorSeats.NewestFirstEntry(new[] { Row(late[0]) }));
            var third = await Point(_all);
            Assert.Equal((SeatState.Seat, third), (Row(late[2]).State, Newest()));
            // With another bond it is a new seat, though its row remembers a suspension.
            var row = Row(late[0]);
            row.AgedAtHeight = back;
            Assert.Equal(back, ValidatorSeats.NewestFirstEntry(new[] { row }));
        }

        /// <summary>A validator that lacks the block the draw goes by signs no change and sends none: it does not draw by another.</summary>
        [Fact]
        public async Task WithoutTheBlockOfTheDraw_AValidatorSignsNoChange()
        {
            var (listed, late) = (New(6), New(3));
            await Start(listed, late);
            for (var day = 0; day < 4; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            var block = BlockchainData.GetBlockByHeight(FirstIn(late[2]))!;
            Assert.True(FirstIn(late[2]) < ValidatorSeats.ChangePointAtOrBelow(Tip));
            Down(Array.Empty<V>());
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == block.Height);
            await Assert.ThrowsAsync<NodeStateFaultException>(() => AllSign(listed[0], listed.Skip(1), late.ToArray()));
            await Assert.ThrowsAsync<NodeStateFaultException>(() => Loops(listed, hours: 0));
            Assert.Empty(_contract.Calls);
            BlockchainData.GetBlocks().InsertSafe(block);
            await Loops(listed, hours: 0);
            Assert.Equal(Bases(late), _contract.Add);
        }

        /// <summary>The rule every node goes by now.</summary>
        private BaseSignerSetPolicy.BySignaturesV6 RuleNow(Func<string, bool>? hasKey = null)
        {
            var changePoint = ValidatorSeats.ChangePointAtOrBelow(Tip);
            var contacts = BaseSignerSetPolicy.SeatContactsV6(Tip).Where(c => hasKey?.Invoke(c.Key) ?? true).ToDictionary(c => c.Key, c => c.Value);
            var (target, seed) = (BaseSignerSetPolicy.TargetV6(changePoint, Tip + 1, contacts)!, BaseSignerSetPolicy.DrawSeedV6(changePoint, _contract.Nonce)!);
            var change = BaseSignerSetPolicy.ChangeTo(changePoint, target, _contract.Validators, seed, null, contacts);
            return BaseSignerSetPolicy.BySignaturesV6.Of(change, target, _contract.Validators, seed, null, contacts)!;
        }

        /// <summary>
        /// Seven of fourteen validators left, and of seven new seats one or two sign. The floor of ten lets as many leave as those make up for, and
        /// not the seven that could go if all signed. While a second one answers, the change with the first alone and fewer removals is refused.
        /// </summary>
        [Fact]
        public async Task AsManyLeave_AsThoseThatSignMakeUpFor()
        {
            var (there, late) = await ManyLeave(7);
            var listed = _all.Except(late).ToList();
            Down(late.Skip(2));
            var rule = RuleNow();
            var leave = Bases(InDrawOrderOfLeaving(listed.Take(7).ToList()).Take(5));
            foreach (var one in late.Take(2))
            {
                Globals.ValidatorAddress = there[0].Vfx;
                var (add, remove) = rule.Goes(new[] { one.Base });
                Assert.Equal((1, 5), (add.Length, remove.Length));
                Assert.Equal(leave, remove);
                var request = BaseValidatorSyncService.SignedRequest("CHANGE", add, remove, ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString());
                Globals.ValidatorAddress = there[1].Vfx;
                var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
                Assert.Null(signature);
                Assert.StartsWith(BaseValidatorSyncService.LeftOutSignsReason, reason);
            }
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            Down(late.Skip(1));
            await Loops(there, hours: 3);
            Assert.Equal((1, 5), (_contract.Add.Count, _contract.Remove.Count));
        }

        /// <summary>
        /// Validators left, new ones come on in the same change, and the operators take one that left off by hand as well, before the change
        /// is sent or while it stands. With what the change adds the list keeps the floor, so they sign the removal and nobody cancels it. A
        /// removal of one more, that the floor kept out of the change, is refused.
        /// </summary>
        [Theory]
        [InlineData(5, 5, true)]
        [InlineData(5, 5, false)]
        [InlineData(6, 2, true)]
        [InlineData(6, 2, false)]
        [InlineData(7, 1, false)]
        public async Task ARemovalByHand_StandsBesideAChangeThatKeepsTheFloor(int leavers, int sign, bool removalFirst)
        {
            var (there, late) = await ManyLeave(leavers);
            Down(late.Skip(sign));
            var left = Due().Leavers;
            Assert.Equal(leavers, left.Count);
            if (removalFirst) Assert.Null(await TakeOff(there, left[^1]));
            await Loops(there, hours: 3);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
            Assert.Equal(sign, _contract.Add.Count);
            if (left.Except(_contract.Remove).FirstOrDefault() is { } keptBack && !removalFirst) Assert.Contains("fewer than", await TakeOff(there, keptBack));
            if (!removalFirst) Assert.Null(await TakeOff(there, _contract.Remove[0]));
            await Loops(there, hours: 8);
            Assert.NotNull(_contract.Removal);
            Assert.Equal(new[] { "proposeValidatorChange" }, _contract.Calls);
        }

        /// <summary>The operators of <paramref name="there"/> sign a removal by hand of <paramref name="name"/> and it stands on the contract; why the first that refuses does.</summary>
        private async Task<string?> TakeOff(List<V> there, string name)
        {
            foreach (var v in there)
            {
                Globals.ValidatorAddress = v.Vfx;
                var given = await BaseAdminSigningService.SignAsync(new BaseAdminSigningService.Request { Action = BaseAdminSigningService.ProposeRemoval, Validators = new[] { name }, VfxBlockHeight = Tip });
                if (!given.Success) return given.Error;
            }
            (_contract.Removal, _contract.RemovalHeight) = ((new List<string> { name }, TimeUtil.GetTime() + V6Contract.Delay), Tip);
            _contract.Nonce++;
            ForgetReads();
            return null;
        }

        /// <summary>A validator that left, which the floor kept out of a change, can be removed by hand once that change has lapsed.</summary>
        [Fact]
        public async Task AChangeThatLapsed_NoLongerCountsInARemovalByHand()
        {
            var (there, late) = await ManyLeave(7);
            Down(late.Skip(1));
            var left = Due().Leavers;
            await Loops(there, hours: 3);
            var keptBack = left.Except(_contract.Remove).First();
            Assert.Contains("fewer than", await TakeOff(there, keptBack));
            _contract.Pass(TimeSpan.FromSeconds(V6Contract.Delay + BaseValidatorSyncService.ProposalGraceSeconds));
            Assert.Null(await TakeOff(there, keptBack));
        }

        /// <summary>A seat whose Base key this node does not know counts as missing, like one that does not sign.</summary>
        [Fact]
        public async Task ASeatWithoutAKnownKey_CountsAsMissing()
        {
            var (listed, late) = (New(7), New(3));
            await Start(listed, late);
            for (var day = 0; day < 3; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            var signs = new[] { late[2].Base };
            Assert.Empty(RuleNow().Goes(signs).Add);
            Assert.Empty(RuleNow(hasKey: a => !late.Take(2).Any(v => v.Vfx == a)).Goes(signs).Add);
            Assert.Equal(Bases(late.Skip(1)), RuleNow(hasKey: a => a != late[0].Vfx).Goes(Bases(late.Skip(1)).ToArray()).Add);
        }

        /// <summary>
        /// A validator leaves. Of four new seats two do not sign, one does, and one that a finality outage suspended, past its exit clock so that
        /// the number of seats does not count it, is not due to come on until it is counted again. What goes is the same whether the
        /// one that signs does so for all validators or for some.
        /// </summary>
        [Fact]
        public async Task ANewSeatThatIsNotCounted_IsNotDueToComeOn()
        {
            var (honest, late) = (New(13), New(4));
            await Start(honest, late);
            for (var day = 0; day < 4; day++) await NextChangePoint(honest.Concat(late.Take(day + 1)));
            await Apply(Tip + 10, new[] { Tx(honest[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            await NextChangePoint(_all.Skip(1));
            var (row, changePoint) = (Row(late[3]), ValidatorSeats.ChangePointAtOrBelow(Tip));
            (row.State, row.SuspendedForFinality, row.SuspendedAtHeight, row.ExitClockFromHeight, row.AwayClockFromHeight) =
                (SeatState.Suspended, true, changePoint - Day, changePoint - Globals.SeatSuspendedExitBlocks, changePoint - 2 * Day);
            NotCounted(row, changePoint);
            Assert.Contains(late[3].Base, BaseSignerSetPolicy.TargetV6(changePoint, Tip + 1)!);
            Assert.Equal(Bases(late.Take(3)), Due().Add);
            Assert.Equal(new[] { honest[0].Base }, Due().Remove);

            var all = RuleNow().Goes(new[] { late[2].Base });
            foreach (var part in new[] { new[] { late[2].Base }, Array.Empty<string>() }.Where(p => !all.Add.Except(p).Any()))
            {
                var some = RuleNow().Goes(part);
                Assert.Equal(all.Add, some.Add);
                Assert.Equal(all.Remove, some.Remove);
            }
        }

        /// <summary>Two wait of those that sign, and none when more are due to come on and leave than one change has room for, those that the floor holds back included.</summary>
        [Theory]
        [InlineData(65, 65, 4, true)]
        [InlineData(66, 65, 4, false)]
        [InlineData(65, 66, 4, false)]
        [InlineData(65, 66, 120, false)]
        public async Task WithMoreDueThanAChangeHasRoomFor_NoneWaits(int come, int leave, int seats, bool ruled)
        {
            await Start(New(4));
            var on = Enumerable.Range(0, leave + 60).Select(i => Numbered('a', i)).ToList();
            var target = on.Skip(leave).Concat(Enumerable.Range(0, come).Select(i => Numbered('b', i))).ToList();
            var changePoint = ValidatorSeats.ChangePointAtOrBelow(Tip);
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            var set = sets.FindById(changePoint);
            set.Reference = seats;
            sets.Update(set);
            var change = BaseSignerSetPolicy.ChangeTo(changePoint, target, on, "seed");
            Assert.Equal((leave, Math.Min(leave, on.Count - (2 * seats + 2) / 3)), (change.Leavers.Count, change.Remove.Count));
            var rule = BaseSignerSetPolicy.BySignaturesV6.Of(change, target, on, "seed", null, BaseSignerSetPolicy.SeatContactsV6(Tip))!;
            var sign = Enumerable.Range(1, change.Add.Count - 3).Last(n => (on.Count - change.Remove.Count + n) % 3 == 2);
            var goes = rule.Goes(change.Add.Take(sign).ToList());
            Assert.Equal((ruled ? sign - 2 : sign, change.Remove.Count), (goes.Add.Length, goes.Remove.Length));
        }

        /// <summary>A seat suspended for its silence and past its exit clock is not in the number of seats nor due to come on: it is not missing.</summary>
        [Fact]
        public async Task ASeatTheReferenceDoesNotCount_IsNotMissing()
        {
            var (listed, late) = (New(7), New(3));
            await Start(listed, late);
            for (var day = 0; day < 3; day++) await NextChangePoint(listed.Concat(late.Take(day + 1)));
            Assert.Empty(RuleNow().Goes(new[] { late[2].Base }).Add);
            var (row, changePoint) = (Row(late[0]), ValidatorSeats.ChangePointAtOrBelow(Tip));
            (row.State, row.SuspendedAtHeight, row.ExitClockFromHeight) = (SeatState.Suspended, changePoint - Day, changePoint - Globals.SeatSuspendedExitBlocks);
            NotCounted(row, changePoint);
            Assert.Equal(new[] { late[2].Base }, RuleNow().Goes(new[] { late[2].Base }).Add);
        }

        /// <summary>
        /// Thirteen validators, one of them a group's, whose new seats do not answer, so that one of the others' waits and the list falls behind the
        /// seats. Then all of them sign on the day the group's validator leaves. It does not stay on the list beside them, held by the
        /// floor: twenty with seven of the group's on it could change nothing without them, and nobody else was ever silent.
        /// </summary>
        [Fact]
        public async Task AValidatorThatLeft_IsNotKeptBesideTheNewSeatsOfItsGroup()
        {
            var (honest, group, late) = (New(12), New(1), New(7));
            await Start(honest.Concat(group).ToList(), late);
            var (ours, theirs) = (late[2], group.Concat(late).Where(v => v != late[2]).ToList());
            for (var day = 0; day < 12; day++)
            {
                if (day == 6) await Apply(Tip + 10, new[] { Tx(group[0], TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NewSeatsDay(honest.Concat(day < 6 ? group : new List<V>()).Concat(late.Take(day + 1)), honest.Append(ours), day == 6 ? Array.Empty<V>() : theirs, theirs);
            }
            Assert.DoesNotContain(group[0].Base, _contract.Validators);
        }

        /// <summary>
        /// A removal of two of the others stands beside the change. The list both leave is what counts: the group's new seat is not
        /// signed for while the two, still seats, would be off it.
        /// </summary>
        [Fact]
        public async Task ValidatorsAPendingRemovalTakesOff_CountAsMissing()
        {
            var (honest, group, late) = (New(7), New(2), New(1));
            await Start(honest.Concat(group).ToList(), late);
            await NextChangePoint(_all);
            Down(Array.Empty<V>());
            async Task<(string? Signature, string Reason)> Asked()
            {
                ForgetReads();
                Globals.ValidatorAddress = group[0].Vfx;
                var request = BaseValidatorSyncService.SignedRequest("CHANGE", new[] { late[0].Base }, Array.Empty<string>(), ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString());
                Globals.ValidatorAddress = honest[2].Vfx;
                return await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
            }
            Assert.NotNull((await Asked()).Signature);
            _contract.Removal = (Bases(honest.Take(2)).ToList(), TimeUtil.GetTime() + 40 * 3600);
            Assert.Equal((null, BaseValidatorSyncService.AdditionsWaitReason), await Asked());
        }

        /// <summary>More additions are due than one change has room for, and some do not answer: those that do go at once, as many as were drawn.</summary>
        [Fact]
        public async Task WithMoreNewSeatsThanAChangeHasRoomFor_NoneWaits()
        {
            var seats = New(BaseSignerSetPolicy.MaxChangeV6 + 25);
            await Start(seats);
            var listed = seats.Take(12).ToList();
            _contract.Validators = Bases(listed).ToList();
            await NextChangePoint(seats);
            var due = Due();
            Assert.Equal(BaseSignerSetPolicy.MaxChangeV6, due.Add.Count);
            var silent = seats.Where(v => due.Add.Contains(v.Base)).Take(11).ToList();        // 101 on the list; 99 if two waited
            Down(silent);
            await Loops(listed, hours: 1);
            Assert.Equal(due.Add.Except(Bases(silent)), _contract.Add);
        }

        /// <summary>The arithmetic, against the contract's own thresholds, for every list up to 200 and every number of seats missing from it.</summary>
        [Fact]
        public void TheListHoldsWithoutTheMissing_ExactlyWhenNoGroupUnderAThirdBlocksIt()
        {
            for (var listed = 3; listed <= 200; listed++)
                for (var missing = 0; missing <= 60; missing++)
                {
                    var largest = Enumerable.Range(0, listed + 1).Last(g => 3 * g < listed + missing);
                    Assert.Equal(listed - largest >= V6Contract.Need(listed), BaseSignerSetPolicy.HoldsWithout(listed, missing));
                }
        }

        private static string Numbered(char kind, int i) => $"0x{kind}{i:x39}";

        private delegate (string[] Add, string[] Remove) What(IEnumerable<int> here, IEnumerable<int>? ahead = null);

        /// <summary>
        /// The rule for a list of <paramref name="listed"/> validators of which <paramref name="leavers"/> are due to leave: what goes when these of
        /// <paramref name="signed"/> new seats are there, and those signed ahead of time.
        /// </summary>
        private static What RuleFor(int floor, int listed, int leavers, int signed, int silent, string seed) => RuleFor(floor, listed, leavers, signed, silent, seed, 0, 0);

        /// <summary>
        /// The same beside seats that are not in the number of seats: <paramref name="uncounted"/> of the validators on the list, and <paramref name="uncountedOff"/>
        /// that are not on it. Those <paramref name="dueOfLate"/> have not been due for long.
        /// </summary>
        private static What RuleFor(int floor, int listed, int leavers, int signed, int silent, string seed, int uncounted, int uncountedOff, IEnumerable<string>? dueOfLate = null)
        {
            var on = Enumerable.Range(0, listed).Select(i => Numbered('a', i)).ToList();
            var seats = on.Skip(leavers + uncounted).Concat(Enumerable.Range(0, signed).Select(i => Numbered('b', i))).Concat(Enumerable.Range(0, silent).Select(i => i % 2 == 0 ? Numbered('c', i) : ""));
            var rule = new BaseSignerSetPolicy.BySignaturesV6(floor, seed, on.Select(a => a.Replace('a', 'A')), on.Take(leavers).ToList(), null, seats,
                uncounted: on.Skip(leavers).Take(uncounted).Concat(Enumerable.Range(0, uncountedOff).Select(i => i == 0 ? "" : Numbered('d', i))).ToList(),
                dueOfLate: dueOfLate?.ToHashSet());                                                                                    // the contract's addresses come in mixed case
            return (here, ahead) => rule.Goes(here.Select(i => Numbered('b', i)).ToList(), ahead?.Select(i => Numbered('b', i)));
        }

        /// <summary>
        /// The rule over small lists, for every number of validators that leave, of new seats that sign and of those that do not. What goes is
        /// what goes of any part of the signatures that has it all; one silent seat holds nobody back, and any number no more than two that sign;
        /// the floor holds, and keeps nobody it need not. With up to three silent, a change that only adds leaves no group under a third of the
        /// seats the block, but for the seats of the others that wait.
        /// </summary>
        [Fact]
        public void WhatGoesOfAChange_IsAgreedOn_AndHoldsBackNoMoreThanItMust()
        {
            var draw = new Random(7);
            for (var listed = 3; listed <= 9; listed++)
                foreach (var leavers in new[] { 0, 1, 2 })
                    for (var signed = 0; signed <= 5; signed++)
                        for (var silent = 0; silent <= 6; silent++)
                            foreach (var floor in new[] { 3, listed, listed + 2, listed + 7 })
                            {
                                var seed = $"seed|{draw.Next()}";
                                var goes = RuleFor(floor, listed, leavers, signed, silent, seed);
                                var (add, remove) = goes(Enumerable.Range(0, signed));
                                var at = $"{listed} on, {leavers} leave, {signed} sign, {silent} do not, floor {floor}: +{add.Length} -{remove.Length}";
                                var rest = Enumerable.Range(0, signed).Where(i => !add.Contains(Numbered('b', i))).OrderBy(_ => draw.Next()).ToList();
                                var going = Enumerable.Range(0, signed).Except(rest).ToList();
                                for (var more = 0; more <= rest.Count; more++)
                                {
                                    var part = goes(going.Concat(rest.Take(more)));
                                    Assert.True(add.SequenceEqual(part.Add) && remove.SequenceEqual(part.Remove), $"{at}; of {going.Count + more} +{part.Add.Length} -{part.Remove.Length}");
                                }
                                Assert.True(add.All(a => rest.All(i => string.CompareOrdinal(BaseSignerSetPolicy.RankOf(seed, a), BaseSignerSetPolicy.RankOf(seed, Numbered('b', i))) < 0)), $"{at}; not the drawn ones");
                                Assert.Equal(Enumerable.Range(0, leavers).Select(i => Numbered('a', i)).OrderBy(a => BaseSignerSetPolicy.RankOf(seed, a), StringComparer.Ordinal).Take(remove.Length).OrderBy(a => a, StringComparer.Ordinal), remove);
                                Assert.True(rest.Count <= (silent <= 1 ? 0 : 2), at);
                                if (remove.Length > 0) Assert.True(listed - remove.Length + add.Length >= floor, at);
                                // One that left stays for the floor, or where the list does not hold and with it needs no more signatures and is harder to block.
                                var after = listed - remove.Length + add.Length;
                                var holds = BaseSignerSetPolicy.HoldsWithout(after, signed + silent - add.Length);
                                if (remove.Length < leavers) Assert.True(after - add.Length - 1 + signed < floor || (after % 3 == 0 && !BaseSignerSetPolicy.HoldsWithout(after - 1, signed + silent - add.Length)), at);
                                if (remove.Length > 0 && !holds) Assert.False(after % 3 == 2, at);
                                if (leavers > 0 && signed > 0) Assert.True(add.Length + remove.Length > 0, at);
                                // All go where that makes the list no harder to block only if nobody would go otherwise.
                                if (remove.Length == 0 && signed > 0 && rest.Count == 0 && !BaseSignerSetPolicy.HoldsWithout(listed + signed, silent) && (listed + signed) % 3 != 0)
                                    Assert.True(leavers > 0 && Enumerable.Range(1, signed).All(n => (listed + n) % 3 > listed % 3), at);
                                if (leavers == 0 && silent <= 3 && add.Length > 0) Assert.True(BaseSignerSetPolicy.HoldsWithout(listed + add.Length, silent), at);
                            }
        }

        /// <summary>
        /// The same with seats that signed ahead of time and are away. Those that are there all go wherever the list then holds. Those that are away go only
        /// where it does not without them, and no more than make it hold. Where it does not hold with all of them, the draw alone says who goes, and who
        /// is there makes no difference. What goes stays the same whichever of the others show that they are there, sign, or do neither for one
        /// validator: that is what the validators agree by.
        /// </summary>
        [Fact]
        public void WhatGoesOfAChange_WithSeatsThatAreAway_IsAgreedOn_AndTakesNoMoreOfThemThanItNeeds()
        {
            var draw = new Random(11);
            var (needed, together, drawn) = (0, 0, 0);
            for (var listed = 3; listed <= 9; listed++)
                foreach (var leavers in new[] { 0, 1, 2 })
                    for (var here = 0; here <= 4; here++)
                        for (var away = 1; away <= 4; away++)
                            for (var silent = 0; silent <= 3; silent++)
                                foreach (var floor in new[] { 3, listed, listed + 3 })
                                {
                                    var seed = $"seed|{draw.Next()}";
                                    var goes = RuleFor(floor, listed, leavers, here + away, silent, seed);
                                    var (there, ahead) = (Enumerable.Range(0, here).ToList(), Enumerable.Range(here, away).ToList());
                                    var (add, remove) = goes(there, ahead);
                                    bool Goes(int i) => add.Contains(Numbered('b', i));
                                    var (theirs, stay) = (ahead.Count(Goes), listed - remove.Length);
                                    var at = $"{listed} on, {leavers} leave, {here} there, {away} away, {silent} silent, floor {floor}: +{add.Length} ({theirs} away) -{remove.Length}";
                                    var holds = BaseSignerSetPolicy.HoldsWithout(stay + add.Length, here + away + silent - add.Length);
                                    var all = there.Concat(ahead).ToList();
                                    var waits = there.Any(i => !Goes(i));
                                    if (!holds || waits)
                                    {
                                        Assert.Equal(all.OrderBy(i => BaseSignerSetPolicy.RankOf(seed, Numbered('b', i)), StringComparer.Ordinal).Take(add.Length).Select(i => Numbered('b', i)).OrderBy(a => a, StringComparer.Ordinal), add);
                                        Assert.True(all.Count - add.Length <= 2, at);
                                        if (theirs > 0 && waits) drawn++;
                                    }
                                    // One that is there waits only where the list does not hold with all that signed (one that left can stay in the end).
                                    Assert.True(!waits || Enumerable.Range(remove.Length, 2).Any(n => n <= leavers && !BaseSignerSetPolicy.HoldsWithout(listed - n + all.Count, silent)), at);
                                    if (theirs > 0 && holds && (remove.Length == 0 || stay + add.Length > floor))
                                        Assert.False(BaseSignerSetPolicy.HoldsWithout(stay + add.Length - 1, here + away + silent - add.Length + 1), at + "; one more than it needs");
                                    if (theirs > 0) needed++;
                                    if (theirs > 1) together++;
                                    for (var turn = 0; turn < 6; turn++)
                                    {
                                        // Of those that do not go: one that is there may count as away or as silent, one that is away as silent. Where some wait, one that goes may count as either.
                                        var state = Enumerable.Range(0, here + away).ToDictionary(i => i, i => Goes(i) ? (waits ? draw.Next(1, 3) : i < here ? 2 : 1) : draw.Next(i < here ? 3 : 2));
                                        var part = goes(all.Where(i => state[i] == 2), all.Where(i => state[i] == 1));
                                        Assert.True(add.SequenceEqual(part.Add) && remove.SequenceEqual(part.Remove), $"{at}; to another +{part.Add.Length} -{part.Remove.Length}");
                                    }
                                }
            Assert.True(needed > 100 && together > 100 && drawn > 100, $"{needed} {together} {drawn}");
        }

        /// <summary>
        /// The rule beside validators that have their seat and are not in the number of seats, over small lists. None of them makes room for nobody, and
        /// at most one stays beside what goes, unless the floor needs more. When all new seats sign, no group with under a third of the seats that count
        /// has the block with whatever stays. One that left is held no longer than on a list where all seats count. A change that takes validators off
        /// and would leave the list to a group once they are back waits while all of it has been due only of late; one that has been due for long ends that. What goes stays the same whichever
        /// of the others show that they are there, sign, or do neither for one validator.
        /// </summary>
        [Fact]
        public void WhatGoesBesideSeatsThatAreNotCounted_IsAgreedOn_AndLeavesNoGroupTheBlock()
        {
            var draw = new Random(13);
            var (stays, waits, room, held) = (0, 0, 0, 0);
            static int Most(int seats) => (seats - 1) / 3;
            for (var counted = 3; counted <= 9; counted++)
                for (var uncounted = 0; uncounted <= 4; uncounted++)
                    for (var uncountedOff = uncounted == 0 ? 1 : 0; uncountedOff <= 1; uncountedOff++)
                        foreach (var leavers in new[] { 0, 1, 2 })
                            for (var here = 0; here <= 3; here++)
                                for (var away = 0; away <= 1; away++)
                                    for (var silent = 0; silent <= 3; silent++)
                                    {
                                        var (listed, off, seed) = (counted + uncounted + leavers, here + away + silent, $"seed|{draw.Next()}");
                                        var floor = Math.Max(3, (2 * (counted + off) + 2) / 3);
                                        What Rule(IEnumerable<string>? late) => RuleFor(floor, listed, leavers, here + away, silent, seed, uncounted, uncountedOff, late);
                                        var (there, ahead) = (Enumerable.Range(0, here).ToList(), Enumerable.Range(here, away).ToList());
                                        var (add, remove) = Rule(null)(there, ahead);
                                        var room1 = remove.Intersect(Enumerable.Range(leavers, uncounted).Select(i => Numbered('a', i))).ToList();
                                        var (made, left, seats) = (room1.Count, listed + add.Length - remove.Length, counted + off);
                                        var at = $"{counted} counted and {uncounted} not on the list, {uncountedOff} not off it, {leavers} leave, {here} there, {away} away, {silent} silent: +{add.Length} -{remove.Length} ({made} make room)";
                                        if (add.Length + remove.Length == made)
                                        {
                                            Assert.True(made == 0, at);
                                            Assert.True(here + leavers == 0 || silent > 0, at);
                                            // One that left is held for want of new ones, as without such seats, and not where two of them are on the list.
                                            Assert.True(leavers == 0 ? here <= 2 : uncounted <= 1 && here + away == 0, at);
                                        }
                                        else
                                        {
                                            Assert.True(uncounted - made <= 1 || left == floor, at);
                                            Assert.True(made == 0 || left >= floor, at);
                                            if (silent + away == 0 || (uncounted > made && left > floor)) Assert.True(Most(seats) + uncounted - made <= left / 3, at);
                                            // None stays only where a group would gain by it.
                                            if (silent + away == 0 && uncounted > 0 && made == uncounted) Assert.True(Most(seats) + 1 > (left + 1) / 3, at);
                                            if (made < uncounted) stays++;
                                            if (made > 0) room++;
                                        }
                                        var goes = add.Concat(remove).Except(room1).ToList();
                                        var everybody = Enumerable.Range(0, here + away).Select(i => Numbered('b', i)).Concat(Enumerable.Range(0, leavers).Select(i => Numbered('a', i))).ToList();
                                        var wait = uncounted + uncountedOff > 0 && remove.Length > 0 && Most(seats + uncounted + uncountedOff) > left / 3 && goes.Count > 0;
                                        foreach (var late in new[] { null, everybody, goes, goes.Skip(1).ToList() })
                                        {
                                            var rule = Rule(late);
                                            var (now, gone) = rule(there, ahead);
                                            var waits1 = wait && late != null && goes.Concat(Enumerable.Range(0, leavers).Select(i => Numbered('a', i))).All(late.Contains);
                                            Assert.True(waits1 ? now.Length + gone.Length == 0 : now.SequenceEqual(add) && gone.SequenceEqual(remove), at + (waits1 ? "; does not wait" : "; waits"));
                                            if (waits1) waits++;
                                            for (var turn = 0; turn < 4; turn++)
                                            {
                                                var state = Enumerable.Range(0, here + away).ToDictionary(i => i, i => add.Contains(Numbered('b', i)) ? (i < here ? 2 : 1) : draw.Next(i < here ? 3 : 2));
                                                var part = rule(there.Where(i => state[i] == 2), Enumerable.Range(0, here + away).Where(i => state[i] == 1));
                                                Assert.True(now.SequenceEqual(part.Add) && gone.SequenceEqual(part.Remove), $"{at}; to another +{part.Add.Length} -{part.Remove.Length}");
                                            }
                                        }
                                        if (wait) held++;
                                    }
            Assert.True(stays > 100 && waits > 100 && room > 100 && held > 100, $"{stays} {waits} {room} {held}");
        }

        /// <summary>
        /// Ten change points of a small network, every way a group can play them: which seat enters and which leaves, which of its new seats sign,
        /// whom the draw takes. It has less than a third of the seats at every one. With at most <paramref name="silent"/> of the others' new
        /// seats not answering at a time, and besides them up to <paramref name="away"/> that signed ahead of time, it never has enough of the list to
        /// block it once those are back.
        /// </summary>
        [Theory]
        [InlineData(0, 0, 2, 1)]
        [InlineData(1, 0, 1, 1)]
        [InlineData(0, 9, 1, 1)]
        public void NoGroupUnderAThird_GetsTheBlock_WhateverItDoes(int silent, int away, int theyLeave, int othersLeave)
        {
            var known = new Dictionary<(int, int, int, int, int, int), (int Add, int Remove)>();
            (int Add, int Remove) Goes(int floor, int listed, int leavers, int here, int ahead, int missing)
            {
                if (known.TryGetValue((floor, listed, leavers, here, ahead, missing), out var g)) return g;
                var (add, remove) = RuleFor(floor, listed, leavers, here + ahead, missing, "seed|0")(Enumerable.Range(0, here), Enumerable.Range(here, ahead));
                return known[(floor, listed, leavers, here, ahead, missing)] = (add.Length, remove.Length);
            }
            for (var n = 4; n <= (away > 0 ? 7 : 8); n++)
                for (var b = 0; 3 * b < n; b++)
                {
                    // The others' and the group's: on the list, on it but no longer seats, new seats; the reference; a change on its way; who may still leave.
                    var days = new HashSet<(int H, int G, int OffH, int OffG, int NewH, int NewG, int Reference, (int H, int G, int OffH, int OffG, int Days) Due, int LeaveH, int LeaveG)>
                        { (n - b, b, 0, 0, 0, 0, n, default, othersLeave, theyLeave) };
                    for (var day = 0; day < 10; day++)
                    {
                        var next = new HashSet<(int, int, int, int, int, int, int, (int, int, int, int, int), int, int)>();
                        foreach (var s in days)
                            foreach (var (enterH, enterG) in new[] { (0, 0), (1, 0), (0, 1) })
                                foreach (var (leaveH, leaveG) in new[] { (0, 0), (1, 0), (0, 1) })
                                {
                                    var (h, g, offH, offG, newH, newG, reference, due, mayH, mayG) = s;
                                    if (leaveH > Math.Min(h, mayH) || leaveG > Math.Min(g, mayG)) continue;
                                    (h, g, offH, offG, newH, newG, mayH, mayG) = (h - leaveH, g - leaveG, offH + leaveH, offG + leaveG, newH + enterH, newG + enterG, mayH - leaveH, mayG - leaveG);
                                    var seats = h + g + newH + newG;
                                    if (3 * (g + newG) >= seats) continue;
                                    reference = Math.Max(seats, reference - 1 + enterH + enterG);
                                    if (due.Days == 1)
                                    {
                                        (h, g, newH, newG, offH, offG) = (h + due.H, g + due.G, newH - due.H, newG - due.G, offH - due.OffH, offG - due.OffG);
                                        due = default;
                                    }
                                    var listed = h + g + offH + offG;
                                    Assert.True(listed - g - offG >= V6Contract.Need(listed), $"{n} seats, day {day}: list {listed}, the group's {g}+{offG}, seats {seats}, the group's {g + newG}");
                                    if (due.Days > 1) { next.Add((h, g, offH, offG, newH, newG, reference, due with { Days = due.Days - 1 }, mayH, mayG)); continue; }
                                    var floor = Math.Max(3, (2 * reference + 2) / 3);
                                    for (var down = 0; down <= Math.Min(silent, newH); down++)
                                        for (var gone = 0; gone <= Math.Min(away, newH - down); gone++)
                                            for (var sign = 0; sign <= newG; sign++)
                                                for (var early = 0; early <= (away > 0 ? newG - sign : 0); early++)
                                                {
                                                    var there = newH - down - gone + sign;
                                                    var (add, remove) = Goes(floor, listed, offH + offG, there, gone + early, down + newG - sign - early);
                                                    var (first, then) = (Math.Min(add, there), Math.Max(0, add - there));
                                                    for (var on = Math.Max(0, first - (there - sign)); on <= Math.Min(first, sign); on++)
                                                        for (var with = Math.Max(0, then - gone); with <= Math.Min(then, early); with++)
                                                            for (var off = Math.Max(0, remove - offH); off <= Math.Min(remove, offG); off++)
                                                                next.Add((h, g, offH, offG, newH, newG, reference, add + remove == 0 ? default : (add - on - with, on + with, remove - off, off, 2), mayH, mayG));
                                                }
                                }
                        days = next;
                    }
                }
        }

        /// <summary>
        /// 100 seats, 33 of them one group's. Two others are silent for three days and suspended at one change point. No change
        /// takes them off, neither both nor one, whoever asks; so when they are back, before or after the time such a change
        /// would have run, the list is the 100 it was and the others need nobody of the group.
        /// </summary>
        [Theory]
        [InlineData(1, true)]
        [InlineData(8, true)]
        [InlineData(1, false)]                                         // below SeatReturnsUnpacedHeight they come back into P one at a time
        public async Task SeatsSuspendedAndBack_NeverLeaveTheList(int days, bool returnsUnpaced)
        {
            if (!returnsUnpaced) Set("SeatReturnsUnpacedHeight", long.MaxValue);
            var (honest, group) = (New(67), New(33));
            await Start(_all.ToList());
            var away = honest.Take(2).ToList();
            var there = _all.Except(away).ToList();
            for (var i = 0; i < 3; i++) await NextChangePoint(there);
            Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));
            foreach (var names in new[] { Bases(away).ToArray(), new[] { away[0].Base } })
            {
                Globals.ValidatorAddress = honest[5].Vfx;
                var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(BaseValidatorSyncService.SignedRequest(
                    "CHANGE", Array.Empty<string>(), names, ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString()));
                Assert.Null(signature);
                Assert.StartsWith("Not the change this node computes", reason);
            }
            // What both taken off would leave: 98, of which the others are one signature short.
            var both = new V6Contract { Validators = _contract.Validators.ToList(), Remove = Bases(away).ToList() };
            both.Execute();
            Assert.Equal((98, 66, 65), (both.Validators.Count, V6Contract.Need(98), both.Validators.Except(Bases(group)).Count()));

            for (var i = 0; i < days; i++) await OneDay(_all, group, away, _ => true);
            await NextChangePoint(_all);
            while (P().Count < 100) await NextChangePoint(_all);
            Down(group);
            await Loops(honest, hours: 1);
            Assert.Empty(_contract.Calls);
            Assert.Equal(100, _contract.Validators.Count);
            Assert.True(Independent(group));
        }

        /// <summary>
        /// Two seats suspended together and back a day later are silent again four weeks on, for four days. The days they served in
        /// between are no part of their exit time: they are suspended as they were the first time, still a seat each, and the list is
        /// all the seats throughout. Below the height they are out at once, and the list goes on without them.
        /// </summary>
        [Theory]
        [InlineData(67, 33, 0)]
        [InlineData(7, 3, 0)]
        [InlineData(7, 3, 20)]                                         // the height comes while their exit clocks run
        [InlineData(7, 3, -1)]                                         // it does not come
        public async Task SeatsSilentAgainWeeksLater_NeverLeaveTheList_FromTheHeight(int others, int inGroup, int fromDay)
        {
            var rule = fromDay >= 0;
            Set("ExitClockTimeAwayHeight", rule ? Seats + fromDay * Day : long.MaxValue);
            var (honest, group) = (New(others), New(inGroup));
            await Start(_all.ToList());
            var away = honest.Take(2).ToList();
            var there = _all.Except(away).ToList();
            for (var i = 0; i < 3; i++) await NextChangePoint(there);
            Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));
            for (var i = 0; i < 24; i++) await NextChangePoint(_all);
            Assert.All(away, v => Assert.Equal(SeatState.Seat, Row(v).State));

            var days = new List<string>();
            for (var i = 0; i < 12; i++)
            {
                await OneDay(_all, group, i < 4 ? away : Array.Empty<V>(), OnlyWhatServes(group));
                days.Add($"{Row(away[0]).State}, list {_contract.Validators.Count}, pending -{_contract.Remove.Count}");
                if (rule) Assert.True(_contract.Validators.Count == _all.Count && _contract.Remove.Count == 0, string.Join("; ", days));
            }
            Assert.All(away, v => Assert.Equal(SeatState.Seat, Row(v).State));
            Assert.Equal(_all.Count, P().Count);
            Assert.Equal(rule, Independent(group));
        }

        /// <summary>
        /// Two seats were suspended twice for a day, four weeks apart, before the height comes. What their exit clocks ran through
        /// until then is not held against them: silent for four days once more, they are still seats and the list keeps them.
        /// </summary>
        [Fact]
        public async Task SeatsAwayBeforeTheHeight_NeverLeaveTheListFromIt()
        {
            var (honest, group) = (New(7), New(3));
            Set("ExitClockTimeAwayHeight", Seats + 31 * Day);
            Set("SeatSuspendedExitBlocks", 29 * Day);
            await Start(_all.ToList());
            var away = honest.Take(2).ToList();
            var there = _all.Except(away).ToList();
            async Task Days(int until, List<V> live) { while (ValidatorSeats.ChangePointAtOrBelow(Tip) < Seats + until * Day) await NextChangePoint(live); }
            await Days(3, there);
            await Days(26, _all);
            await Days(29, there);
            Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));
            await Days(47, _all);
            Assert.All(away, v => Assert.Equal((SeatState.Seat, (long?)(Seats + 3 * Day)), (Row(v).State, Row(v).ExitClockFromHeight)));
            for (var i = 0; i < 10; i++)
            {
                await OneDay(_all, group, i < 4 ? away : Array.Empty<V>(), OnlyWhatServes(group));
                if (i is 2 or 3) Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));
                Assert.Equal((_all.Count, 0), (_contract.Validators.Count, _contract.Remove.Count));
            }
            Assert.Equal(_all.Count, P().Count);
            Assert.True(Independent(group));
        }

        /// <summary>
        /// Validators of which three are a group's. One of its three is away for a day and back, and away again so that its exit clock runs out while it is on the
        /// list: it still has its seat, but the number of seats does not count it. Then a new seat of the group enters and signs, or others leave.
        /// Everybody else always answers. The group has under a third of the seats every day, and never the block; and the list ends with
        /// the seats that count.
        /// </summary>
        [Theory]
        [InlineData(7, 1, 0)]
        [InlineData(7, 0, 2)]
        [InlineData(8, 1, 1)]
        public async Task AListedSeatPastItsExitClock_GivesItsGroupNoBlock(int others, int enter, int leave)
        {
            var (honest, group, late) = (New(others), New(3), New(enter));
            await Start(honest.Concat(group).ToList(), late);
            var theirs = group.Concat(late).ToList();
            var (stay, log) = (honest.Skip(leave).ToList(), new List<string>());
            for (var day = 0; day < 41; day++)
            {
                if (day == 33 && leave > 0) await Apply(Tip + 10, honest.Take(leave).Select(v => Tx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT)));
                await NextChangePoint((day < 33 ? honest : stay).Concat(group.Skip(day < 4 || day > 14 ? 1 : 0)).Concat(day >= 34 ? late : new List<V>()));
                if (day < 33) continue;
                if (_contract.Eta != 0 && TimeUtil.GetTime() >= _contract.Eta) await _contract.Send("executeValidatorChange", Array.Empty<object>());
                Down(group.Take(1));
                await Loops(honest.Where(v => _contract.Validators.Contains(v.Base)).ToList(), hours: 1);
                var at = ValidatorSeats.ChangePointAtOrBelow(Tip);
                bool Counts(ValidatorSeatRow? r) => r != null && ValidatorSeats.CountsInReference(r, at);
                var (seats, counted) = (ValidatorSeats.AllRows().Count(Counts), theirs.Count(v => Counts(ValidatorSeats.Row(v.Vfx))));
                Assert.True(3 * counted < seats, $"{counted} of {seats}");
                log.Add($"day {day}: {seats} seats ({counted}), list {_contract.Validators.Count} ({_contract.Validators.Intersect(Bases(theirs)).Count()}), pending +{_contract.Add.Count} -{_contract.Remove.Count}");
                Assert.True(Independent(theirs), string.Join("\n", log));
                if (day == 34) Assert.False(Counts(Row(group[0])), "it is not past its exit clock");
                _contract.Pass(TimeSpan.FromHours(22));
            }
            Assert.Equal((SeatState.Suspended, false), (Row(group[0]).State, _contract.Validators.Contains(group[0].Base)));
            Assert.Equal(P().OrderBy(a => a, StringComparer.Ordinal), _all.Where(v => _contract.Validators.Contains(v.Base)).Select(v => v.Vfx).OrderBy(a => a, StringComparer.Ordinal));
        }

        /// <summary>
        /// Two of the others' seats past their exit clocks are away for four days when a new seat of the others is due. One makes room for it, and one
        /// stays: the list is as long as it was. The group signs only what serves it. Once the two are back all are on the list, without the group.
        /// </summary>
        [Theory]
        [InlineData(7, 3)]
        [InlineData(15, 7)]
        public async Task SeatsPastTheirExitClocks_ThatMakeRoom_AreBackOnTheListWithoutTheGroup(int others, int inGroup)
        {
            var (honest, group, late) = (New(others), New(inGroup), New(1));
            await Start(honest.Concat(group).ToList(), late);
            var (first, away) = (honest.Concat(group).ToList(), honest.Take(2).ToList());
            for (var i = 0; i < 3; i++) await NextChangePoint(first.Except(away));
            for (var i = 0; i < 24; i++) await NextChangePoint(first);
            var (lists, madeRoom) = (new List<string>(), false);
            for (var i = 0; i < 16; i++)
            {
                await OneDay(i < 4 ? first : _all, group, i < 6 ? away : Array.Empty<V>(), OnlyWhatServes(group));
                lists.Add($"day {i}: {_contract.Validators.Count} on, {_contract.Validators.Intersect(Bases(away)).Count()} of the two, new {_contract.Validators.Contains(late[0].Base)}, {string.Join("/", away.Select(v => Row(v).State))}");
                Assert.True(Independent(group), string.Join("\n", lists));
                Assert.True(_contract.Validators.Count >= first.Count, string.Join("\n", lists));
                madeRoom |= _contract.Validators.Contains(late[0].Base) && _contract.Validators.Intersect(Bases(away)).Count() == 1;
            }
            Assert.True(madeRoom && _contract.Validators.Count == _all.Count, string.Join("\n", lists) + "\n" + string.Join(", ", _contract.Calls));
        }

        /// <summary>
        /// Eleven validators, three of them a group's, all three past their exit clocks and away. One of the others leaves; its node runs until it is off
        /// the list. All of the group back could block the shorter list, so the change waits for them, but for seven days, not for as long as they are
        /// away: the validator that left is off the list then. At no time does the list need the group.
        /// </summary>
        [Fact]
        public async Task SeatsPastTheirExitClocks_HoldAChangeForSevenDays_AndNoLonger()
        {
            var (honest, group) = (New(8), New(3));
            await Start(honest.Concat(group).ToList());
            var (left, log, offOn) = (honest[0], new List<string>(), 0);
            for (var day = 0; day < 48 && offOn == 0; day++)
            {
                if (day == 33) await Apply(Tip + 10, new[] { Tx(left, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NextChangePoint(honest.Skip(day >= 33 ? 1 : 0).Concat(day is >= 4 and <= 26 ? group : new List<V>()));
                if (day < 33) continue;
                if (_contract.Eta != 0 && TimeUtil.GetTime() >= _contract.Eta) await _contract.Send("executeValidatorChange", Array.Empty<object>());
                Down(group);
                await Loops(honest.Where(v => _contract.Validators.Contains(v.Base)).ToList(), hours: 1);
                log.Add($"day {day}: {Row(left).State}, list {_contract.Validators.Count}, pending -{_contract.Remove.Count}");
                Assert.True(Independent(group), string.Join("\n", log));
                Assert.True(day >= 40 || _contract.Remove.Count == 0, string.Join("\n", log));
                if (!_contract.Validators.Contains(left.Base)) offOn = day;
                _contract.Pass(TimeSpan.FromHours(22));
            }
            Assert.True(offOn is >= 42 and <= 44, string.Join("\n", log));
            Assert.InRange(_contract.Validators.Intersect(Bases(group)).Count(), 0, 1);
        }

        /// <summary>
        /// Thirteen validators, four of them a group's, three of those past their exit clocks and away; two new seats of the group never sign. One of
        /// the others leaves, and six days later the group's fourth, which goes before it in the order of their addresses. The wait does not start anew
        /// for that: the change goes when the first has been due for seven days. That one's node stops ten days after it left, and the
        /// list needs neither it nor the group.
        /// </summary>
        [Fact]
        public async Task OneThatLeavesLater_DoesNotHoldTheChangeAnew()
        {
            var (honest, group, silent) = (New(9), New(4), New(2));
            await Start(honest.Concat(group).ToList(), silent);
            var (first, second) = (honest.MaxBy(v => v.Base, StringComparer.Ordinal)!, group.MinBy(v => v.Base, StringComparer.Ordinal)!);
            var (stay, away, theirs) = (honest.Where(v => v != first).ToList(), group.Where(v => v != second).ToList(), group.Concat(silent).ToList());
            Assert.True(string.CompareOrdinal(second.Base, first.Base) < 0);
            var (log, went) = (new List<string>(), 0);
            for (var day = 0; day < 50; day++)
            {
                if (day == 33) await Apply(Tip + 10, new[] { Tx(first, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                if (day == 39) await Apply(Tip + 10, new[] { Tx(second, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
                await NextChangePoint(stay.Concat(day < 33 ? new[] { first } : Array.Empty<V>()).Concat(day < 39 ? new[] { second } : Array.Empty<V>())
                    .Concat(day is >= 4 and <= 26 ? away : new List<V>()).Concat(day >= 27 ? silent : new List<V>()));
                if (day < 33) continue;
                if (_contract.Eta != 0 && TimeUtil.GetTime() >= _contract.Eta) await _contract.Send("executeValidatorChange", Array.Empty<object>());
                var on = day <= 43 ? honest : stay;
                Down(theirs.Concat(honest.Except(on)));
                await Loops(on.Where(v => _contract.Validators.Contains(v.Base)).ToList(), hours: 1);
                if (went == 0 && _contract.Remove.Count > 0) went = day;
                log.Add($"day {day}: list {_contract.Validators.Count}, pending -{_contract.Remove.Count}, first {Row(first).State}, second {Row(second).State}");
                Assert.True(Independent(day <= 43 ? theirs : theirs.Append(first)), string.Join("\n", log));
                _contract.Pass(TimeSpan.FromHours(22));
            }
            Assert.True(went is 40 or 41, string.Join("\n", log));
        }

        /// <summary>However many validators on the list are not in the number of seats, they make room for the new seat that goes, as many as one change has room for.</summary>
        [Fact]
        public async Task MoreSeatsPastTheirExitClocksThanAChangeHasRoomFor_MakeRoomAllTheSame()
        {
            var (honest, group, late) = (New(20), New(BaseSignerSetPolicy.MaxChangeV6 + 5), New(1));
            Set("SeatSuspendBlocks", 1000 * Day);
            await Start(honest.Concat(group).ToList(), late);
            await NextChangePoint(_all);
            for (var day = 0; day < 7; day++) await NextChangePoint(Array.Empty<V>());          // the new seat has been due for seven days
            var changePoint = ValidatorSeats.ChangePointAtOrBelow(Tip);
            foreach (var row in group.Select(Row))
            {
                (row.State, row.SuspendedAtHeight, row.ExitClockFromHeight, row.AwayClockFromHeight) =
                    (SeatState.Suspended, changePoint - Day, changePoint - Globals.SeatSuspendedExitBlocks, changePoint - 2 * Day);
                NotCounted(row, changePoint);
            }
            var (add, remove) = RuleNow().Goes(new[] { late[0].Base });
            Assert.Equal(new[] { late[0].Base }, add);
            Assert.Equal(BaseSignerSetPolicy.MaxChangeV6 - 1, remove.Length);
            Assert.Empty(remove.Except(Bases(group)));
        }

        /// <summary>
        /// Three seats suspended a second time, four weeks after the first, all with a sign of life before the next change point: they
        /// are back at it together, not queued as new seats that enter one at a time and are off the list until they do.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]                                            // below SeatReturnsUnpacedHeight they come back into P one at a time
        public async Task SeatsBackAtOnceFromASecondSuspension_NeverLeaveTheList(bool returnsUnpaced)
        {
            if (!returnsUnpaced) Set("SeatReturnsUnpacedHeight", long.MaxValue);
            var (honest, group) = (New(15), New(7));
            await Start(_all.ToList());
            var away = honest.Take(3).ToList();
            var there = _all.Except(away).ToList();
            for (var i = 0; i < 3; i++) await NextChangePoint(there);
            for (var i = 0; i < 24; i++) await NextChangePoint(_all);
            Assert.Equal(_all.Count, P().Count);

            for (var i = 0; i < 3; i++) await OneDay(_all, group, away, OnlyWhatServes(group));
            Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));
            for (var i = 0; i < 8; i++)
            {
                await OneDay(_all, group, Array.Empty<V>(), OnlyWhatServes(group));
                Assert.Equal((_all.Count, 0), (_contract.Validators.Count, _contract.Remove.Count));
            }
            Assert.Equal(_all.Count, P().Count);
            Assert.True(Independent(group));
        }

        /// <summary>
        /// Four seats past their exit clocks show life again and take turns to enter P. A removal by hand that names one of them is not
        /// signed from its sign of life on, also while it waits its turn. One whose bond exits meanwhile is let go.
        /// </summary>
        [Fact]
        public async Task SeatsThatWaitTheirTurn_AreKeptFromARemovalByHand()
        {
            var honest = New(15);
            await Start(honest);
            var away = honest.Take(4).ToList();
            var there = honest.Skip(4).ToList();
            for (var i = 0; i < 3; i++) await NextChangePoint(there);
            for (var i = 0; i < 24; i++) await NextChangePoint(honest);
            for (var i = 0; i < 4; i++) await NextChangePoint(there);
            Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));
            Assert.Empty(BaseSignerSetPolicy.KeptForRemovalV6At(Tip).Intersect(Bases(away)));
            await Apply(Tip + 5, Life(honest));
            Assert.Equal(4, BaseSignerSetPolicy.KeptForRemovalV6At(Tip).Intersect(Bases(away)).Count());
            for (var waiting = 3; waiting >= 0; waiting--)
            {
                await NextChangePoint(honest);
                Assert.Equal(waiting, away.Count(v => Row(v) is { State: SeatState.Queued, Returning: true }));
                Assert.Equal(4, BaseSignerSetPolicy.KeptForRemovalV6At(Tip).Intersect(Bases(away)).Count());
                if (waiting != 1) continue;
                var last = away.Single(v => Row(v).State == SeatState.Queued);
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                var bond = ValidatorBond.Row(Row(last).Address)!;
                bond.ExitHeight = Tip;
                bonds.Update(bond);
                Assert.Equal(Bases(away.Where(v => v != last)), BaseSignerSetPolicy.KeptForRemovalV6At(Tip).Intersect(Bases(away)).OrderBy(a => a, StringComparer.Ordinal));
                bond.ExitHeight = 0;
                bonds.Update(bond);
            }
        }

        /// <summary>
        /// Two thirds of the seats are away for a day and back, but enter P one a day (below SeatReturnsUnpacedHeight), so the last wait
        /// longer than an exit time. They are there all along: a wait is no time away, and the list keeps them.
        /// </summary>
        [Fact]
        public async Task SeatsThatWaitLongForTheirTurn_NeverLeaveTheList()
        {
            Set("SeatReturnsUnpacedHeight", long.MaxValue);
            var (honest, group) = (New(35), New(16));
            await Start(_all.ToList());
            var there = _all.Except(honest.Take(33)).ToList();
            for (var i = 0; i < 3; i++) await NextChangePoint(there);
            Assert.Equal(18, P().Count);
            for (var i = 0; i < 26; i++) await NextChangePoint(_all);
            for (var i = 0; i < 8; i++)
            {
                await OneDay(_all, group, Array.Empty<V>(), OnlyWhatServes(group));
                Assert.Equal((_all.Count, 0), (_contract.Validators.Count, _contract.Remove.Count));
            }
            Assert.Equal(_all.Count, P().Count);
            Assert.True(Independent(group));
        }

        /// <summary>
        /// Other things happen to the list while seats of the others are away: one is away and a new seat is due; the group is
        /// exactly a third until a new seat enters; at one change point a new seat enters and another leaves, or one of the
        /// group's own enters, and the new one does not answer at first; one of the group's seats leaves and another of its own
        /// enters; two of its seats leave; one is ejected by evidence; the list is far behind the seats. The group signs only
        /// what serves it. No seat that is away leaves the list, and once everybody is back the others bring it to all the
        /// seats without the group: but for two of the others' where five of the group's never sign, which would not make the list
        /// harder to block.
        /// </summary>
        [Theory]
        [InlineData("a new seat is due", 66, 33)]
        [InlineData("a new seat is due", 9, 4)]
        [InlineData("one new seat enters and one leaves", 67, 33)]
        [InlineData("one new seat enters and one leaves", 7, 3)]
        [InlineData("a new seat of each enters", 8, 3)]
        [InlineData("the group swaps a seat", 67, 33)]
        [InlineData("the group swaps a seat", 9, 4)]
        [InlineData("two of the group leave", 9, 4)]
        [InlineData("one of the group is ejected", 67, 33)]
        [InlineData("one of the group is ejected", 9, 4)]
        [InlineData("the list is far behind", 33, 16)]
        public async Task WhateverElseTheSeatsDo_SeatsAwayLeaveNoGroupTheList(string what, int others, int inGroup)
        {
            var certified = BaseSignerSetPolicy.HasValidV2Certificate;
            try
            {
                var (honest, group) = (New(others), New(inGroup));
                var seats = honest.Concat(group).ToList();
                var late = New(what.StartsWith("a new seat of each") ? 2 : what.Contains("new seat") || what.Contains("swaps") ? 1 : 0);
                var theirs = group.Concat(what.Contains("swaps") ? late : late.Skip(1)).ToList();
                var ours = seats.Concat(late).Except(theirs).ToList();
                await Start(seats, late);
                if (what == "the list is far behind")
                {
                    _contract.Validators = Bases(honest.Take(24).Concat(group.Take(11))).ToList();
                    ForgetReads();
                }
                var away = honest.Take(what.Contains("new seat") ? 1 : 2).ToList();
                var signs = OnlyWhatServes(theirs);
                var listed = Bases(away).Where(_contract.Validators.Contains).ToList();
                async Task Days(int days, List<V> all, params V[] down)
                {
                    for (var i = 0; i < days; i++)
                    {
                        await OneDay(all, theirs, away.Concat(down).ToList(), signs);
                        Assert.All(listed, b => Assert.Contains(b, _contract.Validators));
                    }
                }
                await Days(5, seats);
                Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));

                var gone = new List<V>();
                if (what == "one new seat enters and one leaves") gone.Add(honest[^1]);
                else if (what.Contains("swaps")) gone.Add(group[0]);
                else if (what == "two of the group leave") gone.AddRange(group.Take(2));
                if (gone.Count > 0) await Apply(Tip + 10, gone.Select(v => Tx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT)));
                if (what == "one of the group is ejected")
                {
                    Set("SlashBurnHeight", 200L);
                    BaseSignerSetPolicy.HasValidV2Certificate = _ => true;
                    await Apply(Tip + 5);
                    var bond = ValidatorBond.Row(group[0].Vfx)!;
                    bond.SlashedAtHeight = Tip;
                    DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(bond);
                    gone.Add(group[0]);
                }
                var all = seats.Except(gone).Concat(late).ToList();
                if (late.Count > 0 && !what.Contains("swaps"))
                {
                    // It enters P, and its node answers nobody for a day.
                    await NextChangePoint(all.Except(away));
                    Down(away.Append(late[0]));
                    await Loops(ours.Except(away).Where(v => all.Contains(v) && _contract.Validators.Contains(v.Base)), hours: 1);
                }
                await Days(4, all);
                await NextChangePoint(all);
                while (P().Count != all.Count) await NextChangePoint(all);     // seats leave one a change point
                Down(theirs);
                // The group answers nobody any more: a seat of its own is on the list only if it signed for it before that.
                await Settle(ours.Except(gone).ToList(), theirs, all, all.Where(v => ours.Contains(v) || _contract.Validators.Contains(v.Base) || _contract.Add.Contains(v.Base)), wait: what == "the list is far behind" ? 2 : 0);
            }
            finally { BaseSignerSetPolicy.HasValidV2Certificate = certified; BaseSignerSetPolicy.ForgetEjections(); BaseValidatorSyncService.ForgetEjectedAttempts(); }
        }

        /// <summary>
        /// Seats of the others come and go as chance has it for four weeks, new seats of both enter, and the group signs what
        /// serves it, and of the rest now and then a change. No seat that was on the list is ever off it, and with everybody
        /// back the others bring it to all the seats without the group.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task HoweverSeatsComeAndGo_TheListStaysTheOthers(int run)
        {
            var chance = new Random(run);
            var (honest, group, late) = (New(7), New(3), New(3));                // of 13 the group has four, its own new seat the last to enter
            await Start(honest.Concat(group).ToList(), late);
            var all = _all.ToList();
            var (ours, theirs) = (honest.Concat(late.Take(2)).ToList(), group.Concat(late.Skip(2)).ToList());
            var (away, listed, suspended) = (new HashSet<V>(), new HashSet<string>(_contract.Validators), 0);
            for (var day = 0; day < 28; day++)                                      // short of the exit time of a seat suspended on the first day
            {
                foreach (var v in ours.Where(v => listed.Contains(v.Base)))
                    if (away.Contains(v) ? chance.Next(6) == 0 : away.Count < 4 && chance.Next(8) == 0)
                        if (!away.Remove(v)) away.Add(v);
                await OneDay(late.Take(2).All(v => P().Contains(v.Vfx)) ? all : all.Except(theirs.Skip(3)).ToList(), theirs, away, c => OnlyWhatServes(theirs)(c) || chance.Next(2) == 0);
                listed.UnionWith(_contract.Validators);
                Assert.Empty(listed.Except(_contract.Validators));
                suspended = Math.Max(suspended, ours.Count(v => Row(v).State == SeatState.Suspended));
            }
            Assert.True(suspended >= 2);
            Down(theirs);
            await NextChangePoint(all);
            await Settle(ours, theirs, all, all.Where(v => ours.Contains(v) || _contract.Validators.Contains(v.Base) || _contract.Add.Contains(v.Base)));
        }

        /// <summary>
        /// Seats that stay away leave the list once they count as left, all with the next change. Meanwhile a new seat is put on
        /// the list, and a seat that leaves of its own accord is taken off, as ever.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public async Task SeatsThatStayAway_AreTakenOff_OnceTheyCountAsLeft(int count)
        {
            var (seats, late) = (New(10), New(1));
            await Start(seats, late);
            var (gone, leaves) = (seats.Take(count).ToList(), seats[9]);
            var there = seats.Skip(count).ToList();
            int Listed() => gone.Count(v => _contract.Validators.Contains(v.Base));
            async Task<int> Until(Func<bool> done, List<V> live)
            {
                for (var day = 0; day < 40; day++)
                {
                    if (done()) return day;
                    await OneDay(live, new List<V>(), Array.Empty<V>(), _ => true);
                    if (gone.Any(v => Row(v).State != SeatState.Out)) Assert.Equal(count, Listed());
                }
                throw new InvalidOperationException($"not within 40 days: {string.Join(", ", _contract.Calls)}");
            }
            for (var i = 0; i < 3; i++) await NextChangePoint(there);
            Assert.All(gone, v => Assert.Equal(SeatState.Suspended, Row(v).State));

            there.AddRange(late);
            Assert.InRange(await Until(() => _contract.Validators.Contains(late[0].Base), there), 0, 5);
            await Apply(Tip + 10, new[] { Tx(leaves, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            there.Remove(leaves);
            Assert.InRange(await Until(() => !_contract.Validators.Contains(leaves.Base), there), 0, 5);

            Assert.InRange(await Until(() => gone.All(v => Row(v).State == SeatState.Out), there), 15, 28);
            Assert.InRange(await Until(() => Listed() == 0, there), 0, 4);
            Assert.True(Bases(there).ToHashSet().SetEquals(_contract.Validators));
        }

        /// <summary>
        /// A silent seat's key is found for as long as the seat counts, whose suspension and exit both wait for a change point:
        /// last heard just after one, with an exit time that is not a whole number of them.
        /// </summary>
        [Fact]
        public async Task ASilentSeat_IsKept_ToTheLastBlockItCounts()
        {
            Set("SeatSuspendedExitBlocks", 28 * Day + Day / 3);
            var seats = New(5);
            await Start(seats);
            await NextChangePoint(seats.Skip(1), settled: false);
            await Apply(Tip + 10, Life(seats.Take(1)));
            var heard = Tip;
            while (Row(seats[0]).State != SeatState.Out)
            {
                await Apply(ValidatorSeats.ChangePointAtOrBelow(Tip) + Day - 1, Life(seats.Skip(1)));
                Assert.True(Due().Empty, $"{Tip - heard} blocks after it was last heard, {Row(seats[0]).State}");
                await Apply(Tip + 1);
            }
            Assert.InRange(Tip - heard, Globals.SeatSuspendedExitBlocks + Globals.SeatSignOfLifeBlocks + Day, Globals.SeatSuspendedExitBlocks + Globals.SeatSignOfLifeBlocks + 2 * Day);
            Assert.Equal(new[] { seats[0].Base }, Due().Remove);
        }

        /// <summary>
        /// So many seats go for good, some later than others, that those left on the list and a small group that refuses
        /// everything are too many for two thirds of it. It is not stuck: the operators of more than half of the list take the
        /// silent seats off by hand, no node vetoes that, the group is too small to, and the others have the list again.
        /// </summary>
        [Fact]
        public async Task ManySeatsGoneForGood_AMajorityTakesThemOffByHand()
        {
            var (honest, group) = (New(28), New(2));
            await Start(_all.ToList());
            var dark = honest.Take(8).ToList();
            for (var i = 0; i < 6; i++) await OneDay(_all, group, dark, _ => false);
            dark.AddRange(honest.Skip(8).Take(2));
            for (var i = 0; i < 6; i++) await OneDay(_all, group, dark, _ => false);
            var there = honest.Except(dark).ToList();
            Assert.Equal((30, 20, 18), (_contract.Validators.Count, V6Contract.Need(30), there.Count(v => _contract.Validators.Contains(v.Base))));

            var names = Bases(dark).Where(_contract.Validators.Contains).ToArray();
            var signed = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var v in there.Take(16))
            {
                Globals.ValidatorAddress = v.Vfx;
                var given = await BaseAdminSigningService.SignAsync(new BaseAdminSigningService.Request { Action = BaseAdminSigningService.ProposeRemoval, Validators = names, VfxBlockHeight = Tip });
                Assert.True(given.Success, given.Error);
                signed[v.Base] = Convert.FromHexString(given.Signature![2..]);
            }
            await _contract.Send("proposeRemoval", new object[] { names.ToList(), new BigInteger(Tip), signed.Values.ToList() });
            Assert.True(V6Contract.Veto(30) > group.Count);
            await Loops(there, hours: 2);
            Assert.NotNull(_contract.Removal);
            _contract.Pass(TimeSpan.FromHours(48));
            await _contract.Send("executeRemoval", Array.Empty<object>());
            Assert.Equal(20, _contract.Validators.Count);
            Assert.True(Independent(group));
        }

        /// <summary>
        /// The same with nobody acting by hand. So many are gone for good that those left, or those left without a few that refuse
        /// everything, are fewer than two thirds of the list. While the silent seats count nothing of the list changes. Once they do not, a majority
        /// takes them off by itself, no node vetoes that, and the list does what needs two thirds again: the seats that came meanwhile go on.
        /// </summary>
        [Theory]
        [InlineData(30, 10, 2, 0)]
        [InlineData(12, 5, 0, 0)]
        [InlineData(12, 5, 0, 5)]
        [InlineData(20, 9, 0, 0)]
        public async Task ManySeatsGoneForGood_AreTakenOffByAMajority_WithNobodyActingByHand(int listed, int gone, int refusing, int come)
        {
            Set("SeatSuspendedExitBlocks", 6 * Day);
            var (seats, late) = (New(listed), New(come));
            await Start(seats, late);
            var (dark, group) = (seats.Take(gone).ToList(), seats.TakeLast(refusing).ToList());
            var live = _all.Except(dark).ToList();
            await SilentFrom(dark, live);
            var there = live.Except(group).Except(late).ToList();
            Assert.InRange(there.Count, listed / 2 + 1, V6Contract.Need(listed) - 1);
            Down(dark.Concat(group));
            Assert.All(dark, v => Assert.Equal(SeatState.Suspended, Row(v).State));
            await Loops(there, hours: 0.8);
            Assert.Empty(_contract.Calls);

            while (Row(dark[0]).State != SeatState.Out) await NextChangePoint(live);
            Assert.All(dark, v => Assert.Equal(SeatState.Out, Row(v).State));
            Assert.All(late, v => Assert.Equal(SeatState.Seat, Row(v).State));
            var wanted = Bases(live).ToHashSet();
            var answered = new List<(string By, string Ip)>();
            _network.Answered = (by, ip, body) => { if (_contract.Calls.Count == 0 && body.Contains($"\"{BaseValidatorSyncService.Gone}\"")) lock (answered) answered.Add((by, ip)); };
            for (var day = 0; day < 14 && !wanted.SetEquals(_contract.Validators); day++)
            {
                for (var calls = -1; calls != _contract.Calls.Count;) { calls = _contract.Calls.Count; await Loops(live.Except(group).Where(v => _contract.Validators.Contains(v.Base)).ToList(), hours: 1.5); }
                Assert.Empty(_contract.Validators.Concat(_contract.Add).Except(wanted).Except(Bases(dark)));
                _contract.Pass(TimeSpan.FromHours(21));
                await NextChangePoint(live);
            }
            Assert.True(wanted.SetEquals(_contract.Validators), $"the list is {_contract.Validators.Count}, not the {wanted.Count}: {string.Join(", ", _contract.Calls)}");
            Assert.Equal(new[] { "proposeRemoval", "executeRemoval" }, _contract.Calls.Take(2));
            // Its sender had an answer from every other validator that runs, not only from a majority: who signed it does not veto it.
            Assert.Equal(there.Count - 1, answered.Where(a => a.By == answered[^1].By).Select(a => a.Ip).Distinct().Count());
            Assert.DoesNotContain(_contract.Calls, c => c.StartsWith("cancelled"));
            Assert.True(Independent(group));
        }

        /// <summary>
        /// Two of twelve validators are gone for good, and a group of three fell silent with them. Then one of the group comes back in each contract's delay,
        /// by turns, and signs nothing on Base. The removal that names it is carried out all the same: every validator that runs signed it, so nobody cancels
        /// it. The one that came back is a new seat, and goes on the list again as one when it signs.
        /// </summary>
        [Fact]
        public async Task SeatsThatComeBackByTurns_KeepNobodyOnTheList_WhoIsGoneForGood()
        {
            Set("SeatSuspendedExitBlocks", 6 * Day);
            var seats = New(12);
            await Start(seats);
            var (dark, group, honest) = (seats.Take(2).ToList(), seats.Skip(2).Take(3).ToList(), seats.Skip(5).ToList());
            var silent = dark.Concat(group).ToList();
            await SilentFrom(silent, honest);
            Down(silent);
            while (silent.Any(v => Row(v).State != SeatState.Out)) await NextChangePoint(honest);
            var (back, proposals) = (new List<V>(), 0);
            for (var day = 0; day < 6 || day < 14 && _contract.Eta != 0; day++)
            {
                for (var calls = -1; calls != _contract.Calls.Count;) { calls = _contract.Calls.Count; await Loops(honest, hours: 0.9); }
                _contract.Pass(TimeSpan.FromHours(22));
                var proposed = _contract.Calls.Count(c => c == "proposeRemoval");
                if (day < 5 && proposed > proposals) back.AddRange(group.Where(v => _contract.Removal?.Validators.Contains(v.Base) == true && Row(v).State == SeatState.Out).Take(1));
                proposals = proposed;
                await NextChangePoint(honest.Concat(back));
                Assert.All(back, v => Assert.Equal(SeatState.Seat, Row(v).State));
                if (day == 5) Down(silent.Except(back));                                               // until then it runs on VFX and signs nothing on Base
            }
            Assert.DoesNotContain(_contract.Calls, c => c.StartsWith("cancelled") || c.StartsWith("reverted"));
            Assert.True(Independent(silent), string.Join(", ", _contract.Calls));
            Assert.NotEmpty(back);
            Assert.True(Bases(honest.Concat(back)).ToHashSet().SetEquals(_contract.Validators), $"{_contract.Validators.Count}: {string.Join(", ", _contract.Calls)}");
        }

        /// <summary>
        /// Four of thirteen refuse everything, and two of the others lost their seat. Both are back before the removal the other seven proposed is carried
        /// out: the list has nine again that sign, as many as it needs. Without the two the four could refuse to put them on it again, so the seven
        /// veto what they signed, and the changes that two thirds sign keep the list whole.
        /// </summary>
        [Fact]
        public async Task ARemovalWhoseValidatorsAreBack_IsVetoed_WhereAGroupCouldKeepThemOff()
        {
            Set("SeatSuspendedExitBlocks", 6 * Day);
            var seats = New(13);
            await Start(seats);
            var (dark, group) = (seats.Take(2).ToList(), seats.TakeLast(4).ToList());
            var (live, honest) = (seats.Skip(2).ToList(), seats.Skip(2).SkipLast(4).ToList());
            await SilentFrom(dark, live);
            Down(dark.Concat(group));
            while (dark.Any(v => Row(v).State != SeatState.Out)) await NextChangePoint(live);
            await Loops(honest, hours: 0.9);
            Assert.Equal(new[] { "proposeRemoval" }, _contract.Calls);
            Assert.Equal(Bases(dark), _contract.Removal!.Value.Validators);
            Down(group);
            for (var day = 0; day < 6 || day < 12 && _contract.Eta != 0; day++)
            {
                _contract.Pass(TimeSpan.FromHours(21));
                await NextChangePoint(seats);
                for (var calls = -1; calls != _contract.Calls.Count;) { calls = _contract.Calls.Count; await Loops(honest.Concat(dark), hours: 0.9); }
            }
            Assert.Contains("cancelled 4", _contract.Calls);
            Assert.DoesNotContain("executeRemoval", _contract.Calls);
            Assert.True(Bases(seats).ToHashSet().SetEquals(_contract.Validators), $"{_contract.Validators.Count}: {string.Join(", ", _contract.Calls)}");
            Assert.True(Independent(group));
        }

        /// <summary>
        /// The signatures for that removal stay good while the contract's admin nonce stands. Held back until one it names is there again, it is
        /// vetoed as any removal of a validator that counts; proposed right away, it is not.
        /// </summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(3, true)]
        public async Task TheAgreementToARemoval_IsNotForOneProposedLater(int hoursLater, bool vetoed)
        {
            Set("SeatSuspendedExitBlocks", 6 * Day);
            var seats = New(12);
            await Start(seats);
            var (dark, live) = (seats.Take(5).ToList(), seats.Skip(5).ToList());
            await SilentFrom(dark, live);
            while (Row(dark[0]).State != SeatState.Out) await NextChangePoint(live);
            Down(dark);
            for (var calls = _contract.Calls.Count; _contract.Calls.Count == calls;) await Loops(live, hours: 0.9);
            Assert.Equal(new[] { "proposeRemoval" }, _contract.Calls);
            var (named, eta) = _contract.Removal!.Value;
            Assert.Subset(Bases(dark).ToHashSet(), named.ToHashSet());
            _contract.Removal = (named, eta + hoursLater * 3600);
            var back = dark.First(v => named.Contains(v.Base));
            await NextChangePoint(live.Append(back));
            Assert.Equal(SeatState.Seat, Row(back).State);
            await Loops(live, hours: hoursLater + 2);
            Assert.Equal(vetoed ? 1 : 0, _contract.Calls.Count(c => c.StartsWith("cancelled")));
            Assert.Equal(!vetoed, _contract.Removal?.Validators.Contains(back.Base) == true);     // the next one is proposed without it
        }

        /// <summary>The last heartbeat of <paramref name="dark"/>, signed with their keys as on the chain, and then days without them until they are suspended.</summary>
        private async Task SilentFrom(List<V> dark, List<V> live)
        {
            await Apply(Tip + 5, Life(dark).Zip(dark, (tx, v) => { tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub); return tx; }).ToList());
            for (var day = 0; day < 6 && Row(dark[0]).State == SeatState.Seat; day++) await NextChangePoint(live);
        }

        /// <summary>
        /// A node signs that removal as it sees it itself and in no other form: for a validator on the list, all of them and nobody else, once the
        /// change had its time, and while nothing stands on the contract.
        /// </summary>
        [Fact]
        public async Task TheRemovalOfThoseGoneForGood_IsSignedOnlyAsTheNodeWouldProposeIt()
        {
            Set("SeatSuspendedExitBlocks", 6 * Day);
            var (seats, outsider) = (New(12), NewV());
            await Start(seats);
            var (dark, live) = (seats.Take(5).ToList(), seats.Skip(5).ToList());
            var names = Bases(dark).ToArray();
            await SilentFrom(dark, live);
            async Task Later() { while (Tip < ValidatorSeats.ChangePointAtOrBelow(Tip) + Day / 3) await Apply(Tip + 50); }
            async Task<string> Asked(V by, string[] of, Action<BaseValidatorSyncService.ValidatorUpdateSignRequest>? with = null)
            {
                Globals.ValidatorAddress = by.Vfx;
                var request = BaseValidatorSyncService.SignedRequest(BaseValidatorSyncService.Gone, of, null, ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString());
                with?.Invoke(request);
                Globals.ValidatorAddress = live[0].Vfx;
                ForgetReads();
                var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(request);
                if (signature == null) return reason;
                Assert.Equal(live[0].Base, ValidatorEthKeyService.RecoverSigner(VbtcbTypedData.ProposeRemovalDigestV6(of, request.VfxBlockHeight, _contract.Nonce, BaseBridgeService.BaseChainId, Address),
                    signature, personalMessage: false)?.ToLowerInvariant());
                return "signed";
            }
            await Later();
            Assert.Equal(BaseValidatorSyncService.NotThisRemovalReason, await Asked(live[1], names));             // suspended: they count still

            while (Row(dark[0]).State != SeatState.Out) await NextChangePoint(live);
            Assert.Equal(BaseValidatorSyncService.NotThisRemovalReason, await Asked(live[1], names));             // the change goes first
            await Later();
            var due = Due().Remove.ToArray();
            Assert.True(due.Length is > 0 && due.Length <= 5 && !due.Except(names).Any());
            Assert.Equal("signed", await Asked(live[1], due));
            Assert.Equal(BaseValidatorSyncService.NotThisRemovalReason, await Asked(live[1], due.Skip(1).ToArray()));
            Assert.Equal(BaseValidatorSyncService.NotThisRemovalReason, await Asked(live[1], due.Skip(1).Append(live[2].Base).OrderBy(a => a, StringComparer.Ordinal).ToArray()));
            Assert.Equal(BaseValidatorSyncService.NotThisRemovalReason, await Asked(live[1], Array.Empty<string>()));
            Assert.Contains("at the request of a validator", await Asked(outsider, due));
            Assert.Contains("at the request of a validator", await Asked(live[1], due, r => r.RequesterSignature = ""));
            Assert.Contains("change point", await Asked(live[1], due, r => r.VfxBlockHeight -= Day));
            (_contract.Remove, _contract.Eta) = (due.Take(1).ToList(), TimeUtil.GetTime() + 60);
            Assert.Contains("change is pending", await Asked(live[1], due));
            (_contract.Remove, _contract.Eta, _contract.Removal) = (new(), 0, (due.Take(1).ToList(), TimeUtil.GetTime() + 60));
            Assert.Contains("already pending", await Asked(live[1], due));
            _contract.Removal = null;
            Assert.Equal("signed", await Asked(live[1], due));
        }

        /// <summary>
        /// Validators that left by request may still sign, and their place is another's: with new seats missing from the list, a list without them is easier
        /// to block. So where the change does not go because those new seats and some validators do not answer, no majority takes them off either.
        /// </summary>
        [Fact]
        public async Task ThoseThatLeftByRequest_AreNotTakenOffByAMajority_WhereThatMakesTheListEasierToBlock()
        {
            var (there, late) = await ManyLeave(4);
            Down(late.Concat(there.Take(2)).Concat(_all.Except(late).Except(there)));
            await NextChangePoint(there.Concat(late));
            var running = there.Skip(2).ToList();
            Assert.InRange(running.Count, _contract.Validators.Count / 2 + 1, V6Contract.Need(_contract.Validators.Count) - 1);
            Assert.NotEmpty(RuleNow().Goes(Array.Empty<string>()).Remove);
            await Loops(running, hours: 2);
            Assert.Empty(_contract.Calls);
        }

        /// <summary>
        /// What a change takes off: every validator the reference does not count, and none that it does, also when a change point
        /// that brings suspended seats back is applied while a change for the one before is being judged. Below the Base list
        /// rule the suspended ones too, as before.
        /// </summary>
        [Fact]
        public async Task ACountedSeat_IsNeverTakenOff()
        {
            var seats = New(12);
            await Start(seats);
            var (away, stranger) = (seats.Take(3).ToList(), "0x" + new string('1', 40));       // the stranger is on the contract, and no seat of ours
            for (var i = 0; i < 3; i++) await NextChangePoint(seats.Except(away));
            Assert.All(away, v => Assert.Equal(SeatState.Suspended, Row(v).State));
            _contract.Validators.Add(stranger);
            Assert.Equal(new[] { stranger }, Due().Remove);

            var (asked, before) = (ValidatorSeats.ChangePointAtOrBelow(Tip), Tip);
            await NextChangePoint(seats);
            Assert.All(away, v => Assert.Equal(SeatState.Seat, Row(v).State));
            foreach (var contacts in new[] { null, BaseSignerSetPolicy.SeatContactsV6(before) })
            {
                var target = BaseSignerSetPolicy.TargetV6(asked, before + 1, contacts)!;
                Assert.Empty(target.Intersect(Bases(away)));                                    // P of the change point asked for, without them
                Assert.Equal(new[] { stranger }, BaseSignerSetPolicy.ChangeTo(asked, target, _contract.Validators, "seed", null, contacts).Remove);
            }

            for (var i = 0; i < 3; i++) await NextChangePoint(seats.Except(away));
            Set("BaseListReferenceRuleHeight", long.MaxValue);
            Assert.Equal(Bases(away).Append(stranger).OrderBy(a => a, StringComparer.Ordinal), Due().Remove);
        }

        /// <summary>
        /// A pending removal is judged by the same seats: a suspended seat that has shown life is kept from then on, for the
        /// members' veto and the operator's signature alike, not only from the change point that takes it back.
        /// </summary>
        [Fact]
        public async Task ARemovalOfASuspendedSeat_IsVetoedAsSoonAsItShowsLife()
        {
            var seats = New(7);
            await Start(seats);
            for (var i = 0; i < 3; i++) await NextChangePoint(seats.Skip(1));
            Assert.Equal(SeatState.Suspended, Row(seats[0]).State);
            _contract.Removal = (new List<string> { seats[0].Base }, TimeUtil.GetTime() + 60);         // its veto turns have all come
            ForgetReads();
            Assert.DoesNotContain(seats[0].Base, BaseSignerSetPolicy.KeptForRemovalV6At(Tip));
            await Loops(seats.Skip(1).Take(1), hours: 0);
            Assert.DoesNotContain("cancelled 4", _contract.Calls);

            _contract.Removal = (new List<string> { seats[0].Base }, TimeUtil.GetTime() + 60);
            await Apply(Tip + 5, Life(seats.Take(1)));
            Assert.Contains(seats[0].Base, BaseSignerSetPolicy.KeptForRemovalV6At(Tip));
            await Loops(seats.Skip(1).Take(1), hours: 0);
            Assert.Contains("cancelled 4", _contract.Calls);
            Assert.Null(_contract.Removal);

            // One that asked to leave is not on its way back, whatever it sends.
            var row = Row(seats[0]);
            row.LeaveRequestedAtHeight = Tip;
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(row);
            Assert.DoesNotContain(seats[0].Base, BaseSignerSetPolicy.KeptForRemovalV6At(Tip));
        }

        // ── A seat with no registration or heartbeat in the window its key is read from ─────────────────────────────

        /// <summary>A block's votes transaction with this seat's vote, as a caster gathers it, signed with the seat's own key.</summary>
        private static Transaction VoteTx(V v, long height)
        {
            string Hash(string of) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(of))).ToLowerInvariant();
            var target = FinalityVote.EpochOf(height) - 1;
            var vote = new FinalityVote { ChainId = "test", SourceEpoch = target - 1, SourceHash = Hash("s" + target), TargetEpoch = target,
                TargetHash = Hash("t" + target), TargetCommitment = Hash("c" + target), Voter = v.Vfx };
            return VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES,
                Finality.ToData(new[] { new FinalityVotePool.Received(vote, VerifiedXCore.Services.SignatureService.CreateSignature(vote.Text, v.Key, v.Pub)) }));
        }

        /// <summary>One change point and the blocks that settle it: a heartbeat from <paramref name="live"/>, and what <paramref name="voter"/> does instead of one.</summary>
        private async Task DayWithout(IEnumerable<V> live, Func<long, Task>? voter = null)
        {
            var next = ValidatorSeats.ChangePointAtOrBelow(Tip) + Day;
            await Apply(next - 200, Life(live));
            if (voter != null) await voter(next - 100);
            await Apply(next);
            await Apply(next + BaseSignerSetPolicy.SettleBlocks);
        }

        private static long Window => 33 * Day;                                                  // SeatContactsV6: the exit time, a sign of life and two change points

        /// <summary>What the list, a change and a removal make of a seat that counts: it stays, by any of them.</summary>
        private async Task StaysOnTheList(V seat, V signer)
        {
            Assert.Equal(SeatState.Seat, Row(seat).State);
            Assert.Contains(seat.Vfx, P());
            Assert.Equal(seat.Pub, BaseSignerSetPolicy.SeatContactsV6(Tip)[seat.Vfx].PublicKey);
            Assert.True(Due().Empty, $"block {Tip}: the change due removes {Due().Remove.Count}");
            Assert.Contains(seat.Base, BaseSignerSetPolicy.KeptForRemovalV6At(Tip));
            Globals.ValidatorAddress = signer.Vfx;
            var (signature, reason) = await BaseValidatorSyncService.SignValidatorUpdateAsync(BaseValidatorSyncService.SignedRequest(
                "CHANGE", Array.Empty<string>(), new[] { seat.Base }, ValidatorSeats.ChangePointAtOrBelow(Tip), _contract.Nonce.ToString()));
            Assert.True(signature == null, "an honest node signs its removal");
            Assert.Contains("Not the change", reason);
        }

        /// <summary>
        /// A seat whose signs of life are noted with nothing of it in their blocks: its key and address are those of its last
        /// heartbeat, however far back, on a node that ran all along and on one just started, and looked for once.
        /// </summary>
        [Fact]
        public async Task ASeatWhoseLastHeartbeatIsBelowTheWindow_StaysOnTheList()
        {
            var seats = New(10);
            await Start(seats);
            var voter = seats[0];
            Task Noted(long _) { ValidatorSeats.NoteSignOfLife(voter.Vfx, Tip); return Task.CompletedTask; }
            for (var day = 0; day < 40; day++)
            {
                await DayWithout(seats.Skip(1), Noted);
                if (day % 5 != 4 && day < 31) continue;
                await StaysOnTheList(voter, seats[1]);
                Assert.Equal(voter.Ip, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx].IPAddress);
            }
            Assert.True(Tip - Window > Seats - 100);
            BaseSignerSetPolicy.ForgetContacts();
            await StaysOnTheList(voter, seats[1]);

            // Found once: the blocks it came from are not read again.
            var old = BlockchainData.GetBlocks().Query().Where(b => b.Height == Seats - 100).First();
            BlockchainData.GetBlocks().DeleteMany(b => b.Height < Seats);
            await StaysOnTheList(voter, seats[1]);
            Assert.Equal(voter.Ip, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx].IPAddress);
            BlockchainData.GetBlocks().InsertSafe(old);

            // A heartbeat from another address, itself below the window later: that one is given, not the one found before.
            var moved = voter with { Ip = "10.9.9.9" };
            await Apply(Tip + 5, Life(new[] { moved }));
            Assert.Equal(moved.Ip, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx].IPAddress);
            for (var day = 0; day < 34; day++) await DayWithout(seats.Skip(1), Noted);
            Assert.Equal(moved.Ip, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx].IPAddress);
            await StaysOnTheList(voter, seats[1]);

            // Suspended once it falls silent, it counts still and is found still. It goes when its seat has ended, and not before.
            for (var day = 0; day < 4; day++) await DayWithout(seats.Skip(1));
            Assert.Equal(SeatState.Suspended, Row(voter).State);
            Assert.Equal(voter.Pub, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx].PublicKey);
            Assert.True(Due().Empty);
            for (var day = 0; day < 28; day++) await DayWithout(seats.Skip(1));
            Assert.Equal(SeatState.Out, Row(voter).State);
            Assert.Equal(new[] { voter.Base }, Due().Remove);
        }

        /// <summary>
        /// The same for votes that blocks carry: the vote is signed with the seat's key, so one block gives it, and from the roll
        /// call the seat's row has its address. Nothing below the window is needed, also on a node just started.
        /// </summary>
        [Fact]
        public async Task ASeatThatOnlyVotes_StaysOnTheList_ByTheKeyItVotesWith()
        {
            Set("FinalityVoteHeight", Seats); Set("FinalityEnforceHeight", Seats); Set("FinalityEpochBlocks", 50L); Set("SeatRollCallHeight", Seats);
            var seats = New(10);
            await Start(seats);
            var voter = seats[0];
            for (var day = 0; day < 40; day++) await DayWithout(seats.Skip(1), h => Apply(h, new[] { VoteTx(voter, h) }));
            Assert.True(Row(voter).LastSignOfLifeHeight > Tip - Day);
            BlockchainData.GetBlocks().DeleteMany(b => b.Height < Tip - Window);
            BaseSignerSetPolicy.ForgetContacts();
            await StaysOnTheList(voter, seats[1]);
            Assert.Equal(voter.Ip, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx].IPAddress);

            // Slashed, it is off at once: ejected by its own key while its last vote is in the window, and after that.
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            Set("SlashBurnHeight", Seats);
            var bond = bonds.FindById(voter.Vfx);
            var slash = Tip;
            bond.SlashedAtHeight = slash;
            bonds.Upsert(bond);
            await DayWithout(seats.Skip(1));
            Assert.Equal(SeatState.Out, Row(voter).State);
            BaseSignerSetPolicy.ForgetEjections();
            Assert.Equal(slash, BaseSignerSetPolicy.EjectionsAt(Tip)[voter.Base]);
            Assert.DoesNotContain(voter.Base, BaseSignerSetPolicy.KeptForRemovalV6At(Tip));
            Assert.Equal(new[] { voter.Base }, Due().Remove);
            var lastVote = Row(voter).LastSignOfLifeHeight;
            while (Tip - Window <= lastVote) await DayWithout(seats.Skip(1));
            BaseSignerSetPolicy.ForgetEjections();
            BaseSignerSetPolicy.ForgetContacts();
            Assert.DoesNotContain(voter.Vfx, BaseSignerSetPolicy.SeatContactsV6(Tip).Keys);
            Assert.Equal(slash, BaseSignerSetPolicy.EjectionsAt(Tip)[voter.Base]);
        }

        /// <summary>
        /// Where a seat that only votes is asked, over the start of the roll call between two change points: a seat's row has its
        /// address from the next change point on, and until then its last heartbeat says. On a node just started, each time.
        /// </summary>
        [Fact]
        public async Task ASeatThatOnlyVotes_IsAskedAtItsAddress_BeforeAndAfterTheRollCallStarts()
        {
            Set("FinalityVoteHeight", Seats); Set("FinalityEnforceHeight", Seats); Set("FinalityEpochBlocks", 50L);
            var seats = New(10);
            await Start(seats);
            var voter = seats[0];
            Task Votes(long h) => Apply(h, new[] { VoteTx(voter, h) });
            async Task Asked()
            {
                BaseSignerSetPolicy.ForgetContacts();
                Assert.Equal((voter.Pub, voter.Ip), BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx]);
                Assert.Contains(UserBridgeMintService.ContractSigners((await BaseBridgeService.ReadSignerViewForTests!())!), s => s.VfxAddress == voter.Vfx && s.IPAddress == voter.Ip);
                await StaysOnTheList(voter, seats[1]);
            }
            for (var day = 0; day < 34; day++) await DayWithout(seats.Skip(1), Votes);
            await Asked();

            Set("SeatRollCallHeight", Tip + 10);
            await Apply(Tip + 20);
            Assert.True(SeatRollCall.Active(Tip));
            Assert.Null(Row(voter).LastIPAddress);
            await Asked();

            await DayWithout(seats.Skip(1), Votes);
            Assert.Equal(voter.Ip, Row(voter).LastIPAddress);
            BlockchainData.GetBlocks().DeleteMany(b => b.Height < Tip - Window);
            await Asked();
        }

        /// <summary>
        /// A seat that only votes asks to leave before the first change point of the roll call, so its row gets no address there. It
        /// is asked at the one it named last, on a node just started as on one that ran all along: until its exit is served, and
        /// after that while it is still on the contract. No block from the roll call's height on is needed for it but its last vote's.
        /// </summary>
        [Fact]
        public async Task ASeatThatAskedToLeaveBeforeTheRollCallStarts_IsAskedAtItsAddress()
        {
            Set("FinalityVoteHeight", Seats); Set("FinalityEnforceHeight", Seats); Set("FinalityEpochBlocks", 50L);
            var seats = New(10);
            await Start(seats);
            var voter = seats[0];
            Task Votes(long h) => Apply(h, new[] { VoteTx(voter, h) });
            async Task Asked()
            {
                for (var restarted = 0; restarted < 2; restarted++)
                {
                    Assert.Equal((voter.Pub, voter.Ip), BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx]);
                    Assert.Contains(UserBridgeMintService.ContractSigners((await BaseBridgeService.ReadSignerViewForTests!())!), s => s.VfxAddress == voter.Vfx && s.IPAddress == voter.Ip);
                    BaseSignerSetPolicy.ForgetContacts();
                }
            }
            for (var day = 0; day < 34; day++) await DayWithout(seats.Skip(1), Votes);
            await Asked();

            var firstRollCall = ValidatorSeats.ChangePointAtOrBelow(Tip) + Day;
            Set("SeatRollCallHeight", firstRollCall - 300);
            Set("SeatLeaveWindowBlocks", 100 * Day);
            await Apply(Tip + 5, new[] { Tx(voter, TransactionType.VBTC_V2_VALIDATOR_EXIT) });
            var ahead = Row(seats[1]);                                                               // one exit is served before it
            ahead.LeaveRequestedAtHeight = Tip - 1;
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(ahead);
            await DayWithout(seats.Skip(1), Votes);
            Assert.NotNull(ValidatorSeats.SetAt(firstRollCall)!.MemberAddresses);
            Assert.Null(Row(voter).LastIPAddress);
            Assert.Equal(SeatState.Seat, Row(voter).State);
            Assert.True(Row(voter).LeaveRequestedAtHeight > 0);
            await Asked();

            await DayWithout(seats.Skip(1), Votes);
            Assert.Equal(SeatState.Out, Row(voter).State);
            Assert.Equal(firstRollCall + Day, Row(voter).ExitPointHeight);
            Assert.Contains(voter.Base, _contract.Validators);
            await Asked();

            var voted = Row(voter).LastSignOfLifeHeight;
            BlockchainData.GetBlocks().DeleteMany(b => b.Height >= firstRollCall - 300 && b.Height < Tip - 10 && b.Height != voted);
            await Asked();
        }

        /// <summary>A heartbeat may leave its key out: the key is then the one it is signed with, and its address the newest one, with nothing read below the window.</summary>
        [Fact]
        public async Task ASeatWhoseHeartbeatsGiveNoKey_StaysOnTheList_AtItsNewestAddress()
        {
            var seats = New(10);
            await Start(seats);
            var seat = seats[0];
            Func<long, Task> From(string ip) => h =>
            {
                var tx = Tx(seat, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
                tx.Data = JsonConvert.SerializeObject(new { ValidatorAddress = seat.Vfx, IPAddress = ip, IsS3C = false });
                tx.Build();
                tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, seat.Key, seat.Pub);
                return Apply(h, new[] { tx });
            };
            for (var day = 0; day < 34; day++) await DayWithout(seats.Skip(1), From("10.9.9.9"));
            await DayWithout(seats.Skip(1), From("10.8.8.8"));
            BlockchainData.GetBlocks().DeleteMany(b => b.Height < Tip - Window);
            BaseSignerSetPolicy.ForgetContacts();
            Assert.Equal((seat.Pub, "10.8.8.8"), BaseSignerSetPolicy.SeatContactsV6(Tip)[seat.Vfx]);
            await StaysOnTheList(seat, seats[1]);
        }

        /// <summary>
        /// A seat that only votes was looked up below the window, and then moves with a heartbeat that leaves its key out. It is asked
        /// at the new address, also once that heartbeat has left the window, on a node that ran all along as on one just started. If the
        /// heartbeat's block is rolled back and another takes its place, the address found before is its last one again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASeatThatMovedWithoutGivingItsKey_IsAskedWhereTheChainSays(bool rolledBack)
        {
            Set("FinalityVoteHeight", Seats); Set("FinalityEnforceHeight", Seats); Set("FinalityEpochBlocks", 50L);
            var seats = New(10);
            await Start(seats);
            var voter = seats[0];
            Task Votes(long h) => Apply(h, new[] { VoteTx(voter, h) });
            for (var day = 0; day < 34; day++) await DayWithout(seats.Skip(1), Votes);
            Assert.Equal((voter.Pub, voter.Ip), BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx]);

            var moved = Tx(voter, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
            moved.Data = JsonConvert.SerializeObject(new { ValidatorAddress = voter.Vfx, IPAddress = "10.8.8.8", IsS3C = false });
            await Apply(Tip + 5, new[] { moved });
            var at = Tip;
            Assert.Equal((voter.Pub, "10.8.8.8"), BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx]);
            if (rolledBack)
            {
                var parent = BlockchainData.GetBlockByHeight(at - 1)!;
                BlockchainData.GetBlocks().DeleteMany(b => b.Height >= at);
                (_mined, Globals.LastBlock) = ((parent.Height, parent.Hash), parent);
                await Votes(at);
                Assert.Equal((voter.Pub, voter.Ip), BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx]);
            }
            var last = (voter.Pub, rolledBack ? voter.Ip : "10.8.8.8");
            for (var day = 0; day < 34; day++)
            {
                await DayWithout(seats.Skip(1), Votes);
                Assert.Equal(last, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx]);
            }
            Assert.True(at < Tip - Window);
            BaseSignerSetPolicy.ForgetContacts();
            Assert.Equal(last, BaseSignerSetPolicy.SeatContactsV6(Tip)[voter.Vfx]);
            await StaysOnTheList(voter, seats[1]);
        }

        /// <summary>
        /// From the roll call a seat the others still hear is not suspended, however long no block carries anything of it. Its key
        /// is in the last block that did.
        /// </summary>
        [Fact]
        public async Task ASeatNoBlockCarriesAnythingOf_StaysOnTheList_WhileItIsOne()
        {
            Set("SeatRollCallHeight", Seats);
            var seats = New(10);
            await Start(seats);
            var quiet = seats[0];
            var last = Tx(quiet, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
            last.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(last.Hash, quiet.Key, quiet.Pub);
            await Apply(Tip + 5, new[] { last });
            var at = Tip;
            for (var day = 0; day < 36; day++) await DayWithout(seats.Skip(1));
            Assert.Equal(at, Row(quiet).LastSignOfLifeHeight);
            Assert.True(at < Tip - Window);
            BlockchainData.GetBlocks().DeleteMany(b => b.Height < at);
            BaseSignerSetPolicy.ForgetContacts();
            await StaysOnTheList(quiet, seats[1]);
            Assert.Equal(quiet.Ip, BaseSignerSetPolicy.SeatContactsV6(Tip)[quiet.Vfx].IPAddress);
        }
    }
}
