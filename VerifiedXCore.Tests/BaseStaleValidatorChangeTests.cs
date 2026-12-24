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
            BaseValidatorSyncService.PendingChangeEtaForTests = null;
            BaseValidatorSyncService.PendingChangeForTests = null;
            ForgetReads();
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            BaseValidatorSyncService.Clock = _priorClock;
            Globals.HttpClientFactory = _priorFactory;
            (BaseBridgeService.ContractAddress, BaseBridgeService.BaseChainId) = _priorContract;
            foreach (var (f, v) in _saved) f.SetValue(null, v);
            (Globals.ValidatorAddress, Globals.LastBlock, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers) = _priorNode;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorPath;
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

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
            public readonly List<string> Calls = new();

            public static int Need(int n) => Math.Max(2, (n * 2 + 2) / 3);           // _recalculateThresholds
            public static int Veto(int n) => n - Need(n) + 1;                         // requiredVetoSignatures

            /// <summary>Time passes on Base: what is pending comes due that much sooner.</summary>
            public void Pass(TimeSpan time)
            {
                if (Eta != 0) Eta -= (long)time.TotalSeconds;
                if (Removal is { } r) Removal = (r.Validators, r.Eta - (long)time.TotalSeconds);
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
                        (Removal, RemovalHeight) = ((names, TimeUtil.GetTime() + Delay), height);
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
                _contract.Validators.ToList(), VbtcbTypedData.MessageVersionV6, V6Contract.Need(_contract.Validators.Count), _contract.Nonce, SeatSignatures: true));
            BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(_contract.Removal is { } r
                ? new BaseBridgeService.PendingRemoval(r.Validators, Array.Empty<string>(), r.Eta, _contract.RemovalHeight) { Nonce = 3 }
                : new BaseBridgeService.PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0));
            BaseValidatorSyncService.PendingChangeForTests = () => Task.FromResult<BaseValidatorSyncService.PendingChangeV6?>(new BaseValidatorSyncService.PendingChangeV6(_contract.Add, _contract.Remove, _contract.Eta));
            BaseValidatorSyncService.PendingChangeEtaForTests = () => Task.FromResult<BigInteger?>(_contract.Eta);
            BaseValidatorSyncService.SubmitForTests = (f, a) => _contract.Send(f, a);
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
        /// pending. After every call the validators outside <paramref name="group"/> must still reach the threshold without it.
        /// </summary>
        private async Task Settle(List<V> nodes, List<V> group, List<V> live, IEnumerable<V> target, int days = 40)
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
                if (_contract.Eta == 0 && _contract.Removal == null && wanted.SetEquals(_contract.Validators)) return;
                _contract.Pass(TimeSpan.FromHours(22));
                await NextChangePoint(live);
            }
            Assert.True(false, $"after {days} days the list is {_contract.Validators.Count}, not the {wanted.Count}: {string.Join(", ", _contract.Calls)}");
        }

        // ── Tests ───────────────────────────────────────────────────────────────────────────────────────────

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
        /// seats without the group.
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
                await Settle(ours.Except(gone).ToList(), theirs, all, all.Where(v => ours.Contains(v) || _contract.Validators.Contains(v.Base) || _contract.Add.Contains(v.Base)));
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
    }
}
