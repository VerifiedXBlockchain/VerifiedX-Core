using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Who sits on the vBTCb contract is decided by VFX alone (BaseSignerSetPolicy), and a validator signs an addition or
    /// removal only when it is exactly the change it computes itself for the current epoch (SignValidatorUpdate, through
    /// the validator API as the node serves it).
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseSignerSetTests : IDisposable
    {
        private const string Proxy = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
        private const long Epoch = 2 * BaseSignerSetPolicy.EpochBlocks;
        private readonly string EpochHash = $"epoch-{Guid.NewGuid():N}";   // the registry caches a scan by (height, block hash)

        private sealed record V(PrivateKey Key, string Pub, string Address, string Base);

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly bool _priorResyncing = Globals.IsResyncing;
        private readonly bool _priorStopTimers = Globals.StopAllTimers;
        private readonly long _priorHeight = Globals.BaseBridgeV4Height;
        private readonly string _priorContract = BaseBridgeService.ContractAddress;
        private readonly int _priorChainId = BaseBridgeService.BaseChainId;

        // On the contract: this node, two others, and one that left VFX. Registered newcomers: two funded, one not.
        private readonly V _me = NewKey(), _seed2 = NewKey(), _seed3 = NewKey(), _gone = NewKey();
        private readonly V _new1 = NewKey(), _new2 = NewKey(), _unfunded = NewKey();

        public BaseSignerSetTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"basesigners_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            var registered = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded };
            foreach (var v in registered.Append(_gone))
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
            foreach (var v in registered.Where(v => v != _unfunded))
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _unfunded.Address, Balance = 4_999M, Nonce = 0 });
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = Epoch - 100, Hash = "registrations",
                Transactions = registered.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.0.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = Epoch, Hash = EpochHash, Transactions = new List<Transaction>() });

            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks, Timestamp = TimeUtil.GetTime() };
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            Globals.BaseBridgeV4Height = Globals.BaseBridgeV4TestnetHeight;
            Globals.ValidatorAddress = _me.Address;
            BaseBridgeService.ContractAddress = Proxy;
            BaseBridgeService.BaseChainId = 8453;
            VBTCValidatorRegistry.InvalidateCache();
            BaseValidatorSyncService.ForgetLeftOutAnswers();
        }

        public void Dispose()
        {
            // Members are asked together, and the asker goes on once enough have signed: a node still answering then (in
            // this process, reading this test's databases) finishes before they are closed.
            System.Threading.SpinWait.SpinUntil(() => ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
            BaseBridgeService.ReadSignerViewForTests = null;
            BaseBridgeService.ReadPendingRemovalForTests = null;
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            BaseValidatorSyncService.Clock = () => DateTime.UtcNow;
            BaseBridgeService.ContractAddress = _priorContract;
            BaseBridgeService.BaseChainId = _priorChainId;
            Globals.BaseBridgeV4Height = _priorHeight;
            Globals.ValidatorAddress = _priorValidator;
            Globals.LastBlock = _priorLastBlock;
            Globals.IsChainSynced = _priorSynced;
            Globals.IsResyncing = _priorResyncing;
            Globals.StopAllTimers = _priorStopTimers;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>
        /// One pass of the node's own loop, and then the in-process network at rest. The pass asks the members together and
        /// goes on once enough have signed; a member still answering then does so in this process, as
        /// Globals.ValidatorAddress, and the test waits for it before it reads or sets anything the member shares with it.
        /// </summary>
        private static async Task Settled(Task pass)
        {
            await pass;
            System.Threading.SpinWait.SpinUntil(() => ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
        }

        private static V NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new V(key, pub, AccountData.GetHumanAddress(pub), ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(pub).ToLowerInvariant());
        }

        private static IEnumerable<string> Addresses(int n, char c = 'a') =>
            Enumerable.Range(1, n).Select(i => "0x" + c + i.ToString("x").PadLeft(39, '0'));

        /// <summary>The contract with these validators, and the same keys as its casters (as the seeds are on mainnet).</summary>
        private static void Contract(int nonce, params V[] on) => Contract(nonce, on, on);

        private static void Contract(int nonce, V[] validators, V[] casters)
        {
            BaseValidatorSyncService.SignerViewCache = null;                        // the contract changed: read it again
            BaseValidatorSyncService.PendingCache = null;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(new BaseBridgeService.SignerView(
                validators.Select(v => v.Base).ToList(), 4, Math.Max(2, (validators.Length * 2 + 2) / 3), nonce,
                casters.Select(v => v.Base).ToList(), casters.Length == 0 ? 0 : casters.Length / 2 + 1));
        }

        private static async Task<(HttpStatusCode Code, JObject Body)> Ask(string action, IEnumerable<string> targets, long epoch, int nonce)
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            var ctx = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = "/valapi/validator/SignValidatorUpdate";
                c.Request.ContentType = "application/json";
                c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                {
                    Action = action, TargetAddresses = targets.ToArray(), VfxBlockHeight = epoch, AdminNonce = nonce.ToString(),
                })));
                c.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
            });
            using var reader = new StreamReader(ctx.Response.Body);
            var text = await reader.ReadToEndAsync();
            var json = text.Trim().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text;
            return ((HttpStatusCode)ctx.Response.StatusCode, JObject.Parse(json));
        }

        private static string Refusal((HttpStatusCode Code, JObject Body) answer)
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.Code);
            Assert.Null(answer.Body["Signature"]?.Value<string>());
            return answer.Body.Value<string>("Message")!;
        }

        private static void SignedBy(V signer, (HttpStatusCode Code, JObject Body) answer, byte[] digest)
        {
            Assert.True(answer.Code == HttpStatusCode.OK, answer.Body.ToString());
            Assert.Equal(signer.Base, ValidatorEthKeyService.RecoverSigner(digest, answer.Body.Value<string>("Signature"), personalMessage: false), StringComparer.OrdinalIgnoreCase);
        }

        // ── The rule ────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void IncumbentsStay_TheDepartedGo_NeverBelowThree()
        {
            var contract = Addresses(5).ToList();
            var plan = BaseSignerSetPolicy.Compute(Epoch, EpochHash, contract.Take(3), contract);
            Assert.Equal(contract.Skip(3).OrderBy(a => BaseSignerSetPolicy.RankOf(EpochHash, a), StringComparer.Ordinal).Take(1), plan.Removes); // under a third of 5 an epoch
            Assert.Empty(plan.Adds);                                               // removals first

            var two = BaseSignerSetPolicy.Compute(Epoch, EpochHash, contract.Take(1), contract.Take(3));
            Assert.Empty(two.Removes);                                             // would leave fewer than 3
            var four = BaseSignerSetPolicy.Compute(Epoch, EpochHash, contract.Take(1), contract.Take(4));
            Assert.Single(four.Removes);                                           // down to 3, no further
        }

        [Fact]
        public void FewerThanAThirdLeaveInOneEpoch_AndAValidatorStillSeenStays()
        {
            var contract = Addresses(10).ToList();
            Assert.Equal(3, BaseSignerSetPolicy.Compute(Epoch, EpochHash, Array.Empty<string>(), contract).Removes.Count); // not all 7 above the floor
            Assert.Empty(BaseSignerSetPolicy.Compute(Epoch, EpochHash, Array.Empty<string>(), contract, contract).Removes);
            var left = contract.ToList();
            for (var epoch = 1; left.Count > BaseSignerSetPolicy.MinValidators; epoch++)
            {
                var removes = BaseSignerSetPolicy.Compute(epoch * BaseSignerSetPolicy.EpochBlocks, $"h{epoch}", Array.Empty<string>(), left).Removes;
                Assert.True(3 * removes.Count < left.Count);
                left = left.Except(removes).ToList();
            }
        }

        /// <summary>
        /// A validator on the contract keeps its seat while it was seen (REGISTER or HEARTBEAT) in the two days before the
        /// boundary, even when it is not active at the boundary itself; it loses it when not seen for two days or once it
        /// exits.
        /// </summary>
        [Fact]
        public void AValidatorOnTheContract_KeepsItsSeatForTwoDaysWithoutAHeartbeat_NotLongerOrAfterItExits()
        {
            const long boundary = 3 * BaseSignerSetPolicy.EpochBlocks;
            var (quiet, old, exited) = (NewKey(), NewKey(), NewKey());
            foreach (var v in new[] { quiet, old, exited })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            Transaction Register(V v) => new()
            {
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + v.Address,
                Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.1.1", FrostPublicKey = v.Pub, IsS3C = false }),
            };
            void At(long height, params Transaction[] txs) => BlockchainData.GetBlocks().InsertSafe(new Block { Height = height, Hash = $"b{height}-{Guid.NewGuid():N}", Transactions = txs.ToList() });
            At(boundary - BaseSignerSetPolicy.KeepSeenBlocks - 1, Register(old));                // seen just over two days before
            At(boundary - 5_000, Register(quiet));                                                 // seen 5,000 blocks before: not active, still seen
            At(boundary - 200, Register(exited));
            At(boundary - 100, new Transaction
            {
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = exited.Address, ToAddress = exited.Address, Hash = "x" + exited.Address,
                Data = JsonConvert.SerializeObject(new { ValidatorAddress = exited.Address }),
            });
            At(boundary);

            var contract = new[] { _me, _seed2, _seed3, _new1, _new2, quiet, old, exited }.Select(v => v.Base).ToList();
            var plan = BaseSignerSetPolicy.ForEpoch(boundary, contract)!;
            Assert.Equal(new[] { old.Base, exited.Base }.OrderBy(a => a), plan.Removes.OrderBy(a => a));
            Assert.DoesNotContain(quiet.Base, VBTCValidatorRegistry.GetActiveValidatorsAt(boundary).Select(v => BaseSignerSetPolicy.BaseAddressOf(v.FrostPublicKey).ToLowerInvariant()));
        }

        [Fact]
        public void TheCasters_FollowTheCommitteeTwoDaysBehind_OneInAndOneOutAnEpoch()
        {
            var c = Addresses(12, 'c').ToList();
            BaseSignerSetPolicy.CasterPlan Plan(IEnumerable<string> now, IEnumerable<string> day, IEnumerable<string> two, IEnumerable<string> contract) =>
                BaseSignerSetPolicy.ComputeCasters(Epoch, EpochHash, now, day, two, contract);
            var five = c.Take(5).ToList();

            // Out at the boundary and both before: out. Out at the boundary only (or back since): stays.
            Assert.Equal(new[] { c[4] }, Plan(c.Take(4), c.Take(4), c.Take(4), five).Remove);
            Assert.Empty(Plan(c.Take(4), c.Take(4), five, five).Remove);
            Assert.Empty(Plan(c.Take(4), five, c.Take(4), five).Remove);

            // In at all three: in. In for less: waits. One of each an epoch.
            var swap = Plan(c.Take(4).Append(c[5]), c.Take(4).Append(c[5]), c.Take(4).Append(c[5]), five);
            Assert.Equal(new[] { c[5] }, swap.Add);
            Assert.Equal(new[] { c[4] }, swap.Remove);
            Assert.Empty(Plan(five.Append(c[5]), five.Append(c[5]), five, five).Add);
            var many = c.Take(3).ToList();
            Assert.Single(Plan(c.Take(8), c.Take(8), c.Take(8), many).Add);
            Assert.Single(Plan(c.Take(3), c.Take(3), c.Take(3), c.Skip(5).Take(5)).Remove);

            // Never below 3 or above 10; no record, no change; a contract without casters gets every member in for two days.
            Assert.Empty(Plan(c.Take(2), c.Take(2), c.Take(2), c.Take(3)).Remove);
            Assert.Empty(Plan(c.Take(11), c.Take(11), c.Take(11), c.Take(10)).Add);
            Assert.True(Plan(null, five, five, five).Empty);
            Assert.Equal(five.OrderBy(a => a), Plan(c.Take(6), five, five, Array.Empty<string>()).Add.OrderBy(a => a));
            Assert.True(Plan(c.Take(2), c.Take(2), c.Take(2), Array.Empty<string>()).Empty);
        }

        [Fact]
        public void TheSetGrowsByLessThanAThirdAnEpoch_UpToFifty()
        {
            var newcomers = Addresses(100, 'b').ToList();
            var sizes = new List<int>();
            var contract = Addresses(3).ToList();
            for (var epoch = 1; epoch <= 12; epoch++)
            {
                var plan = BaseSignerSetPolicy.Compute(epoch * BaseSignerSetPolicy.EpochBlocks, $"h{epoch}", contract.Concat(newcomers), contract);
                Assert.Empty(plan.Removes);
                Assert.True(plan.Adds.Count == 0 || 3 * plan.Adds.Count < contract.Count + plan.Adds.Count);   // newcomers < 1/3 of the new set
                contract.AddRange(plan.Adds);
                sizes.Add(contract.Count);
            }
            Assert.Equal(new[] { 4, 5, 7, 10, 14, 20, 29, 43, 50, 50, 50, 50 }, sizes);
        }

        [Fact]
        public void ANewcomersPlace_FollowsTheBoundaryBlocksHash_NotItsAddress()
        {
            var contract = Addresses(5).ToList();                                 // room for two
            var newcomers = Addresses(20, 'b').ToList();
            string[] Chosen(string hash) => BaseSignerSetPolicy.Compute(Epoch, hash, contract.Concat(newcomers), contract).Adds.ToArray();
            var expected = newcomers.OrderBy(a => BaseSignerSetPolicy.RankOf("h1", a), StringComparer.Ordinal).Take(2);
            Assert.Equal(expected, Chosen("h1"));
            Assert.NotEqual(newcomers.Take(2), Chosen("h1"));                       // not the lowest addresses
            Assert.NotEqual(Chosen("h1"), Chosen("h2"));                            // another block, another order
        }

        // ── What a validator signs ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AValidatorSignsTheRemovalItComputes_ThenOneAdditionAnEpoch()
        {
            // The departed validator goes first; nothing is added while it is still on.
            Contract(7, _me, _seed2, _seed3, _gone);
            var removal = await Ask("REMOVE", new[] { _gone.Base }, Epoch, 7);
            SignedBy(_me, removal, VbtcbTypedData.RemoveValidatorsDigest(new[] { _gone.Base }, Epoch, 7, 8453, Proxy));
            Assert.Contains("removals come first", Refusal(await Ask("ADD", new[] { _new1.Base }, Epoch, 7)));
            Assert.Contains("Not the removal", Refusal(await Ask("REMOVE", new[] { _seed2.Base }, Epoch, 7)));

            // Removed: one seat for a newcomer, the first of the funded ones by the boundary block's hash.
            Contract(8, _me, _seed2, _seed3);
            var (first, second) = BaseSignerSetPolicy.RankOf(EpochHash, _new1.Base).CompareTo(BaseSignerSetPolicy.RankOf(EpochHash, _new2.Base)) < 0
                ? (_new1, _new2) : (_new2, _new1);
            Assert.Contains("Not an addition", Refusal(await Ask("ADD", new[] { second.Base }, Epoch, 8)));
            Assert.Contains("Not an addition", Refusal(await Ask("ADD", new[] { _unfunded.Base }, Epoch, 8)));
            Assert.Contains("current epoch", Refusal(await Ask("ADD", new[] { first.Base }, Epoch - BaseSignerSetPolicy.EpochBlocks, 8)));
            Assert.Contains("Admin nonce", Refusal(await Ask("ADD", new[] { first.Base }, Epoch, 7)));
            SignedBy(_me, await Ask("ADD", new[] { first.Base }, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(new[] { first.Base }, Epoch, 8, 8453, Proxy));
            SignedBy(_me, await Ask("ADD", new[] { first.Base }, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(new[] { first.Base }, Epoch, 8, 8453, Proxy)); // same nonce: again

            // It went through: the plan now has room for the next, but this node signs no second addition this epoch.
            Contract(9, _me, _seed2, _seed3, first);
            Assert.Contains("already signed an addition", Refusal(await Ask("ADD", new[] { second.Base }, Epoch, 9)));
        }

        /// <summary>The route, asked with a request signed by <paramref name="requester"/> (or by nobody).</summary>
        private static async Task<(HttpStatusCode Code, JObject Body)> AskSigned(V? requester, string action, string[] targets, long epoch, int nonce)
        {
            var req = new BaseValidatorSyncService.ValidatorUpdateSignRequest { Action = action, TargetAddresses = targets, VfxBlockHeight = epoch, AdminNonce = nonce.ToString() };
            if (requester != null)
            {
                req.RequesterPublicKey = requester.Pub;
                req.RequesterSignature = VerifiedXCore.Services.SignatureService.CreateSignature(BaseValidatorSyncService.RequestMessage(req), requester.Key, requester.Pub);
            }
            using var server = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            var ctx = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = "/valapi/validator/SignValidatorUpdate";
                c.Request.ContentType = "application/json";
                c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(req)));
                c.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
            });
            using var reader = new StreamReader(ctx.Response.Body);
            var text = await reader.ReadToEndAsync();
            var json = text.Trim().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text;
            return ((HttpStatusCode)ctx.Response.StatusCode, JObject.Parse(json));
        }

        /// <summary>
        /// The route is open to anyone. The epoch's additions in full are signed for anyone, since they cannot be chosen;
        /// a part of them (the member collecting signatures leaves out a newcomer that did not sign its own seat) only
        /// when a validator or caster on the contract signed the request: an outside caller asking for a part had honest
        /// nodes sign a list that favoured its own candidates.
        /// </summary>
        [Fact]
        public async Task APartOfTheEpochsAdditions_IsSignedOnlyAtAMembersRequest()
        {
            // Five incumbents: two seats this epoch, for the two funded newcomers.
            V seed4 = NewKey(), seed5 = NewKey();
            foreach (var v in new[] { seed4, seed5 })
            {
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            }
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = Epoch - 99, Hash = $"more-registrations-{Guid.NewGuid():N}",
                Transactions = new[] { seed4, seed5 }.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rr" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.1.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            VBTCValidatorRegistry.InvalidateCache();
            Contract(8, _me, _seed2, _seed3, seed4, seed5);
            var adds = BaseSignerSetPolicy.ForEpoch(Epoch, new[] { _me.Base, _seed2.Base, _seed3.Base, seed4.Base, seed5.Base })!.Adds.ToArray();
            Assert.Equal(2, adds.Length);
            // The newcomers answer at their registered addresses; the one the part leaves out is down to start with.
            var at = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded }.Select((v, i) => (v, ip: $"10.0.0.{i + 1}"))
                .Concat(new[] { seed4, seed5 }.Select((v, i) => (v, ip: $"10.0.1.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var network = Net(at);
            var leftOutIp = at.Single(kv => kv.Value.Base == adds[0]).Key;
            network.Down.Add(leftOutIp);
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = network;
            try
            {

            // In full: signed, whoever asks.
            SignedBy(_me, await AskSigned(null, "ADD", adds, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(adds, Epoch, 8, 8453, Proxy));
            // A part: not for nobody, not for a validator off the contract, not under a signature over another request.
            var part = new[] { adds[1] };
            Assert.Equal(BaseValidatorSyncService.PartOfTheAdditionsReason, Refusal(await AskSigned(null, "ADD", part, Epoch, 8)));
            Assert.Equal(BaseValidatorSyncService.PartOfTheAdditionsReason, Refusal(await AskSigned(_unfunded, "ADD", part, Epoch, 8)));
            var copied = new BaseValidatorSyncService.ValidatorUpdateSignRequest { Action = "ADD", TargetAddresses = adds, VfxBlockHeight = Epoch, AdminNonce = "8", RequesterPublicKey = _seed2.Pub };
            var overTheFullList = VerifiedXCore.Services.SignatureService.CreateSignature(BaseValidatorSyncService.RequestMessage(copied), _seed2.Key, _seed2.Pub);
            copied.TargetAddresses = part;
            copied.RequesterSignature = overTheFullList;
            Assert.Equal(BaseValidatorSyncService.PartOfTheAdditionsReason, Refusal(await BaseValidatorSyncService.AuthorizeAsync(copied) is var (a, r) && a == null
                ? (HttpStatusCode.Forbidden, new JObject { ["Message"] = r }) : (HttpStatusCode.OK, new JObject())));
            // ... at a member's request, the newcomer it leaves out being down: signed.
            SignedBy(_me, await AskSigned(_seed2, "ADD", part, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(part, Epoch, 8, 8453, Proxy));

            // But a newcomer that is there signs its own seat on the full list when this node asks it: a member cannot have
            // it left out, whoever collects and whichever list would land first.
            network.Down.Clear();
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            // Its signature goes back to the member that asked (with 200, so the member reads it), which can send the full list.
            var refusedWithIt = await AskSigned(_seed2, "ADD", part, Epoch, 8);
            Assert.Equal(HttpStatusCode.OK, refusedWithIt.Code);
            Assert.Null(refusedWithIt.Body["Signature"]?.Value<string>());
            var refused = refusedWithIt.Body.Value<string>("Message")!;
            Assert.StartsWith(BaseValidatorSyncService.LeftOutSignsReason, refused);
            Assert.Contains(adds[0], refused);
            var handedBack = Assert.Single(((JObject)refusedWithIt.Body["LeftOutSignatures"]!).Properties());
            Assert.Equal(adds[0], handedBack.Name, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(adds[0], ValidatorEthKeyService.RecoverSigner(VbtcbTypedData.AddValidatorsDigest(adds, Epoch, 8, 8453, Proxy), handedBack.Value.Value<string>(), personalMessage: false), StringComparer.OrdinalIgnoreCase);

            // One that takes the request and never answers is absent, and costs this node the short wait only: its
            // signature still reaches the member that asked within that member's deadline.
            network.Silent.Add(leftOutIp);
            BaseValidatorSyncService.ForgetLeftOutAnswers();
            var took = System.Diagnostics.Stopwatch.StartNew();
            SignedBy(_me, await AskSigned(_seed2, "ADD", part, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(part, Epoch, 8, 8453, Proxy));
            took.Stop();
            Assert.True(took.Elapsed < BaseValidatorSyncService.LeftOutDeadline + TimeSpan.FromSeconds(2), $"took {took.Elapsed.TotalSeconds:F1} s");
            Assert.True(took.Elapsed < VerifiedXCore.Utilities.NodeHttp.PeerReplyTimeout / 2);
            }
            finally { Globals.HttpClientFactory = priorFactory; }
        }

        [Fact]
        public async Task ANewcomerSignsOnlyItsOwnAddition_AndNothingIsSignedBeforeTheBoundaryIsSettledOrTheHeight()
        {
            Contract(8, _me, _seed2, _seed3);
            var first = BaseSignerSetPolicy.ForEpoch(Epoch, new[] { _me.Base, _seed2.Base, _seed3.Base })!.Adds.Single();
            var newcomer = first == _new1.Base ? _new1 : _new2;
            var other = newcomer == _new1 ? _new2 : _new1;

            Globals.ValidatorAddress = newcomer.Address;
            SignedBy(newcomer, await Ask("ADD", new[] { first }, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(new[] { first }, Epoch, 8, 8453, Proxy));
            Globals.ValidatorAddress = other.Address;                               // neither on the contract nor being added
            Assert.Contains("Only a validator or caster on the contract, or one being added", Refusal(await Ask("ADD", new[] { first }, Epoch, 8)));
            Assert.Contains("Only a validator or caster on the contract signs a removal", Refusal(await Ask("REMOVE", new[] { _seed3.Base }, Epoch, 8)));

            Globals.ValidatorAddress = _me.Address;
            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks - 1, Timestamp = TimeUtil.GetTime() };
            Assert.Contains("not settled", Refusal(await Ask("ADD", new[] { first }, Epoch, 8)));
            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks, Timestamp = TimeUtil.GetTime() };
            Globals.BaseBridgeV4Height = Epoch + 1;
            Assert.Equal(BaseValidatorSyncService.AdminChangesNotSignedReason, Refusal(await Ask("ADD", new[] { first }, Epoch, 8)));
            Globals.BaseBridgeV4Height = long.MaxValue;                             // mainnet as released
            Assert.Equal(BaseValidatorSyncService.AdminChangesNotSignedReason, Refusal(await Ask("ADD", new[] { first }, Epoch, 8)));
        }

        /// <summary>
        /// SignValidatorUpdate is open to anyone. A request this node refuses on what it knows itself (below the height,
        /// another epoch, an unsettled boundary, a malformed target) makes no Base call, and requests that do need the
        /// contract share one read for a few seconds.
        /// </summary>
        [Fact]
        public async Task ARequestRefusedOnWhatTheNodeKnows_ReadsNothingFromBase_AndOthersShareOneRead()
        {
            var reads = 0;
            BaseValidatorSyncService.SignerViewCache = null;
            BaseBridgeService.ReadSignerViewForTests = () =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<BaseBridgeService.SignerView?>(new BaseBridgeService.SignerView(new[] { _me.Base, _seed2.Base, _seed3.Base }, 4, 2, 8,
                    new[] { _me.Base, _seed2.Base, _seed3.Base }, 2));
            };
            var first = BaseSignerSetPolicy.ForEpoch(Epoch, new[] { _me.Base, _seed2.Base, _seed3.Base })!.Adds.Single();

            Globals.BaseBridgeV4Height = long.MaxValue;                             // mainnet as released
            Assert.Equal(BaseValidatorSyncService.AdminChangesNotSignedReason, Refusal(await Ask("ADD", new[] { first }, Epoch, 8)));
            Globals.BaseBridgeV4Height = Globals.BaseBridgeV4TestnetHeight;
            Assert.Contains("current epoch", Refusal(await Ask("ADD", new[] { first }, Epoch - BaseSignerSetPolicy.EpochBlocks, 8)));
            Assert.Contains("Invalid target", Refusal(await Ask("ADD", new[] { "0x12" }, Epoch, 8)));
            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks - 1, Timestamp = TimeUtil.GetTime() };
            Assert.Contains("not settled", Refusal(await Ask("ADD", new[] { first }, Epoch, 8)));
            Assert.Equal(0, reads);

            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks, Timestamp = TimeUtil.GetTime() };
            for (var i = 0; i < 5; i++)
                SignedBy(_me, await Ask("ADD", new[] { first }, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(new[] { first }, Epoch, 8, 8453, Proxy));
            Assert.Contains("Admin nonce", Refusal(await Ask("ADD", new[] { first }, Epoch, 7)));
            Assert.Equal(1, reads);
        }

        // ── Who sends it ────────────────────────────────────────────────────────────────────────────────────

        private static ValidatorNetwork Net(Dictionary<string, V> at) => new(ip => at.TryGetValue(ip, out var v) ? v.Address : null);   // read live: a test may seat a node later

        /// <summary>
        /// Routes each request to the validator API as the node at that IP answers it (by its VFX address, whose key this
        /// process holds); unreachable IPs fail. Used by the V6 tests too.
        /// </summary>
        internal sealed class ValidatorNetwork : System.Net.Http.IHttpClientFactory
        {
            private readonly TestServer _server = new(new WebHostBuilder().UseStartup<StartupP2PCaster>()) { PreserveExecutionContext = true }; // a node that asks another while answering is known to be answering
            private readonly Func<string, string?> _addressAt;
            public readonly HashSet<string> Down = new();
            /// <summary>By IP: nodes that take a request and never answer it.</summary>
            public readonly HashSet<string> Silent = new();
            /// <summary>
            /// Whether the node at an IP (first argument) does not answer a request from the node with a VFX address (second): a
            /// node that answers some nodes and not others.
            /// </summary>
            public Func<string, string, bool>? Refuses;
            /// <summary>One node answers at a time: each answers as Globals.ValidatorAddress, which the process has one of.</summary>
            private readonly System.Threading.SemaphoreSlim _oneAnswering = new(1, 1);
            /// <summary>
            /// A node that, while answering, asks another (a signer checking a left-out candidate itself) waits for that answer:
            /// separate processes would answer it at once. Such asks take their own turn, one at a time.
            /// </summary>
            private readonly System.Threading.SemaphoreSlim _oneAskedWhileAnswering = new(1, 1);
            private static readonly System.Threading.AsyncLocal<string?> _answering = new();
            /// <summary>In <see cref="Refuses"/>: a node asks while it answers another, not of its own accord.</summary>
            public static bool AskedWhileAnswering => _answering.Value != null;
            /// <summary>In <see cref="Refuses"/>: the VFX address of the node that asks while it answers another, else null.</summary>
            public static string? AskedWhileAnsweringBy => _answering.Value;
            private static int _answeringCount;
            /// <summary>How many requests the nodes of any such network are still answering.</summary>
            public static int Answering => System.Threading.Volatile.Read(ref _answeringCount);
            /// <summary>By IP: nodes of the release before new seats showed that they are there: their answers lack it.</summary>
            public readonly HashSet<string> Older = new();
            /// <summary>By IP: the form (VbtcbSignatureForms) the node there hands its signatures back in.</summary>
            public readonly Dictionary<string, string> Reencode = new();
            public ValidatorNetwork(Dictionary<string, string> at) : this(ip => at.TryGetValue(ip, out var a) ? a : null) { }
            public ValidatorNetwork(Func<string, string?> addressAt) => _addressAt = addressAt;
            public System.Net.Http.HttpClient CreateClient(string name) => new(new Router(this));
            private sealed class Router : System.Net.Http.HttpMessageHandler
            {
                private readonly ValidatorNetwork _net;
                public Router(ValidatorNetwork net) => _net = net;
                protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken ct)
                {
                    var ip = request.RequestUri!.Host;
                    if (_net.Down.Contains(ip) || _net._addressAt(ip) is not { } address) throw new System.Net.Http.HttpRequestException("unreachable");
                    if (_net.Silent.Contains(ip)) await Task.Delay(System.Threading.Timeout.Infinite, ct);
                    if (_net.Refuses?.Invoke(ip, Globals.ValidatorAddress) == true) throw new System.Net.Http.HttpRequestException("refused");
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    var turn = AskedWhileAnswering ? _net._oneAskedWhileAnswering : _net._oneAnswering;
                    await turn.WaitAsync(ct);
                    _answering.Value = address;
                    System.Threading.Interlocked.Increment(ref _answeringCount);
                    var caller = Globals.ValidatorAddress;
                    Globals.ValidatorAddress = address;                           // the node at that IP answers
                    try
                    {
                        var ctx = await _net._server.SendAsync(c =>
                        {
                            c.Request.Method = "POST";
                            c.Request.Path = request.RequestUri.AbsolutePath;
                            c.Request.ContentType = "application/json";
                            c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                            c.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
                        });
                        using var reader = new StreamReader(ctx.Response.Body);
                        var text = await reader.ReadToEndAsync();
                        if (_net.Older.Contains(ip))
                        {
                            var answer = JObject.Parse(text.TrimStart().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text);
                            answer.Remove("Here");
                            text = answer.ToString(Formatting.None);
                        }
                        if (_net.Reencode.TryGetValue(ip, out var form))
                        {
                            var answer = JObject.Parse(text.TrimStart().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text);
                            if (answer.Value<string>("Signature") is { } signature)
                            {
                                answer["Signature"] = VbtcbSignatureForms.Reencode(signature, form);
                                text = answer.ToString(Formatting.None);
                            }
                        }
                        return new System.Net.Http.HttpResponseMessage((HttpStatusCode)ctx.Response.StatusCode) { Content = new System.Net.Http.StringContent(text) };
                    }
                    finally { Globals.ValidatorAddress = caller; System.Threading.Interlocked.Decrement(ref _answeringCount); turn.Release(); }
                }
            }
        }

        [Fact]
        public async Task TheValidatorInTurn_SendsTheRemovalThenTheAddition_WithEachValidatorsOwnSignature()
        {
            var at = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded }.Select((v, i) => (v, i)).ToDictionary(x => $"10.0.0.{x.i + 1}", x => x.v);
            var network = Net(at);
            var sent = new List<(string Function, object[] Args)>();
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 3 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            try
            {
                static List<string> Sigs(object arg) => ((List<byte[]>)arg).Select(b => "0x" + Convert.ToHexString(b)).ToList();
                static void SignedByDistinct(IEnumerable<string> sigs, byte[] digest, IEnumerable<V> allowed, int atLeast)
                {
                    var signers = sigs.Select(s => ValidatorEthKeyService.RecoverSigner(digest, s, personalMessage: false)!.ToLowerInvariant()).ToList();
                    Assert.True(signers.Count >= atLeast, $"{signers.Count} < {atLeast}");
                    Assert.Equal(signers.Count, signers.Distinct().Count());
                    Assert.All(signers, s => Assert.Contains(s, allowed.Select(v => v.Base)));
                }

                // The departed validator is removed with 2/3 of the contract's validators signing.
                Contract(7, _me, _seed2, _seed3, _gone);
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (removeFn, removeArgs) = Assert.Single(sent);
                Assert.Equal("removeValidatorBatch", removeFn);
                Assert.Equal(new[] { _gone.Base }, (List<string>)removeArgs[0]);
                Assert.Equal(Epoch, (long)(System.Numerics.BigInteger)removeArgs[1]);
                SignedByDistinct(Sigs(removeArgs[2]), VbtcbTypedData.RemoveValidatorsDigest(new[] { _gone.Base }, Epoch, 7, 8453, Proxy), new[] { _me, _seed2, _seed3 }, 3);

                // Then the first newcomer, which signs its own seat, while its turn has not come for a later validator.
                sent.Clear();
                Contract(8, _me, _seed2, _seed3);
                var first = BaseSignerSetPolicy.ForEpoch(Epoch, new[] { _me.Base, _seed2.Base, _seed3.Base })!.Adds.Single();
                var newcomer = first == _new1.Base ? _new1 : _new2;
                var order = new[] { _me, _seed2, _seed3 }.OrderBy(v => BaseSignerSetPolicy.RankOf(EpochHash, v.Base), StringComparer.Ordinal).ToList();
                Globals.ValidatorAddress = order[2].Address;
                Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 2 * BaseValidatorSyncService.SubmitTurnBlocks - 1, Timestamp = TimeUtil.GetTime() };
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                Assert.Empty(sent);                                                // third in order: not yet

                network.Down.Add(at.Single(x => x.Value == newcomer).Key);        // the newcomer is down: no seat this time
                Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 2 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                Assert.Empty(sent);

                network.Down.Clear();
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (addFn, addArgs) = Assert.Single(sent);
                Assert.Equal("addValidatorBatch", addFn);
                Assert.Equal(new[] { first }, (List<string>)addArgs[0]);
                var addDigest = VbtcbTypedData.AddValidatorsDigest(new[] { first }, Epoch, 8, 8453, Proxy);
                SignedByDistinct(Sigs(addArgs[2]), addDigest, new[] { _me, _seed2, _seed3 }, 2);
                SignedByDistinct(Sigs(addArgs[3]), addDigest, new[] { newcomer }, 1);
            }
            finally
            {
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// On a contract with its own casters, a validator change needs both groups: a caster signs the change it computes
        /// itself, the validator in turn gathers 2/3 of the validators and a majority of the casters (at the address the
        /// caster record gives) before it sends, and while the contract has no casters nothing is signed or sent.
        /// </summary>
        [Fact]
        public async Task AValidatorChange_IsSignedByTheCastersToo_AndNothingChangesWhileTheContractHasNone()
        {
            var casters = new[] { NewKey(), NewKey(), NewKey() };
            foreach (var c in casters)
                AccountData.GetAccounts().InsertSafe(new Account { Address = c.Address, PublicKey = c.Pub, PrivateKey = "0" + c.Key.secret.ToString("x") });
            var record = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = 0,
                Casters = casters.Select((c, i) => new CasterInfo { Address = c.Address, PeerIP = $"10.0.5.{i + 1}", PublicKey = c.Pub }).ToList(),
            };
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();

            var at = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded }.Select((v, i) => (v, ip: $"10.0.0.{i + 1}"))
                .Concat(casters.Select((c, i) => (v: c, ip: $"10.0.5.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var network = Net(at);
            var sent = new List<(string Function, object[] Args)>();
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            var validators = new[] { _me, _seed2, _seed3, _gone };
            var digest = VbtcbTypedData.RemoveValidatorsDigest(new[] { _gone.Base }, Epoch, 7, 8453, Proxy);
            try
            {
                // While the contract has no casters (a proxy just upgraded from V3), no validator change is signed; what the
                // validator in turn sends is the first caster list: the committee's members, each signing its own seat.
                Contract(7, validators, Array.Empty<V>());
                Assert.Equal(BaseValidatorSyncService.NoCastersYetReason, Refusal(await Ask("REMOVE", new[] { _gone.Base }, Epoch, 7)));
                Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (initFn, initArgs) = Assert.Single(sent);
                Assert.Equal("updateCasters", initFn);
                Assert.Equal(casters.Select(c => c.Base).OrderBy(a => a), ((List<string>)initArgs[0]).OrderBy(a => a));
                Assert.Empty((List<string>)initArgs[1]);
                var initDigest = VbtcbTypedData.UpdateCastersDigest((List<string>)initArgs[0], Array.Empty<string>(), Epoch, 7, 8453, Proxy);
                Assert.Equal((List<string>)initArgs[0], ((List<byte[]>)initArgs[4]).Select(b => ValidatorEthKeyService.RecoverSigner(initDigest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList());
                sent.Clear();

                Contract(7, validators, casters);
                Globals.ValidatorAddress = casters[0].Address;                     // a caster signs the removal it computes
                SignedBy(casters[0], await Ask("REMOVE", new[] { _gone.Base }, Epoch, 7), digest);
                Globals.ValidatorAddress = _new1.Address;                          // on neither list
                Assert.Contains("Only a validator or caster on the contract", Refusal(await Ask("REMOVE", new[] { _gone.Base }, Epoch, 7)));

                Globals.ValidatorAddress = _me.Address;
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("removeValidatorBatch", fn);
                var signers = ((List<byte[]>)args[2]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList();
                Assert.True(signers.Count(s => new[] { _me, _seed2, _seed3 }.Any(v => v.Base == s)) >= 3);
                Assert.True(signers.Count(s => casters.Any(c => c.Base == s)) >= 2);
            }
            finally
            {
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(record.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// A caster out of the committee for two days leaves the contract and one in for two days joins, in one updateCasters
        /// the validator in turn sends: signed by 2/3 of the validators and a majority of the casters, each computing the
        /// same change from its own caster records, and by the new caster for its own seat.
        /// </summary>
        [Fact]
        public async Task ACasterOutOfTheCommitteeForTwoDays_IsSwappedForOneInForTwoDays()
        {
            const long boundary = 4 * BaseSignerSetPolicy.EpochBlocks;
            var c = Enumerable.Range(0, 5).Select(_ => NewKey()).ToArray();               // c[3] leaves the committee, c[4] joins
            foreach (var k in c)
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            CasterMembershipRecord Record(long seq, long from, params int[] members) => new()
            {
                RecordSeq = seq, EffectiveFromHeight = from,
                Casters = members.Select(i => new CasterInfo { Address = c[i].Address, PeerIP = $"10.0.4.{i + 1}", PublicKey = c[i].Pub }).ToList(),
            };
            var records = new[] { Record(1, 0, 0, 1, 2, 3), Record(2, boundary - 2 * BaseSignerSetPolicy.EpochBlocks - 10, 0, 1, 2, 4) };
            foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(r.RecordSeq, r);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = boundary, Hash = $"b{boundary}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });

            var validators = new[] { _me, _seed2, _seed3 };
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = boundary - 100, Hash = $"r{boundary}-{Guid.NewGuid():N}",
                Transactions = validators.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"rr{i}",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.0.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            var at = validators.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).Concat(c.Select((k, i) => (v: k, ip: $"10.0.4.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = Net(at);
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = boundary + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            try
            {
                Contract(9, validators, c.Take(4).ToArray());
                var digest = VbtcbTypedData.UpdateCastersDigest(new[] { c[4].Base }, new[] { c[3].Base }, boundary, 9, 8453, Proxy);
                Assert.Contains("Not the caster change", Refusal(await Ask("CASTERS", new[] { c[4].Base }, boundary, 9)));      // the removal left out
                Globals.ValidatorAddress = c[0].Address;
                SignedBy(c[0], await AskCasters(new[] { c[4].Base }, new[] { c[3].Base }, boundary, 9), digest);

                Globals.ValidatorAddress = _me.Address;
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("updateCasters", fn);
                Assert.Equal(new[] { c[4].Base }, (List<string>)args[0]);
                Assert.Equal(new[] { c[3].Base }, (List<string>)args[1]);
                var signers = ((List<byte[]>)args[3]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList();
                Assert.True(signers.Count(s => validators.Any(v => v.Base == s)) >= 2);
                Assert.True(signers.Count(s => c.Take(4).Any(k => k.Base == s)) >= 3);
                Assert.Equal(c[4].Base, ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(((List<byte[]>)args[4]).Single()), personalMessage: false)!.ToLowerInvariant());
            }
            finally
            {
                foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(r.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// The validator in turn asks the contract's members for their signatures all at once and goes on when those that
        /// have come meet both thresholds. Asked one after another, a member that took the request and never answered held
        /// the collection for its whole deadline, and the veto of a hostile removal waits behind the same collection.
        /// </summary>
        [Fact]
        public async Task AMemberThatTakesTheRequestAndNeverAnswers_DoesNotHoldTheCollection()
        {
            var casters = new[] { NewKey(), NewKey(), NewKey() };
            foreach (var c in casters)
                AccountData.GetAccounts().InsertSafe(new Account { Address = c.Address, PublicKey = c.Pub, PrivateKey = "0" + c.Key.secret.ToString("x") });
            var record = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = 0,
                Casters = casters.Select((c, i) => new CasterInfo { Address = c.Address, PeerIP = $"10.0.5.{i + 1}", PublicKey = c.Pub }).ToList(),
            };
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();

            var at = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded }.Select((v, i) => (v, ip: $"10.0.0.{i + 1}"))
                .Concat(casters.Select((c, i) => (v: c, ip: $"10.0.5.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var network = Net(at);
            network.Silent.Add("10.0.5.1");                                        // the first caster in the contract's order
            var sent = new List<(string Function, object[] Args)>();
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            var validators = new[] { _me, _seed2, _seed3, _gone };
            var digest = VbtcbTypedData.RemoveValidatorsDigest(new[] { _gone.Base }, Epoch, 7, 8453, Proxy);
            try
            {
                Contract(7, validators, casters);
                Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
                Globals.ValidatorAddress = _me.Address;

                var took = System.Diagnostics.Stopwatch.StartNew();
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                took.Stop();

                var (fn, args) = Assert.Single(sent);
                Assert.Equal("removeValidatorBatch", fn);
                var signers = ((List<byte[]>)args[2]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList();
                Assert.Equal(3, signers.Count(s => new[] { _me, _seed2, _seed3 }.Any(v => v.Base == s)));
                Assert.Equal(2, signers.Count(s => casters.Skip(1).Any(c => c.Base == s)));   // the two that answered: a majority of three
                Assert.Equal(5, signers.Count);                                              // and no more than the thresholds need
                Assert.True(took.Elapsed < VerifiedXCore.Utilities.NodeHttp.PeerReplyTimeout / 2, $"the collection took {took.Elapsed.TotalSeconds:F1} s");
            }
            finally
            {
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(record.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// A change this validator sent to Base is waited for by the clock. It was waited for 60 polls, each as long as
        /// the provider took to answer it, with the signer-set loop and its veto standing still meanwhile.
        /// </summary>
        [Fact]
        public async Task TheWaitForASentChange_EndsAtItsLimit_HoweverSlowlyEachPollIsAnswered()
        {
            Assert.Equal(TimeSpan.FromMinutes(3), BaseValidatorSyncService.ReceiptWait);

            // A provider that takes five seconds over every poll: the wait ends at the limit, not after the poll.
            var polls = 0;
            var took = System.Diagnostics.Stopwatch.StartNew();
            var none = await BaseValidatorSyncService.PollAsync<string>(async () => { polls++; await Task.Delay(5_000); return "late"; },
                TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(400));
            Assert.Null(none);
            Assert.Equal(1, polls);
            Assert.True(took.Elapsed < TimeSpan.FromSeconds(2), $"waited {took.Elapsed.TotalSeconds:F1} s");

            // One that has nothing yet is asked again, and its answer is returned when it comes.
            polls = 0;
            Assert.Equal("receipt", await BaseValidatorSyncService.PollAsync(() => Task.FromResult(++polls < 3 ? null : "receipt"),
                TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5)));
            Assert.Equal(3, polls);

            // One that never has it is asked until the limit and no longer.
            polls = 0;
            took.Restart();
            Assert.Null(await BaseValidatorSyncService.PollAsync(() => { polls++; return Task.FromResult<string?>(null); },
                TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(400)));
            Assert.InRange(polls, 2, 8);
            Assert.True(took.Elapsed < TimeSpan.FromSeconds(2));
        }

        private static async Task<(HttpStatusCode Code, JObject Body)> AskCasters(IEnumerable<string> add, IEnumerable<string> remove, long epoch, int nonce)
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            var ctx = await server.SendAsync(x =>
            {
                x.Request.Method = "POST";
                x.Request.Path = "/valapi/validator/SignValidatorUpdate";
                x.Request.ContentType = "application/json";
                x.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                {
                    Action = "CASTERS", TargetAddresses = add.ToArray(), RemoveAddresses = remove.ToArray(), VfxBlockHeight = epoch, AdminNonce = nonce.ToString(),
                })));
                x.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
            });
            using var reader = new StreamReader(ctx.Response.Body);
            var text = await reader.ReadToEndAsync();
            var json = text.Trim().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text;
            return ((HttpStatusCode)ctx.Response.StatusCode, JObject.Parse(json));
        }

        // ── From BaseCasterCatchUpHeight: the casters follow the committee after a day, the whole change at once ──────────

        private BaseSignerSetPolicy.CasterPlan Continuous(IEnumerable<IEnumerable<string>>? window, IEnumerable<string> contract) =>
            BaseSignerSetPolicy.ComputeCastersContinuous(Epoch, EpochHash, window, contract);

        private static List<string> Applied(IEnumerable<string> contract, BaseSignerSetPolicy.CasterPlan plan) =>
            contract.Select(a => a.ToLowerInvariant()).Except(plan.Remove).Concat(plan.Add).ToList();

        [Fact]
        public void FromTheCatchUpHeight_ACasterJoinsAfterADayIn_LeavesAfterADayOut_AndTheWholeChangeGoesAtOnce()
        {
            var c = Addresses(12, 'c').ToList();
            var abc = c.Take(3).ToList();
            var five = c.Take(5).ToList();

            // The committee grew from A,B,C to A..E a day ago: D and E join together, nobody leaves.
            var grown = Continuous(new[] { five }, abc);
            Assert.Equal(c.Skip(3).Take(2).OrderBy(a => BaseSignerSetPolicy.RankOf(EpochHash, a), StringComparer.Ordinal), grown.Add);
            Assert.Empty(grown.Remove);
            // A and B then left the committee and stayed out a day: both leave together; C, D, E remain.
            var shrunk = Continuous(new[] { c.Skip(2).Take(3) }, five);
            Assert.Equal(c.Take(2).OrderBy(a => BaseSignerSetPolicy.RankOf(EpochHash, a), StringComparer.Ordinal), shrunk.Remove);
            Assert.Empty(shrunk.Add);
            // Two in and two out in one change.
            var swap = Continuous(new[] { c.Skip(2).Take(5) }, five);
            Assert.Equal(new[] { c[5], c[6] }.OrderBy(a => a), swap.Add.OrderBy(a => a));
            Assert.Equal(new[] { c[0], c[1] }.OrderBy(a => a), swap.Remove.OrderBy(a => a));

            // In for part of the day only (out at some record of it): does not join. Out for part of it: stays.
            Assert.True(Continuous(new[] { c.Take(4), abc, c.Take(4) }, abc).Empty);
            Assert.True(Continuous(new[] { c.Take(4), new[] { c[0], c[1], c[3] }, c.Take(4) }, c.Take(4)).Empty);
            Assert.Equal(new[] { c[3] }, Continuous(new[] { abc, abc }, c.Take(4)).Remove);

            // A whole new committee: the casters kept always outnumber those added, so it takes three epochs, and the list
            // can sign at every step.
            var list = abc.ToList();
            var committee = c.Skip(3).Take(3).ToList();
            for (var step = 0; step < 3; step++)
            {
                var plan = Continuous(new[] { committee }, list);
                Assert.True(list.Count - plan.Remove.Count > plan.Add.Count, $"step {step}");
                list = Applied(list, plan);
            }
            Assert.Equal(committee.OrderBy(a => a), list.OrderBy(a => a));

            // Never below 3 by removals, never above 10; at 10 a newcomer comes in with the departed going out.
            Assert.True(Continuous(new[] { c.Take(2) }, abc).Empty);
            var full = Continuous(new[] { c.Take(5).Append(c[10]) }, c.Take(10));
            Assert.Equal(new[] { c[10] }, full.Add);
            Assert.Equal(c.Skip(5).Take(5).OrderBy(a => a), full.Remove.OrderBy(a => a));

            // Fewer than 3 casters on the contract: additions only, enough to reach 3. No window: no change.
            Assert.Equal(five.OrderBy(a => a), Continuous(new[] { five }, Array.Empty<string>()).Add.OrderBy(a => a));
            Assert.True(Continuous(new[] { c.Take(2) }, Array.Empty<string>()).Empty);
            var topUp = Continuous(new[] { c.Take(4) }, new[] { c[0], c[9] });
            Assert.Equal(new[] { c[1], c[2], c[3] }.OrderBy(a => a), topUp.Add.OrderBy(a => a));
            Assert.Empty(topUp.Remove);
            Assert.True(Continuous(null, abc).Empty);
            Assert.True(Continuous(Array.Empty<IEnumerable<string>>(), abc).Empty);
        }

        /// <summary>
        /// For any committees and any list: additions were in the committee for the whole day and are not on the list,
        /// removals were out of it for the whole day; the list stays 3 to 10 (removals alone never take it under 3), the
        /// casters kept outnumber those added, and the share of the list in the committee never falls. The order the
        /// addresses come in changes nothing.
        /// </summary>
        [Fact]
        public void FromTheCatchUpHeight_EveryChange_KeepsTheListAbleToSign()
        {
            var pool = Addresses(12, 'c').ToList();
            var rng = new Random(506);
            List<string> Pick(int n) => pool.OrderBy(_ => rng.Next()).Take(n).ToList();
            for (var i = 0; i < 3_000; i++)
            {
                var window = Enumerable.Range(0, rng.Next(1, 7)).Select(_ => Pick(rng.Next(3, 6))).ToList();
                var contract = Pick(rng.Next(0, 11));
                var plan = Continuous(window, contract);
                var why = $"case {i}: window [{string.Join(" | ", window.Select(w => string.Join(",", w)))}] contract [{string.Join(",", contract)}]";

                Assert.True(plan.Add.All(a => window.All(w => w.Contains(a)) && !contract.Contains(a)), why);
                Assert.True(plan.Remove.All(r => contract.Contains(r) && window.All(w => !w.Contains(r))), why);
                Assert.Equal(plan.Add.Count, plan.Add.Distinct().Count());
                Assert.Equal(plan.Remove.Count, plan.Remove.Distinct().Count());
                var kept = contract.Count - plan.Remove.Count;
                if (contract.Count < BaseSignerSetPolicy.MinCasters)
                    Assert.True(plan.Remove.Count == 0 && (plan.Empty || kept + plan.Add.Count >= BaseSignerSetPolicy.MinCasters), why);
                else
                {
                    Assert.True(kept >= BaseSignerSetPolicy.MinCasters, why);
                    Assert.True(kept > plan.Add.Count, why);
                    var inCommittee = contract.Count(window[^1].Contains);
                    Assert.True((long)(inCommittee + plan.Add.Count) * contract.Count >= (long)inCommittee * (kept + plan.Add.Count), why);
                }
                Assert.True(kept + plan.Add.Count <= BaseSignerSetPolicy.MaxCasters, why);

                var shuffled = Continuous(window.AsEnumerable().Reverse().Select(w => w.OrderBy(_ => rng.Next()).ToList()).ToList(), contract.OrderBy(_ => rng.Next()).ToList());
                Assert.Equal(plan.Add, shuffled.Add);
                Assert.Equal(plan.Remove, shuffled.Remove);
            }
        }

        /// <summary>
        /// The rule from the height, through the validator API and the loop as they run. The committee grew from A,B,C to
        /// A..E a day and some ago; the contract still lists A,B,C. One updateCasters seats D and E, each by its own
        /// signature, on 2/3 of the validators and a majority of the casters; a node on the old rule refuses that change,
        /// and after part of it went through nothing more is sent in the epoch.
        /// </summary>
        [Fact]
        public async Task FromTheCatchUpHeight_TheCommitteesNewcomers_AreSeatedTogether_OnceAnEpoch()
        {
            const long boundary = 4 * BaseSignerSetPolicy.EpochBlocks;
            var c = Enumerable.Range(0, 5).Select(_ => NewKey()).ToArray();
            foreach (var k in c)
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            CasterMembershipRecord Record(long seq, long from, params int[] members) => new()
            {
                RecordSeq = seq, EffectiveFromHeight = from,
                Casters = members.Select(i => new CasterInfo { Address = c[i].Address, PeerIP = $"10.0.5.{i + 1}", PublicKey = c[i].Pub }).ToList(),
            };
            var records = new[] { Record(1, 0, 0, 1, 2), Record(2, boundary - BaseSignerSetPolicy.CasterStableBlocks - 10, 0, 1, 2, 3, 4) };
            foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(r.RecordSeq, r);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = boundary, Hash = $"b{boundary}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });

            var validators = new[] { _me, _seed2, _seed3 };
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = boundary - 100, Hash = $"r{boundary}-{Guid.NewGuid():N}",
                Transactions = validators.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"rc{i}",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.0.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            var at = validators.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).Concat(c.Select((k, i) => (v: k, ip: $"10.0.5.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var priorFactory = Globals.HttpClientFactory;
            var priorGate = Globals.BaseCasterCatchUpHeight;
            Globals.HttpClientFactory = Net(at);
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = boundary + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            try
            {
                Contract(9, validators, c.Take(3).ToArray());
                var seed = VrfSeed.SeedMaterialAt(boundary)!;
                var newcomers = new[] { c[3].Base, c[4].Base }.OrderBy(a => BaseSignerSetPolicy.RankOf(seed, a), StringComparer.Ordinal).ToArray();
                var digest = VbtcbTypedData.UpdateCastersDigest(newcomers, Array.Empty<string>(), boundary, 9, 8453, Proxy);

                // A node on the old rule (in at three boundaries, one a day) sees nobody to seat yet, and refuses.
                Globals.BaseCasterCatchUpHeight = long.MaxValue;
                Assert.Contains("Not the caster change", Refusal(await AskCasters(newcomers, Array.Empty<string>(), boundary, 9)));
                Globals.BaseCasterCatchUpHeight = boundary;
                Globals.ValidatorAddress = c[0].Address;
                SignedBy(c[0], await AskCasters(newcomers, Array.Empty<string>(), boundary, 9), digest);

                Globals.ValidatorAddress = _me.Address;
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("updateCasters", fn);
                Assert.Equal(newcomers, (List<string>)args[0]);
                Assert.Empty((List<string>)args[1]);
                var signers = ((List<byte[]>)args[3]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList();
                Assert.True(signers.Count(s => validators.Any(v => v.Base == s)) >= 2);
                Assert.True(signers.Count(s => c.Take(3).Any(k => k.Base == s)) >= 2);
                Assert.Equal(newcomers, ((List<byte[]>)args[4]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()));

                // Only the first newcomer landed: the second waits for the next boundary, from this node's loop and route alike.
                sent.Clear();
                Contract(10, validators, c.Take(3).Append(c.Single(k => k.Base == newcomers[0])).ToArray());
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                Assert.DoesNotContain(sent, s => s.Function == "updateCasters");
                Assert.Contains("already signed a caster change", Refusal(await AskCasters(new[] { newcomers[1] }, Array.Empty<string>(), boundary, 10)));
            }
            finally
            {
                foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(r.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
                Globals.BaseCasterCatchUpHeight = priorGate;
            }
        }

        /// <summary>
        /// The day a caster must be in, or out, is every record that governed it: from the one in force at its first block
        /// to the one at the boundary. A record of it missing from this node changes nothing.
        /// </summary>
        [Fact]
        public void TheCatchUpWindow_IsEveryRecordOfTheDay_AndAMissingOneChangesNothing()
        {
            const long boundary = 5 * BaseSignerSetPolicy.EpochBlocks;
            var c = Enumerable.Range(0, 5).Select(_ => NewKey()).ToArray();
            CasterMembershipRecord Record(long seq, long from, params int[] members) => new()
            {
                RecordSeq = seq, EffectiveFromHeight = from,
                Casters = members.Select(i => new CasterInfo { Address = c[i].Address, PeerIP = $"10.0.6.{i + 1}", PublicKey = c[i].Pub }).ToList(),
            };
            var col = DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership");
            var records = new[]
            {
                Record(1, 0, 0, 1, 2, 3),                                                          // before the day: c[3] in
                Record(2, boundary - BaseSignerSetPolicy.CasterStableBlocks + 50, 0, 1, 2, 3, 4),   // c[4] joins during the day
                Record(3, boundary - 100, 0, 1, 2, 4),                                             // c[3] leaves during the day
            };
            foreach (var r in records) col.Upsert(r.RecordSeq, r);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = boundary, Hash = $"w{boundary}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            var priorGate = Globals.BaseCasterCatchUpHeight;
            try
            {
                var window = BaseSignerSetPolicy.CasterWindow(boundary)!;
                Assert.Equal(3, window.Count);
                Assert.Equal(new[] { c[0], c[1], c[2], c[4] }.Select(k => k.Base), window[2].Select(a => a.ToLowerInvariant()));

                // c[4] was not in the whole day and c[3] not out of it: nothing changes on a contract listing c[0..3].
                var listed = c.Take(4).Select(k => k.Base).ToList();
                Globals.BaseCasterCatchUpHeight = boundary;
                Assert.True(BaseSignerSetPolicy.CastersForEpoch(boundary, listed)!.Empty);
                // The next record of the day missing from this node: no window, and no change.
                col.Delete(2L);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                Assert.Null(BaseSignerSetPolicy.CasterWindow(boundary));
                Assert.True(BaseSignerSetPolicy.CastersForEpoch(boundary, listed)!.Empty);
            }
            finally
            {
                foreach (var r in records) col.Delete(r.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                Globals.BaseCasterCatchUpHeight = priorGate;
            }
        }

        /// <summary>
        /// The day's committees are the ones that governed its blocks, by the rule a certificate is judged by
        /// (CasterMembershipStore.GetForHeight): an election takes effect at once over a change still waiting to start, and
        /// that change never governs a block. Here a demotion of c[3] was signed for a dozen blocks ahead, and an election
        /// keeping c[3] took effect first; c[3] and c[4] were in every committee that governed the day, and both are seated.
        /// </summary>
        [Fact]
        public async Task FromTheCatchUpHeight_AChangeAnElectionOvertook_IsNotPartOfTheDay()
        {
            const long boundary = 4 * BaseSignerSetPolicy.EpochBlocks;
            var c = Enumerable.Range(0, 5).Select(_ => NewKey()).ToArray();
            foreach (var k in c)
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            CasterMembershipRecord Record(long seq, long from, string change, params int[] members) => new()
            {
                RecordSeq = seq, EffectiveFromHeight = from, ChangeType = change,
                Casters = members.Select(i => new CasterInfo { Address = c[i].Address, PeerIP = $"10.0.7.{i + 1}", PublicKey = c[i].Pub }).ToList(),
            };
            const long stall = boundary - 500;
            var records = new[]
            {
                Record(1, 0, "Promotion", 0, 1, 2, 3, 4),
                Record(2, stall + 12, "Demotion", 0, 1, 2, 4),                                   // signed for 12 blocks ahead
                Record(3, stall + 1, VerifiedXCore.Services.VreeElection.EmergencyElectionChangeType, 0, 1, 2, 3, 4),   // in force at once
            };
            var col = DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership");
            foreach (var r in records) col.Upsert(r.RecordSeq, r);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            // The store's own rule: the demotion governs no height of the day.
            Assert.DoesNotContain(Enumerable.Range(0, (int)BaseSignerSetPolicy.CasterStableBlocks + 1),
                d => VerifiedXCore.Services.CasterMembershipStore.GetForHeight(boundary - d)!.RecordSeq == 2);
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = boundary, Hash = $"e{boundary}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });

            var validators = new[] { _me, _seed2, _seed3 };
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = boundary - 100, Hash = $"re{boundary}-{Guid.NewGuid():N}",
                Transactions = validators.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"re{i}",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.0.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            var at = validators.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).Concat(c.Select((k, i) => (v: k, ip: $"10.0.7.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var priorFactory = Globals.HttpClientFactory;
            var priorGate = Globals.BaseCasterCatchUpHeight;
            Globals.HttpClientFactory = Net(at);
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = boundary + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            Globals.BaseCasterCatchUpHeight = boundary;
            try
            {
                Contract(9, validators, c.Take(3).ToArray());
                var seed = VrfSeed.SeedMaterialAt(boundary)!;
                var newcomers = new[] { c[3].Base, c[4].Base }.OrderBy(a => BaseSignerSetPolicy.RankOf(seed, a), StringComparer.Ordinal).ToArray();
                var digest = VbtcbTypedData.UpdateCastersDigest(newcomers, Array.Empty<string>(), boundary, 9, 8453, Proxy);

                Globals.ValidatorAddress = c[0].Address;
                SignedBy(c[0], await AskCasters(newcomers, Array.Empty<string>(), boundary, 9), digest);
                Globals.ValidatorAddress = _me.Address;
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("updateCasters", fn);
                Assert.Equal(newcomers, (List<string>)args[0]);
                Assert.Empty((List<string>)args[1]);
            }
            finally
            {
                foreach (var r in records) col.Delete(r.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
                Globals.BaseCasterCatchUpHeight = priorGate;
            }
        }

        /// <summary>
        /// Fewer than a third of the validators leave in one epoch through the loop as it runs, not only in one batch: once
        /// a removal went through, the loop computes the next batch against the smaller set but nobody signs it until the
        /// next boundary.
        /// </summary>
        [Fact]
        public async Task OneRemovalAnEpoch_TheLoopDoesNotRemoveAgainAgainstTheSmallerSet()
        {
            var (s1, s2) = (NewKey(), NewKey());                                // on the contract, never seen on VFX
            var validators = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded, s1, s2 };   // 8: two may leave an epoch
            var at = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded }.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).ToDictionary(x => x.ip, x => x.v);
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = Net(at);
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            var casters = new[] { _me, _seed2, _seed3 };
            try
            {
                Contract(11, validators, casters);
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("removeValidatorBatch", fn);
                var removed = (List<string>)args[0];
                Assert.Equal(2, removed.Count);                                   // of the three that should go

                // It went through. Against the six left the rule would remove the third now; it waits for the next epoch.
                sent.Clear();
                var left = validators.Where(v => !removed.Contains(v.Base)).ToArray();
                var third = BaseSignerSetPolicy.ForEpoch(Epoch, left.Select(v => v.Base))!.Removes;
                Assert.Single(third);
                Contract(12, left, casters);
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                Assert.Empty(sent);
                Globals.ValidatorAddress = _seed2.Address;
                Assert.Contains("already signed a removal", Refusal(await Ask("REMOVE", third, Epoch, 12)));
            }
            finally
            {
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// A caster due to join that does not answer is left out: it holds back neither the validators' change nor the
        /// removal of a caster that left the committee, and joins at a later epoch once it signs its seat.
        /// </summary>
        [Fact]
        public async Task ACasterThatDoesNotAnswer_IsLeftOut_AndHoldsNothingBack()
        {
            const long boundary = 4 * BaseSignerSetPolicy.EpochBlocks;
            var c = Enumerable.Range(0, 5).Select(_ => NewKey()).ToArray();               // c[3] left the committee, c[4] joined and is down
            foreach (var k in c)
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            CasterMembershipRecord Record(long seq, long from, params int[] members) => new()
            {
                RecordSeq = seq, EffectiveFromHeight = from,
                Casters = members.Select(i => new CasterInfo { Address = c[i].Address, PeerIP = $"10.0.4.{i + 1}", PublicKey = c[i].Pub }).ToList(),
            };
            var records = new[] { Record(1, 0, 0, 1, 2, 3), Record(2, boundary - 2 * BaseSignerSetPolicy.EpochBlocks - 10, 0, 1, 2, 4) };
            foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(r.RecordSeq, r);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = boundary, Hash = $"b{boundary}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            var validators = new[] { _me, _seed2, _seed3 };
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = boundary - 100, Hash = $"r{boundary}-{Guid.NewGuid():N}",
                Transactions = validators.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"rd{i}",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.0.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });

            var at = validators.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).Concat(c.Take(4).Select((k, i) => (v: k, ip: $"10.0.4.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = Net(at);                      // c[4] cannot be reached
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = boundary + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            try
            {
                // Only c[4] is due to join, and it does not answer: the validator that left VFX is removed all the same.
                Contract(9, validators.Append(_gone).ToArray(), c.Take(3).ToArray());
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("removeValidatorBatch", fn);
                Assert.Equal(new[] { _gone.Base }, (List<string>)args[0]);

                // A swap whose newcomer does not answer still removes the caster that left the committee.
                sent.Clear();
                Contract(10, validators, c.Take(4).ToArray());
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                (fn, args) = Assert.Single(sent);
                Assert.Equal("updateCasters", fn);
                Assert.Empty((List<string>)args[0]);
                Assert.Equal(new[] { c[3].Base }, (List<string>)args[1]);

                // Once c[4] answers, a member asking for the change without it is refused: c[4] signs its own seat when this
                // node asks it, so it is not absent.
                at["10.0.4.5"] = c[4];
                BaseValidatorSyncService.ForgetLeftOutAnswers();
                var withoutIt = BaseValidatorSyncService.SignedRequest("CASTERS", Array.Empty<string>(), new[] { c[3].Base }, boundary, "10");
                var (ok, why) = await BaseValidatorSyncService.AuthorizeAsync(withoutIt);
                Assert.Null(ok);
                Assert.StartsWith(BaseValidatorSyncService.LeftOutSignsReason, why);
            }
            finally
            {
                foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(r.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// A signature is kept only in the form the contract counts and the node sends as it stands (65 bytes of hex, v of 27
        /// or 28, s in the lower half). A validator due to join, or a member, that answers in any other form is treated as
        /// one that did not answer: the other newcomer gets its seat this epoch, signed for by the other members.
        /// </summary>
        [Theory]
        [MemberData(nameof(VbtcbSignatureForms.NotCounted), MemberType = typeof(VbtcbSignatureForms))]
        public async Task ASignatureInAFormTheContractDoesNotCount_IsNotKept_AndTheAdditionGoesOutWithTheOthers(string form)
        {
            var (seed4, seed5) = (NewKey(), NewKey());                           // five on the contract: room for two newcomers
            foreach (var v in new[] { seed4, seed5 })
            {
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            }
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = Epoch - 50, Hash = $"more-{Guid.NewGuid():N}",
                Transactions = new[] { seed4, seed5 }.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rm" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.0.{i + 7}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            VBTCValidatorRegistry.InvalidateCache();

            var seated = new[] { _me, _seed2, _seed3, seed4, seed5 };
            var at = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded, seed4, seed5 }.Select((v, i) => (v, i)).ToDictionary(x => $"10.0.0.{x.i + 1}", x => x.v);
            var network = Net(at);
            var sent = new List<(string Function, object[] Args)>();
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            try
            {
                Contract(8, seated);
                var adds = BaseSignerSetPolicy.ForEpoch(Epoch, seated.Select(v => v.Base))!.Adds;
                Assert.Equal(new[] { _new1.Base, _new2.Base }.OrderBy(a => a), adds.OrderBy(a => a));
                var (other, joining) = adds[0] == _new1.Base ? (_new1, _new2) : (_new2, _new1);
                network.Reencode[at.Single(x => x.Value == other).Key] = form;    // the first newcomer in the plan's order
                network.Reencode[at.Single(x => x.Value == _seed2).Key] = form;   // and a member asked before the threshold is met

                await Settled(BaseValidatorSyncService.SyncOnceAsync());

                var (fn, args) = Assert.Single(sent);
                Assert.Equal("addValidatorBatch", fn);
                Assert.Equal(new[] { joining.Base }, (List<string>)args[0]);
                var digest = VbtcbTypedData.AddValidatorsDigest(new[] { joining.Base }, Epoch, 8, 8453, Proxy);
                string SignerOf(byte[] signature)
                {
                    Assert.True(VbtcbSignatureForms.Counted(signature));
                    return ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(signature), personalMessage: false)!.ToLowerInvariant();
                }
                var members = ((List<byte[]>)args[2]).Select(SignerOf).ToList();
                Assert.Equal(new[] { _me, _seed3, seed4, seed5 }.Select(v => v.Base).OrderBy(a => a), members.OrderBy(a => a));   // 4 of 5, as the contract requires
                Assert.Equal(joining.Base, SignerOf(Assert.Single((List<byte[]>)args[3])));

                // In the form the contract counts, the same two are kept: both newcomers join in one batch.
                sent.Clear();
                network.Reencode.Clear();
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                (fn, args) = Assert.Single(sent);
                Assert.Equal("addValidatorBatch", fn);
                Assert.Equal(adds, (List<string>)args[0]);
            }
            finally
            {
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// A caster due to join that signs its seat in a form the contract does not count is left out like one that does
        /// not answer: it holds back neither the validators' change nor the removal of a caster that left the committee.
        /// </summary>
        [Theory]
        [MemberData(nameof(VbtcbSignatureForms.NotCounted), MemberType = typeof(VbtcbSignatureForms))]
        public async Task ACasterWhoseSeatSignatureTheContractDoesNotCount_IsLeftOut_AndHoldsNothingBack(string form)
        {
            const long boundary = 4 * BaseSignerSetPolicy.EpochBlocks;
            var c = Enumerable.Range(0, 5).Select(_ => NewKey()).ToArray();               // c[3] left the committee, c[4] joined
            foreach (var k in c)
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            CasterMembershipRecord Record(long seq, long from, params int[] members) => new()
            {
                RecordSeq = seq, EffectiveFromHeight = from,
                Casters = members.Select(i => new CasterInfo { Address = c[i].Address, PeerIP = $"10.0.4.{i + 1}", PublicKey = c[i].Pub }).ToList(),
            };
            var records = new[] { Record(1, 0, 0, 1, 2, 3), Record(2, boundary - 2 * BaseSignerSetPolicy.EpochBlocks - 10, 0, 1, 2, 4) };
            foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(r.RecordSeq, r);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = boundary, Hash = $"b{boundary}-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            var validators = new[] { _me, _seed2, _seed3 };
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = boundary - 100, Hash = $"r{boundary}-{Guid.NewGuid():N}",
                Transactions = validators.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"rf{i}",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.0.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });

            var at = validators.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).Concat(c.Select((k, i) => (v: k, ip: $"10.0.4.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var network = Net(at);
            network.Reencode["10.0.4.5"] = form;                                  // c[4] answers, in a form the contract does not count
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = network;
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = boundary + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            try
            {
                // Only c[4] is due to join: the validator that left VFX is removed all the same.
                Contract(9, validators.Append(_gone).ToArray(), c.Take(3).ToArray());
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("removeValidatorBatch", fn);
                Assert.Equal(new[] { _gone.Base }, (List<string>)args[0]);

                // A swap whose newcomer is left out still removes the caster that left the committee.
                sent.Clear();
                Contract(10, validators, c.Take(4).ToArray());
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                (fn, args) = Assert.Single(sent);
                Assert.Equal("updateCasters", fn);
                Assert.Empty((List<string>)args[0]);
                Assert.Equal(new[] { c[3].Base }, (List<string>)args[1]);
                Assert.All((List<byte[]>)args[3], signature => Assert.True(VbtcbSignatureForms.Counted(signature)));
            }
            finally
            {
                foreach (var r in records) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(r.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// The eta of a removal proposed at most ten minutes before <paramref name="at"/> under the contract's least delay: the
        /// first member's turn has come at <paramref name="at"/>, and every member's a day later.
        /// </summary>
        private static System.Numerics.BigInteger EtaOfAProposalAt(DateTime at) =>
            new((long)(at - DateTime.UnixEpoch).TotalSeconds + BaseRemovalProposal.MinDelaySeconds - Random.Shared.Next(0, 599));

        /// <summary>
        /// A pending removal that names a live member (a caster still in the committee, a validator still seen) is vetoed by
        /// the members themselves: each signs CancelPending only when it sees that itself, and the member in turn sends it
        /// once either group's blocking minority signed. One that only clears members gone dark is left to run.
        /// </summary>
        [Fact]
        public async Task APendingRemovalOfALiveMember_IsCancelledByTheMembers_OneThatClearsTheDarkIsNot()
        {
            var casters = new[] { NewKey(), NewKey(), NewKey() };
            foreach (var k in casters)
                AccountData.GetAccounts().InsertSafe(new Account { Address = k.Address, PublicKey = k.Pub, PrivateKey = "0" + k.Key.secret.ToString("x") });
            var record = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = 0,
                Casters = casters.Select((k, i) => new CasterInfo { Address = k.Address, PeerIP = $"10.0.5.{i + 1}", PublicKey = k.Pub }).ToList(),
            };
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            var validators = new[] { _me, _seed2, _seed3 };
            var at = validators.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).Concat(casters.Select((k, i) => (v: k, ip: $"10.0.5.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            var priorFactory = Globals.HttpClientFactory;
            var network = Net(at);
            Globals.HttpClientFactory = network;
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, a) => { sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            var t0 = DateTime.UtcNow;
            BaseValidatorSyncService.Clock = () => t0;
            var dark = NewKey();
            BaseBridgeService.PendingRemoval Pending(IEnumerable<string> v, IEnumerable<string> c) =>
                new(v.ToList(), c.ToList(), EtaOfAProposalAt(t0));
            async Task Watch()                                                    // as the loop runs it: before and after every turn came
            {
                BaseValidatorSyncService.Clock = () => t0;
                await Settled(BaseValidatorSyncService.CancelHostileRemovalAsync());
                BaseValidatorSyncService.Clock = () => t0.AddDays(1);
                if (sent.Count == 0) await Settled(BaseValidatorSyncService.CancelHostileRemovalAsync());
            }
            try
            {
                Contract(13, validators, casters);
                var cancelDigest = VbtcbTypedData.CancelPendingDigest(13, 8453, Proxy);

                // Two of the three casters, still in the committee, named by a pending removal: vetoed.
                var hostile = Pending(Array.Empty<string>(), casters.Take(2).Select(k => k.Base));
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(hostile);
                SignedBy(_me, await Ask("CANCEL", Array.Empty<string>(), Epoch, 13), cancelDigest);
                Globals.ValidatorAddress = _new1.Address;
                Assert.Contains("Only a validator or caster on the contract", Refusal(await Ask("CANCEL", Array.Empty<string>(), Epoch, 13)));
                Globals.ValidatorAddress = _me.Address;
                network.Down.UnionWith(new[] { "10.0.0.2", "10.0.0.3" });        // the other validators knocked offline: the casters' veto alone
                await Watch();
                network.Down.Clear();
                // This contract gives its pending removal no nonce (an earlier one than V5): the veto is cancelPending, as before.
                Assert.False(BaseValidatorSyncService.VetoNamesItsKinds(hostile));
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("cancelPending", fn);
                Assert.Single(args);
                var signers = ((List<byte[]>)args[0]).Select(b => ValidatorEthKeyService.RecoverSigner(cancelDigest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList();
                Assert.True(signers.Count(s => casters.Any(k => k.Base == s)) >= 2);

                // A validator still seen on VFX, named alone: vetoed too.
                sent.Clear();
                Contract(14, validators, casters);
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(Pending(new[] { _seed2.Base }, Array.Empty<string>()));
                SignedBy(_me, await Ask("CANCEL", Array.Empty<string>(), Epoch, 14), VbtcbTypedData.CancelPendingDigest(14, 8453, Proxy));

                // Members gone dark (a caster out of the committee, a validator never seen): nobody vetoes.
                Contract(15, validators, casters);
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(Pending(new[] { _gone.Base }, new[] { dark.Base }));
                Assert.Contains("No pending removal names", Refusal(await Ask("CANCEL", Array.Empty<string>(), Epoch, 15)));
                await Watch();
                Assert.Empty(sent);

                // V5: a replacement of a dark caster that seats a key outside the committee is vetoed; one that seats a
                // committee member is not.
                var stranger = NewKey();
                Contract(16, validators, casters);
                // One pending removal, read alike every time (each Pending() has an eta of its own, and the members' turns are drawn from it).
                var seatsAStranger = Pending(Array.Empty<string>(), new[] { dark.Base }) with { Nonce = 7, CasterAdds = new[] { stranger.Base } };
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(seatsAStranger);
                // On a V5 contract the veto names what it cancels: the removal alone, so an upgrade pending beside it stays.
                var kindsDigest = VbtcbTypedData.CancelPendingKindsDigest(VbtcbTypedData.PendingRemoval, 16, 8453, Proxy);
                Assert.NotEqual(Convert.ToHexString(VbtcbTypedData.CancelPendingDigest(16, 8453, Proxy)), Convert.ToHexString(kindsDigest));
                SignedBy(_me, await Ask("CANCEL", Array.Empty<string>(), Epoch, 16), kindsDigest);
                sent.Clear();
                await Watch();
                var (kindsFn, kindsArgs) = Assert.Single(sent);
                Assert.Equal("cancelPendingKinds", kindsFn);
                Assert.Equal(2, kindsArgs.Length);
                Assert.Equal(new System.Numerics.BigInteger(4), (System.Numerics.BigInteger)kindsArgs[0]);                 // PENDING_REMOVAL, and no other kind
                Assert.Equal(VbtcbTypedData.PendingRemoval, (int)(System.Numerics.BigInteger)kindsArgs[0]);
                var kindsSigners = ((List<byte[]>)kindsArgs[1]).Select(b => ValidatorEthKeyService.RecoverSigner(kindsDigest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList();
                Assert.True(kindsSigners.Count >= 2);
                Assert.All(kindsSigners, signer => Assert.Contains(validators.Concat(casters), k => k.Base == signer));   // every signature is a member's, over the kinds message
                sent.Clear();
                Contract(17, validators, casters);
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    Pending(Array.Empty<string>(), new[] { dark.Base }) with { Nonce = 7, CasterAdds = new[] { casters[0].Base } });
                Assert.Contains("No pending removal names", Refusal(await Ask("CANCEL", Array.Empty<string>(), Epoch, 17)));

                // A removal proposed before V5 (nonce 0) is never executed by V5: not vetoed, even when it names a live caster.
                Contract(18, validators, casters);
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    Pending(Array.Empty<string>(), casters.Take(2).Select(k => k.Base)) with { Nonce = 0 });
                Assert.Contains("No pending removal names", Refusal(await Ask("CANCEL", Array.Empty<string>(), Epoch, 18)));
                await Watch();
                Assert.Empty(sent);
            }
            finally
            {
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(record.RecordSeq);
                VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>The operator's own request for a signature on a contract change, through the validator API from loopback.</summary>
        private static async Task<(HttpStatusCode Code, JObject Body)> OperatorSign(object request, string from = "127.0.0.1")
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            var ctx = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = "/valapi/validator/SignBaseAdminAction";
                c.Request.Headers[VerifiedXCore.Utilities.OperatorRoutes.TokenHeader] = VerifiedXCore.Utilities.OperatorRoutes.Token;
                c.Request.ContentType = "application/json";
                c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(request)));
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
            });
            using var reader = new StreamReader(ctx.Response.Body);
            var text = await reader.ReadToEndAsync();
            var json = text.Trim().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text;
            return ((HttpStatusCode)ctx.Response.StatusCode, JObject.Parse(json));
        }

        private static Transaction Lifecycle(TransactionType type, V v, string ip, bool s3c = false) => new()
        {
            TransactionType = type, FromAddress = v.Address, ToAddress = v.Address, Hash = $"{type}-{v.Address}",
            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = ip, FrostPublicKey = v.Pub, IsS3C = s3c }),
        };

        /// <summary>
        /// One rule says whether a validator named by a removal proposal is live, for the operator's signature on the
        /// proposal and for the members' veto of it: a node never cancels a proposal it signs at the same tip. Every
        /// combination of when the validator was last seen (counted back from the tip, around both the registry's 1,000
        /// blocks and the removal rule's own window, on either side of the epoch boundary), whether it holds the validator
        /// balance, whether it is S3C and whether it exited is asked both ways.
        /// </summary>
        [Fact]
        public async Task WhateverTheOperatorSignsARemovalProposalFor_TheSameNodeDoesNotVeto_AndTheReverse()
        {
            const long boundary = 5 * BaseSignerSetPolicy.EpochBlocks;
            const long tip = boundary + 3_000;
            const int window = BaseSignerSetPolicy.RemovalLiveBlocks;
            var blocks = new Dictionary<long, List<Transaction>>();
            void At(long height, Transaction tx) { if (!blocks.TryGetValue(height, out var txs)) blocks[height] = txs = new List<Transaction>(); txs.Add(tx); }

            // This node and the two other members, heard from just now.
            var members = new[] { _me, _seed2, _seed3 };
            for (var i = 0; i < members.Length; i++) At(tip - 10, Lifecycle(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, members[i], $"10.0.0.{i + 1}"));

            var cells = new List<(V Key, string What, bool Live)>();
            var lastSeen = new long?[] { null, 0, 500, 999, 1_001, 2_999, 3_001, 10_000, window - 1, window, window + 1, 3_000 + window - 1, 3_000 + window + 1, 25_000 };
            foreach (var seen in lastSeen)
                foreach (var funded in new[] { true, false })
                    foreach (var s3c in new[] { false, true })
                        foreach (var exited in new[] { false, true })
                        {
                            if (seen == null && (s3c || exited)) continue;         // never registered: nothing to mark
                            if (exited && (seen < 100 || !funded || s3c)) continue; // the exit follows 100 blocks after; one that is otherwise live
                            var key = NewKey();
                            if (funded) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key.Address, Balance = 5_000M, Nonce = 0 });
                            if (seen is long ago)
                            {
                                At(tip - ago, Lifecycle(TransactionType.VBTC_V2_VALIDATOR_REGISTER, key, "10.0.9.9", s3c));
                                if (exited) At(tip - ago + 100, Lifecycle(TransactionType.VBTC_V2_VALIDATOR_EXIT, key, "10.0.9.9", s3c));
                            }
                            cells.Add((key, $"last seen {(seen is long n ? $"{n} blocks back" : "never")}, {(funded ? "funded" : "not funded")}{(s3c ? ", S3C" : "")}{(exited ? ", exited" : "")}",
                                seen is long back && back <= window && funded && !s3c && !exited));
                        }
            foreach (var (height, txs) in blocks)
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = height, Hash = $"b{height}-{Guid.NewGuid():N}", Transactions = txs });
            if (!blocks.ContainsKey(tip)) BlockchainData.GetBlocks().InsertSafe(new Block { Height = tip, Hash = $"tip-{Guid.NewGuid():N}", Transactions = new List<Transaction>() });
            Globals.LastBlock = new Block { Height = tip, Timestamp = TimeUtil.GetTime() };
            VBTCValidatorRegistry.InvalidateCache();

            Contract(21, members.Concat(cells.Select(c => c.Key)).ToArray(), members);
            foreach (var (key, what, live) in cells)
            {
                var (signCode, signBody) = await OperatorSign(new { Action = "PROPOSE_REMOVAL", Validators = new[] { key.Base }, VfxBlockHeight = tip });
                var signed = signCode == HttpStatusCode.OK && signBody.Value<bool>("Success");
                if (!signed) Assert.Contains("still a registered vBTC validator", signBody.Value<string>("Error"));

                BaseValidatorSyncService.PendingCache = null;                      // another proposal is pending now
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    new BaseBridgeService.PendingRemoval(new[] { key.Base }, Array.Empty<string>(), 1_900_000_000));
                var veto = await Ask("CANCEL", Array.Empty<string>(), boundary, 21);
                var vetoed = veto.Code == HttpStatusCode.OK;
                if (!vetoed) Assert.Contains("No pending removal names", Refusal(veto));

                Assert.True(signed != vetoed, $"A validator {what}: the operator's signature {(signed ? "given" : "refused")}, the veto {(vetoed ? "given" : "refused")}.");
                Assert.True(live == vetoed, $"A validator {what} is {(live ? "" : "not ")}live for a removal.");
            }

            // The loop that sends the veto judges the same way: a validator seen since the registry's 1,000 blocks ran out is
            // vetoed for (and not signed for above); one last seen before the removal rule's window, or without the
            // balance, is left to be removed.
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = Net(members.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).ToDictionary(x => x.ip, x => x.v));
            var sent = new List<string>();
            BaseValidatorSyncService.SubmitForTests = (f, _) => { sent.Add(f); return Task.FromResult<string?>("0xtx"); };
            var t0 = DateTime.UtcNow;
            try
            {
                async Task<List<string>> LoopFor(string what)
                {
                    var key = cells.Single(c => c.What == what).Key;
                    sent.Clear();
                    Contract(22, members.Append(key).ToArray(), members);
                    var pending = new BaseBridgeService.PendingRemoval(new[] { key.Base }, Array.Empty<string>(), EtaOfAProposalAt(t0));
                    BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(pending);
                    BaseValidatorSyncService.Clock = () => t0;
                    await Settled(BaseValidatorSyncService.CancelHostileRemovalAsync());
                    BaseValidatorSyncService.Clock = () => t0.AddDays(1);        // every member's turn has come
                    if (sent.Count == 0) await Settled(BaseValidatorSyncService.CancelHostileRemovalAsync());
                    return sent.ToList();
                }
                Assert.Equal(new[] { "cancelPending" }, await LoopFor("last seen 10000 blocks back, funded"));
                Assert.Empty(await LoopFor($"last seen {3_000 + window - 1} blocks back, funded"));   // inside the window of the boundary, not of the tip
                Assert.Empty(await LoopFor("last seen 500 blocks back, not funded"));
            }
            finally
            {
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// The operator's desk for a test of named removals: the contract holds this node, two more members and a
        /// validator that is registered, funded and seen on VFX (the one named); the other members' nodes answer over the
        /// network; what the veto loop sends is kept; and an attempt to find which admin nonce a pending removal was
        /// proposed under (its RemovalProposed event, BaseRemovalProposal) finds it only for the removals a test says it
        /// can. The read of Base itself is tested in BaseRemovalProposalReadTests.
        /// </summary>
        private sealed class NamedRemovals : IDisposable
        {
            private readonly BaseSignerSetTests _t;
            private readonly System.Net.Http.IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
            private readonly (string, string, string) _priorProviders = (BaseBridgeService.BaseRpcUrl, BaseBridgeService.BaseRpcUrl2, BaseBridgeService.BaseRpcUrl3);
            private readonly DateTime _t0 = DateTime.UtcNow;
            private readonly Dictionary<string, int> _proposedUnder = new();
            private readonly List<string> _sent = new();
            public readonly V[] Members, OnContract;
            public readonly string[] Targets;
            public readonly BaseBridgeService.PendingRemoval Nothing = new(Array.Empty<string>(), Array.Empty<string>(), 0);
            /// <summary>How many attempts were made to find a removal's proposing nonce on Base.</summary>
            public int EventReads;

            public NamedRemovals(BaseSignerSetTests t)
            {
                _t = t;
                Members = new[] { t._me, t._seed2, t._seed3 };
                OnContract = Members.Append(t._new1).ToArray();
                Targets = new[] { t._new1.Base };
                Globals.HttpClientFactory = Net(OnContract.Select((v, i) => (v, ip: $"10.0.0.{i + 1}")).ToDictionary(x => x.ip, x => x.v));
                BaseValidatorSyncService.SubmitForTests = (f, _) => { _sent.Add(f); return Task.FromResult<string?>("0xtx"); };
                BaseRemovalProposal.ForgetForTests();
                BaseRemovalProposal.AttemptForTests = pending =>
                {
                    EventReads++;
                    return Task.FromResult(_proposedUnder.TryGetValue(Key(pending), out var nonce) ? new System.Numerics.BigInteger(nonce) : (System.Numerics.BigInteger?)null);
                };
            }

            public void Dispose()
            {
                BaseRemovalProposal.AttemptForTests = null;
                BaseRemovalProposal.ForgetForTests();
                (BaseBridgeService.BaseRpcUrl, BaseBridgeService.BaseRpcUrl2, BaseBridgeService.BaseRpcUrl3) = _priorProviders;
                BaseRpc.ForgetChainChecksForTests();
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = _priorFactory;
            }

            /// <summary>The contract at this admin nonce.</summary>
            public void ContractAt(int nonce) => Contract(nonce, OnContract, Members);

            /// <summary>From here on a removal's event is read from this provider, through the node's own Base layer, not told.</summary>
            public void BaseIs(FakeRemovalChain chain)
            {
                BaseRemovalProposal.AttemptForTests = null;
                (BaseBridgeService.BaseRpcUrl, BaseBridgeService.BaseRpcUrl2, BaseBridgeService.BaseRpcUrl3) = (chain.Rpc.Url, chain.Twin?.Rpc.Url ?? "", "");
                BaseRpc.ForgetChainChecksForTests();
            }

            /// <summary>A removal of these validators at this VFX block height; Base can say which nonce it was proposed under only when one is given.</summary>
            public BaseBridgeService.PendingRemoval Removal(int? proposedUnder, long height, params string[] validators)
            {
                var removal = new BaseBridgeService.PendingRemoval(validators, Array.Empty<string>(), EtaOfAProposalAt(_t0), height);
                if (proposedUnder is int nonce) _proposedUnder[Key(removal)] = nonce;
                return removal;
            }

            /// <summary>One removal as the contract shows it (two with one eta are two).</summary>
            private static string Key(BaseBridgeService.PendingRemoval removal) => BaseRemovalProposal.IdentityOf(Proxy, removal);

            /// <summary>Another removal with the eta of <paramref name="removal"/> (proposed in the same block), at another VFX block height.</summary>
            public BaseBridgeService.PendingRemoval WithTheSameEta(BaseBridgeService.PendingRemoval removal, int proposedUnder, long height)
            {
                var other = new BaseBridgeService.PendingRemoval(removal.Validators, removal.Casters, removal.Eta, height);
                _proposedUnder[Key(other)] = proposedUnder;
                return other;
            }

            /// <summary>Base can now say which nonce this removal was proposed under.</summary>
            public void EventReadable(BaseBridgeService.PendingRemoval removal, int proposedUnder) => _proposedUnder[Key(removal)] = proposedUnder;

            /// <summary>What the contract shows as pending, read afresh (and nothing known yet of its event).</summary>
            public void PendingIs(BaseBridgeService.PendingRemoval pending)
            {
                BaseValidatorSyncService.PendingCache = null;
                BaseRemovalProposal.ForgetForTests();
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(pending);
            }

            /// <summary>What the veto loop sends for this pending removal: run before and after every member's turn came.</summary>
            public async Task<List<string>> Loop(BaseBridgeService.PendingRemoval pending)
            {
                _sent.Clear();
                PendingIs(pending);
                BaseValidatorSyncService.Clock = () => _t0;
                await Settled(BaseValidatorSyncService.CancelHostileRemovalAsync());
                BaseValidatorSyncService.Clock = () => _t0.AddDays(1);
                if (_sent.Count == 0) await Settled(BaseValidatorSyncService.CancelHostileRemovalAsync());
                return _sent.ToList();
            }

            /// <summary>The operator signs a removal of the named validator, naming it as not signing on Base, at the contract's nonce.</summary>
            public async Task SignNaming(int nonce, long height)
            {
                var (code, signed) = await OperatorSign(new { Action = "PROPOSE_REMOVAL", Validators = Targets, NotSigningOnBase = Targets, VfxBlockHeight = height });
                Assert.True(code == HttpStatusCode.OK, signed.ToString());
                var digest = VbtcbTypedData.ProposeRemovalDigest(Targets, Array.Empty<string>(), height, nonce, 8453, Proxy);
                Assert.Equal("0x" + Convert.ToHexString(digest).ToLowerInvariant(), signed.Value<string>("Digest"));
                Assert.Equal(_t._me.Base, ValidatorEthKeyService.RecoverSigner(digest, signed.Value<string>("Signature"), personalMessage: false), StringComparer.OrdinalIgnoreCase);
            }

            /// <summary>Whether this node refuses to sign a cancellation of what is pending, asked as another member asks it.</summary>
            public async Task<bool> RefusesToCancel(int nonce) =>
                Refusal(await Ask("CANCEL", Array.Empty<string>(), Epoch, nonce)).Contains("No pending removal names");

            /// <summary>The records this node keeps of removals its operator signed with names.</summary>
            public int Records() => DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.Models.BaseRemovalOverride>("rsrv_base_removal_override").Count();
        }

        private static readonly string[] Vetoed = { "cancelPending" };

        /// <summary>
        /// A validator that still runs on VFX but does not sign on Base is live by every rule the node has, so its removal
        /// was neither signed nor left alone. The node's own operator can name it (NotSigningOnBase, on the route that
        /// answers loopback only): the node then signs the proposal, and does not veto that proposal on its account,
        /// neither by signing a cancellation for another member nor by sending one. Without the name, for another caller
        /// and for another validator in the proposal, nothing changes.
        ///
        /// What is not vetoed is the proposal that was signed and no other: the removal proposed under the admin nonce the
        /// signature is good at, with the validators, casters and VFX block height that were signed. A signature that was
        /// never used excuses no later proposal, whatever that one names.
        /// </summary>
        [Fact]
        public async Task TheOperatorNamesAValidatorNotSigningOnBase_ItsRemovalIsSigned_AndThatProposalIsNotVetoedByThisNode()
        {
            using var desk = new NamedRemovals(this);
            var targets = desk.Targets;
            desk.ContractAt(30);
            desk.PendingIs(desk.Nothing);

            // Not named: refused as live, and a pending removal of it is vetoed.
            var (plainCode, plain) = await OperatorSign(new { Action = "PROPOSE_REMOVAL", Validators = targets, VfxBlockHeight = Epoch });
            Assert.Equal(HttpStatusCode.BadRequest, plainCode);
            Assert.Contains("still a registered vBTC validator", plain.Value<string>("Error"));
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(30, Epoch, targets)));

            // Named by anyone but the node's own operator: no signature, and the veto stands.
            desk.PendingIs(desk.Nothing);
            var (remoteCode, remote) = await OperatorSign(new { Action = "PROPOSE_REMOVAL", Validators = targets, NotSigningOnBase = targets, VfxBlockHeight = Epoch }, from: "203.0.113.7");
            Assert.Equal(HttpStatusCode.Forbidden, remoteCode);
            Assert.Null(remote["Signature"]?.Value<string>());
            desk.ContractAt(31);
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(30, Epoch, targets)));

            // Only a validator the proposal removes can be named, and the others it removes are judged as ever.
            desk.ContractAt(30);
            desk.PendingIs(desk.Nothing);
            var (_, foreign) = await OperatorSign(new { Action = "PROPOSE_REMOVAL", Validators = targets, NotSigningOnBase = new[] { _seed2.Base }, VfxBlockHeight = Epoch });
            Assert.Contains("NotSigningOnBase names only", foreign.Value<string>("Error"));
            var (_, other) = await OperatorSign(new { Action = "PROPOSE_REMOVAL", Validators = new[] { _new1.Base, _seed2.Base }, NotSigningOnBase = targets, VfxBlockHeight = Epoch });
            Assert.Contains($"{_seed2.Base} is still a registered vBTC validator", other.Value<string>("Error"));
            Assert.Equal(0, desk.Records());                                     // neither refusal left a record

            // Named by the operator and signed at nonce 30, but never used: another change took nonce 30. A removal with
            // the same validators and height proposed after that (under nonce 31) is not the one signed, and is vetoed.
            await desk.SignNaming(30, Epoch);
            desk.ContractAt(32);
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(31, Epoch, targets)));
            Assert.Equal(0, desk.Records());

            // Signed at nonce 32 and proposed with that signature: this node signs no cancellation of it and sends none,
            // also once other changes have moved the nonce further.
            desk.PendingIs(desk.Nothing);
            await desk.SignNaming(32, Epoch);
            desk.ContractAt(33);
            var approved = desk.Removal(32, Epoch, targets);
            desk.PendingIs(approved);
            Assert.True(await desk.RefusesToCancel(33));
            Assert.Empty(await desk.Loop(approved));
            desk.ContractAt(35);
            Assert.Empty(await desk.Loop(approved));
            // Once a later proposal is the pending one, the approval is spent: the same validators again are vetoed, also
            // in a removal with the approved one's eta (an eta is not one proposal).
            Assert.Equal(Vetoed, await desk.Loop(desk.WithTheSameEta(approved, proposedUnder: 35, height: Epoch + BaseSignerSetPolicy.EpochBlocks)));
            Assert.Equal(0, desk.Records());

            // Signed for one VFX block height, proposed under the signed nonce with another: not the digest signed.
            desk.ContractAt(36);
            desk.PendingIs(desk.Nothing);
            await desk.SignNaming(36, Epoch);
            desk.ContractAt(37);
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(36, Epoch + BaseSignerSetPolicy.EpochBlocks, targets)));
            Assert.Equal(0, desk.Records());

            // Signed while a removal with the same validators and height was already pending: that one is not the proposal
            // the signature makes.
            var older = desk.Removal(34, Epoch, targets);
            desk.PendingIs(older);
            await desk.SignNaming(37, Epoch);
            desk.ContractAt(38);
            Assert.Equal(Vetoed, await desk.Loop(older));
        }

        /// <summary>
        /// The node may first look at a pending removal after another change has already followed it: the removal took the
        /// signed nonce, a caster change took the next, and the contract reads two on. Which nonce the removal was proposed
        /// under is read from its own event, so it is still known for the one the operator signed.
        /// </summary>
        [Fact]
        public async Task AnApprovedRemoval_IsNotVetoed_WhenAnotherChangeFollowedItBeforeThisNodeLooked()
        {
            using var desk = new NamedRemovals(this);
            desk.ContractAt(40);
            desk.PendingIs(desk.Nothing);
            await desk.SignNaming(40, Epoch);

            desk.ContractAt(42);                                                  // the removal used 40, another change 41
            var approved = desk.Removal(40, Epoch, desk.Targets);
            desk.PendingIs(approved);
            Assert.True(await desk.RefusesToCancel(42));
            Assert.Empty(await desk.Loop(approved));
            Assert.Equal(1, desk.Records());
        }

        /// <summary>
        /// When Base cannot say which nonce a pending removal was proposed under, nothing is proven: the record of what the
        /// operator signed stays, a pending removal that gives the signed digest is not vetoed meanwhile, and any other is
        /// judged as ever. Only the veto loop looks on Base for it, once a pass; a signing request, however often it
        /// comes, reads what the loop has found and makes this node read nothing.
        /// </summary>
        [Fact]
        public async Task WhenTheProposalsEventCannotBeRead_TheApprovalIsKept_AndTheSignedRemovalIsNotVetoed()
        {
            using var desk = new NamedRemovals(this);
            desk.ContractAt(50);
            desk.PendingIs(desk.Nothing);
            await desk.SignNaming(50, Epoch);
            desk.ContractAt(51);

            // Another removal is shown first, and its event cannot be read: vetoed for its live validators, the record kept.
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(null, Epoch, _new1.Base, _seed2.Base)));
            Assert.Equal(1, desk.Records());

            // The signed removal, its event unreadable: not vetoed. Signing requests look for nothing on Base; the loop
            // does, once each pass.
            var approved = desk.Removal(null, Epoch, desk.Targets);
            desk.PendingIs(approved);
            desk.EventReads = 0;
            Assert.True(await desk.RefusesToCancel(51));
            Assert.True(await desk.RefusesToCancel(51));
            Assert.Equal(0, desk.EventReads);
            Assert.Empty(await desk.Loop(approved));
            Assert.Equal(2, desk.EventReads);                                    // the loop ran twice
            Assert.Equal(1, desk.Records());

            // Once the event is read, the record is tied to that removal and no further read is made for it.
            desk.EventReadable(approved, 50);
            Assert.Empty(await desk.Loop(approved));
            desk.EventReads = 0;
            Assert.Empty(await desk.Loop(approved));
            Assert.Equal(0, desk.EventReads);
            Assert.Equal(1, desk.Records());
        }

        /// <summary>
        /// The record of a signed removal is removed once it is proven dead: another change was proposed under the signed
        /// nonce. A removal proposed under an earlier nonce (an older proposal, or an old read of the contract) proves
        /// nothing and leaves it.
        /// </summary>
        [Fact]
        public async Task AnotherChangeUnderTheSignedNonce_RemovesTheApproval_AnOlderProposalDoesNot()
        {
            using var desk = new NamedRemovals(this);
            desk.ContractAt(60);
            desk.PendingIs(desk.Nothing);
            await desk.SignNaming(60, Epoch);
            desk.ContractAt(61);

            // An older removal of the same validator (proposed under 58): vetoed as ever, the record kept.
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(58, Epoch, desk.Targets)));
            Assert.Equal(1, desk.Records());

            // A removal proposed under nonce 60 that is not the one signed (another VFX block height): the signature's
            // nonce is used up. Vetoed, and the record removed.
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(60, Epoch + BaseSignerSetPolicy.EpochBlocks, desk.Targets)));
            Assert.Equal(0, desk.Records());

            // So a later removal that names what was signed is vetoed even when its event cannot be read.
            desk.ContractAt(62);
            Assert.Equal(Vetoed, await desk.Loop(desk.Removal(null, Epoch, desk.Targets)));
        }

        /// <summary>
        /// One Base block holds a removal proposal (under nonce 70), its cancellation (71) and the same removal proposed
        /// again (72): two proposals alike in every field the contract shows, eta included, and the second is the pending
        /// one. The operator signed the second. Its event is the later of the two in the block, so the approval is tied to
        /// it and this node signs no cancellation and sends none. The event is read from a provider, as the node reads it.
        /// </summary>
        [Fact]
        public async Task TwoProposalsInOneBlock_TheOperatorSignedTheSecond_ItIsNotVetoed()
        {
            const long block = 2_000_000;
            using var chain = FakeRemovalChain.WithTwin(Proxy, head: block + 90_000);   // two providers of the chain: the nonce is known once two have the same event
            using var desk = new NamedRemovals(this);
            desk.BaseIs(chain);
            var eta = new System.Numerics.BigInteger(FakeRemovalChain.TimeOf(block) + 48 * 3600);

            desk.ContractAt(72);
            desk.PendingIs(desk.Nothing);
            await desk.SignNaming(72, Epoch);
            chain.Proposed(block, eta, underNonce: 70, desk.Targets, Epoch, logIndex: 0);
            chain.Proposed(block, eta, underNonce: 72, desk.Targets, Epoch, logIndex: 2);
            desk.ContractAt(73);

            var pending = new BaseBridgeService.PendingRemoval(desk.Targets, Array.Empty<string>(), eta, Epoch);
            Assert.Empty(await desk.Loop(pending));
            Assert.Equal(new System.Numerics.BigInteger(72), BaseRemovalProposal.ProposedUnder(pending));
            Assert.True(await desk.RefusesToCancel(73));
            Assert.Equal(1, desk.Records());
        }

        /// <summary>
        /// The same block, and the operator signed the first proposal, the one that was cancelled. The pending one was
        /// proposed under a later nonce: the approval is not tied to it, the record is removed, and the pending removal of
        /// a validator this node sees live is vetoed as ever.
        /// </summary>
        [Fact]
        public async Task TwoProposalsInOneBlock_TheOperatorSignedTheFirst_ItsApprovalIsNotGivenToTheSecond()
        {
            const long block = 2_000_000;
            using var chain = FakeRemovalChain.WithTwin(Proxy, head: block + 90_000);   // two providers of the chain: the nonce is known once two have the same event
            using var desk = new NamedRemovals(this);
            desk.BaseIs(chain);
            var eta = new System.Numerics.BigInteger(FakeRemovalChain.TimeOf(block) + 48 * 3600);

            desk.ContractAt(70);
            desk.PendingIs(desk.Nothing);
            await desk.SignNaming(70, Epoch);
            chain.Proposed(block, eta, underNonce: 70, desk.Targets, Epoch, logIndex: 0);
            chain.Proposed(block, eta, underNonce: 72, desk.Targets, Epoch, logIndex: 2);
            desk.ContractAt(73);

            var pending = new BaseBridgeService.PendingRemoval(desk.Targets, Array.Empty<string>(), eta, Epoch);
            Assert.Equal(Vetoed, await desk.Loop(pending));
            Assert.Equal(new System.Numerics.BigInteger(72), BaseRemovalProposal.ProposedUnder(pending));
            Assert.Equal(0, desk.Records());
        }

        /// <summary>
        /// A removal's proposing block is found by its time (eta less the delay): the first block not before that time, also
        /// where several blocks share a second and where every block is earlier, in about as many reads as halving takes.
        /// </summary>
        [Fact]
        public async Task TheProposingBlock_IsFoundByItsTime_InAFewReads()
        {
            var times = Enumerable.Range(0, 100_000).Select(i => new System.Numerics.BigInteger(1_700_000_000 + i / 3 * 2)).ToArray();   // three blocks a second, every other second
            var reads = 0;
            Task<System.Numerics.BigInteger> TimeOf(System.Numerics.BigInteger number) { reads++; return Task.FromResult(times[(int)number]); }
            var latest = new System.Numerics.BigInteger(times.Length - 1);

            foreach (var block in new[] { 0, 1, 3, 4_998, 60_000, 99_999 })
            {
                reads = 0;
                var first = await BaseRemovalProposal.FirstBlockAtOrAfterAsync(latest, times[block], TimeOf);
                Assert.Equal(block / 3 * 3, (int)first);                         // the first of the blocks at that second
                Assert.InRange(reads, 1, 18);
            }
            Assert.Equal(3, (int)await BaseRemovalProposal.FirstBlockAtOrAfterAsync(latest, times[0] + 1, TimeOf));   // between two seconds: the next block
            Assert.Equal(times.Length, (int)await BaseRemovalProposal.FirstBlockAtOrAfterAsync(latest, times[^1] + 1, TimeOf));   // later than every block
        }

        /// <summary>
        /// The policy keeps what a scan found together with the block it was made at, and the veto loop and signing
        /// requests read and replace that at the same time, across a tip change. Every field it keeps between calls is one
        /// reference, read and written whole (a class, volatile): kept as a struct of several words it could be read half
        /// old and half new, one block's height and hash beside another block's list. The shape is checked rather than the
        /// race run: the window is a few instructions inside a call that takes milliseconds of store reads, so readers
        /// racing for seconds meet it rarely, and a test that fails one run in thousands shows nothing either way.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void WhatThePolicyKeepsBetweenCalls_IsReadAndReplacedAsOneReference()
        {
            var kept = typeof(BaseSignerSetPolicy)
                .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                .Where(f => !f.IsLiteral && !f.IsInitOnly).ToList();
            Assert.NotEmpty(kept);
            Assert.All(kept, f =>
            {
                Assert.False(f.FieldType.IsValueType, $"{f.Name} is a {f.FieldType.Name}: read and written in parts");
                Assert.True(f.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsVolatile)), $"{f.Name} is not volatile");
            });
        }

        /// <summary>
        /// A signed change counts as done only once the contract shows it, not when anything else moves the admin nonce:
        /// anyone can have a member sign the epoch's removal, and a caster change sent first must not make that member refuse
        /// the removal itself for the rest of the epoch.
        /// </summary>
        [Fact]
        public async Task AnotherChangeMovingTheNonce_DoesNotCountAsTheRemovalThisNodeSigned()
        {
            var casters = new[] { _me, _seed2, _seed3 };
            var validators = new[] { _me, _seed2, _seed3, _gone };
            Contract(20, validators, casters);
            SignedBy(_me, await Ask("REMOVE", new[] { _gone.Base }, Epoch, 20), VbtcbTypedData.RemoveValidatorsDigest(new[] { _gone.Base }, Epoch, 20, 8453, Proxy));

            // The caster list changed (nonce 21); the removal did not go through and is still signed at the new nonce.
            Contract(21, validators, new[] { _me, _seed2, _seed3, _new1 });
            SignedBy(_me, await Ask("REMOVE", new[] { _gone.Base }, Epoch, 21), VbtcbTypedData.RemoveValidatorsDigest(new[] { _gone.Base }, Epoch, 21, 8453, Proxy));

            // Once it went through, the next removal waits for the next epoch.
            Contract(22, new[] { _me, _seed2, _seed3 }, casters);
            Assert.True(VerifiedXCore.Bitcoin.Models.BaseSignerSignLog.WentThrough(Proxy + "#remove", Epoch, Array.Empty<string>(), new[] { _me.Base, _seed2.Base, _seed3.Base }));
        }

        /// <summary>
        /// The removal plan reads balances as they are now, so it can change inside an epoch, and a signature over the
        /// earlier plan stays usable at the same nonce. Every plan signed in the epoch counts: once either went through, no
        /// further removal is signed that epoch.
        /// </summary>
        [Fact]
        public async Task EveryRemovalSignedInTheEpochCounts_NotOnlyTheLast()
        {
            void Balance(V v, decimal amount)
            {
                var row = StateData.GetSpecificAccountStateTrei(v.Address)!;
                row.Balance = amount;
                StateData.GetAccountStateTrei().UpdateSafe(row);
            }
            var validators = new[] { _me, _seed2, _seed3, _new1, _new2 };          // 5: one may leave an epoch
            var casters = new[] { _me, _seed2, _seed3 };
            try
            {
                Balance(_new1, 10M);                                               // plan A: _new1 lost the balance
                Contract(30, validators, casters);
                SignedBy(_me, await Ask("REMOVE", new[] { _new1.Base }, Epoch, 30), VbtcbTypedData.RemoveValidatorsDigest(new[] { _new1.Base }, Epoch, 30, 8453, Proxy));

                Balance(_new1, 5_000M);                                            // plan B, same nonce: _new2 instead
                Balance(_new2, 10M);
                SignedBy(_me, await Ask("REMOVE", new[] { _new2.Base }, Epoch, 30), VbtcbTypedData.RemoveValidatorsDigest(new[] { _new2.Base }, Epoch, 30, 8453, Proxy));

                // Plan A's signatures were sent: _new1 is off the contract. _new2 waits for the next epoch.
                Contract(31, validators.Where(v => v != _new1).ToArray(), casters);
                Assert.Contains("already signed a removal", Refusal(await Ask("REMOVE", new[] { _new2.Base }, Epoch, 31)));
            }
            finally
            {
                Balance(_new1, 5_000M);
                Balance(_new2, 5_000M);
            }
        }

        /// <summary>
        /// A signature is given only once its record is on disk: a node that signed and then lost the record in a power cut would sign another
        /// change in the same epoch. While the disk does not take it the member that asks is refused, and the same request is signed afterwards.
        /// </summary>
        [Fact]
        public async Task NoRemovalIsSigned_WhileItsRecordIsNotOnDisk()
        {
            var casters = new[] { _me, _seed2, _seed3 };
            Contract(40, new[] { _me, _seed2, _seed3, _gone }, casters);
            var prior = StoreCheckpoint.DurableWait;
            var release = StoreCheckpointTests.HoldTheLogWriter(DbContext.DB_vBTC);
            try
            {
                StoreCheckpoint.DurableWait = TimeSpan.FromMilliseconds(200);
                Assert.Contains("not known to be on disk", Refusal(await Ask("REMOVE", new[] { _gone.Base }, Epoch, 40)));
            }
            finally { StoreCheckpoint.DurableWait = prior; release(); }
            SignedBy(_me, await Ask("REMOVE", new[] { _gone.Base }, Epoch, 40), VbtcbTypedData.RemoveValidatorsDigest(new[] { _gone.Base }, Epoch, 40, 8453, Proxy));
        }

        // ── Newcomers that pick whom they answer ─────────────────────────────────────────────────────────────

        /// <summary>Two more incumbents, so the epoch has two seats for the two funded newcomers; the network of all nine.</summary>
        private (V Seed4, V Seed5, Dictionary<string, V> At) FiveIncumbents()
        {
            V seed4 = NewKey(), seed5 = NewKey();
            foreach (var v in new[] { seed4, seed5 })
            {
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            }
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = Epoch - 99, Hash = $"more-registrations-{Guid.NewGuid():N}",
                Transactions = new[] { seed4, seed5 }.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rr" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.1.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            VBTCValidatorRegistry.InvalidateCache();
            var at = new[] { _me, _seed2, _seed3, _new1, _new2, _unfunded }.Select((v, i) => (v, ip: $"10.0.0.{i + 1}"))
                .Concat(new[] { seed4, seed5 }.Select((v, i) => (v, ip: $"10.0.1.{i + 1}"))).ToDictionary(x => x.ip, x => x.v);
            return (seed4, seed5, at);
        }

        /// <summary>
        /// A newcomer that signs its own seat for the nodes that check it, and not for the member collecting the
        /// signatures, does not hold the epoch's additions back. Whoever it signed for (the other newcomer, before signing
        /// its own seat over the shorter list) hands its signature back, and the member sends the full list with both seats.
        /// </summary>
        [Fact]
        public async Task ANewcomerThatSignsOnlyForTheNodesCheckingIt_DoesNotBlockTheAdditions()
        {
            var (seed4, seed5, at) = FiveIncumbents();
            Contract(8, _me, _seed2, _seed3, seed4, seed5);
            var adds = BaseSignerSetPolicy.ForEpoch(Epoch, new[] { _me.Base, _seed2.Base, _seed3.Base, seed4.Base, seed5.Base })!.Adds.ToArray();
            Assert.Equal(2, adds.Length);
            var network = Net(at);
            var picky = at.Single(kv => kv.Value.Base == adds[0]).Key;
            network.Refuses = (ip, asker) => ip == picky && asker == _me.Address;   // answers everyone but the member collecting
            var sent = new List<(string Function, object[] Args)>();
            var priorFactory = Globals.HttpClientFactory;
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, a) => { lock (sent) sent.Add((f, a)); return Task.FromResult<string?>("0xtx"); };
            Globals.LastBlock = new Block { Height = Epoch + BaseSignerSetPolicy.SettleBlocks + 8 * BaseValidatorSyncService.SubmitTurnBlocks, Timestamp = TimeUtil.GetTime() };
            try
            {
                await Settled(BaseValidatorSyncService.SyncOnceAsync());
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("addValidatorBatch", fn);
                Assert.Equal(adds, (List<string>)args[0]);
                var digest = VbtcbTypedData.AddValidatorsDigest(adds, Epoch, 8, 8453, Proxy);
                Assert.Equal(adds, ((List<byte[]>)args[3]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList());
                var members = ((List<byte[]>)args[2]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList();
                Assert.True(members.Distinct().Count() >= 4, $"{members.Count} member signatures");
            }
            finally
            {
                BaseValidatorSyncService.SubmitForTests = null;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        /// <summary>
        /// Newcomers that stop answering one round after another no longer stop the epoch's additions after
        /// three rounds. Each costs one round, and the rounds go on while the list still loses someone, so the newcomers
        /// that keep answering go in. Run on the routine all three senders (validators, casters, the V6 change) share.
        /// </summary>
        [Fact]
        public async Task NewcomersDroppingOutRoundAfterRound_CostARoundEach_AndTheRestGoIn()
        {
            var full = Enumerable.Range(1, 6).Select(i => "0x" + i.ToString("x").PadLeft(40, '0')).ToArray();
            var leaveAfter = new Dictionary<string, int> { [full[0]] = 0, [full[1]] = 1, [full[2]] = 2, [full[3]] = 3 };   // answers this many rounds, then stops
            var asked = new Dictionary<string, int>();
            var rounds = 0;
            byte[] DigestOf(string[] list) { rounds++; return System.Text.Encoding.UTF8.GetBytes(string.Join(",", list)); }
            Func<string, CancellationToken, Task<string?>> AskFor(string[] list, byte[] digest) => (m, _) =>
            {
                lock (asked) asked[m] = asked.TryGetValue(m, out var n) ? n + 1 : 1;
                return Task.FromResult(leaveAfter.TryGetValue(m, out var stays) && asked[m] > stays ? null : $"{m}|{string.Join(",", list)}");
            };
            var (list, own, overFull) = await BaseValidatorSyncService.SeatSignaturesAsync(full, DigestOf, AskFor, _ => true);
            Assert.Equal(new[] { full[4], full[5] }, list);
            Assert.Equal(5, rounds);                                                  // one round per newcomer that left, and the last
            Assert.Equal(list, own.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.All(own, kv => Assert.Equal($"{kv.Key}|{string.Join(",", list)}", kv.Value));   // each over the list that is sent
            Assert.Equal(full.Skip(1), overFull.Keys.OrderBy(k => k, StringComparer.Ordinal));     // the first round's, over the full list

            // Nobody answers: nothing to add, after one round.
            rounds = 0;
            var none = await BaseValidatorSyncService.SeatSignaturesAsync(full, DigestOf, (_, _) => (_, _) => Task.FromResult<string?>(null), _ => true);
            Assert.Empty(none.List);
            Assert.Equal(1, rounds);
        }

        /// <summary>
        /// A newcomer whose read of the contract is out of date (an admin change just went through) no longer
        /// refuses its own seat until its read expires, to the member collecting and to the nodes checking it alike, so a
        /// member asking just then cannot have it left out. A request naming a higher admin nonce than the read held has the
        /// contract read again, at most once a second; a lower one never does.
        /// </summary>
        [Fact]
        public async Task ANewcomerWhoseContractReadIsOutOfDate_ReadsItAgain_ForAHigherNonce()
        {
            var reads = 0;
            var nonce = 7;
            BaseValidatorSyncService.SignerViewCache = null;
            BaseBridgeService.ReadSignerViewForTests = () =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<BaseBridgeService.SignerView?>(new BaseBridgeService.SignerView(new[] { _me.Base, _seed2.Base, _seed3.Base }, 4, 2, nonce,
                    new[] { _me.Base, _seed2.Base, _seed3.Base }, 2));
            };
            var first = BaseSignerSetPolicy.ForEpoch(Epoch, new[] { _me.Base, _seed2.Base, _seed3.Base })!.Adds.Single();
            var newcomer = first == _new1.Base ? _new1 : _new2;
            Globals.ValidatorAddress = newcomer.Address;
            SignedBy(newcomer, await Ask("ADD", new[] { first }, Epoch, 7), VbtcbTypedData.AddValidatorsDigest(new[] { first }, Epoch, 7, 8453, Proxy));
            Assert.Equal(1, reads);

            nonce = 8;                                                                // an admin change went through on Base
            Assert.Contains("Admin nonce", Refusal(await Ask("ADD", new[] { first }, Epoch, 8)));   // the read is under a second old
            Assert.Equal(1, reads);
            var held = BaseValidatorSyncService.SignerViewCache!.Value;
            BaseValidatorSyncService.SignerViewCache = (held.At - BaseValidatorSyncService.SignerViewRefreshAfter, held.Contract, held.View);
            SignedBy(newcomer, await Ask("ADD", new[] { first }, Epoch, 8), VbtcbTypedData.AddValidatorsDigest(new[] { first }, Epoch, 8, 8453, Proxy));
            Assert.Equal(2, reads);

            // A lower nonce never reads again, and a higher one at most once a second, however often it is asked.
            Assert.Contains("Admin nonce", Refusal(await Ask("ADD", new[] { first }, Epoch, 7)));
            for (var i = 0; i < 5; i++) Assert.Contains("Admin nonce", Refusal(await Ask("ADD", new[] { first }, Epoch, 9)));
            Assert.Equal(2, reads);
            held = BaseValidatorSyncService.SignerViewCache!.Value;
            BaseValidatorSyncService.SignerViewCache = (held.At - BaseValidatorSyncService.SignerViewRefreshAfter, held.Contract, held.View);
            Assert.Contains("Admin nonce", Refusal(await Ask("ADD", new[] { first }, Epoch, 7)));
            Assert.Equal(2, reads);
            for (var i = 0; i < 5; i++) Assert.Contains("Admin nonce", Refusal(await Ask("ADD", new[] { first }, Epoch, 9)));
            Assert.Equal(3, reads);
        }
    }
}
