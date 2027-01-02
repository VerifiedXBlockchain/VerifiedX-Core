using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A bridge lock debits its holder on VFX at once, and only a mint on Base gives that back. The Base contract mints with
    /// 2/3 of the validators it lists and a majority of the casters it lists, whoever sits in the VFX committee by now. This
    /// node makes a lock (the wallet's BridgeToBase route, as the node serves it) only while enough of the contract's own
    /// signers say they would sign a mint now; otherwise nothing is locked, sent or reserved. Each signer answers through
    /// the Health route as a node serves it, in the state the test puts that signer's node in.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseMintReadinessTests : IDisposable
    {
        private const long Height = 5_000;
        private const string Vault = "mintready:1";
        private const string Proxy = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";

        private sealed record K(PrivateKey Key, string Pub, string Address, string Base, string Ip);

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly bool _priorResyncing = Globals.IsResyncing;
        private readonly bool _priorStopTimers = Globals.StopAllTimers;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly string _priorContract = BaseBridgeService.ContractAddress;
        private readonly HttpMessageHandler? _priorHandler = NodeHttp.PeerHandlerForTests;

        private readonly K[] _validators = Enumerable.Range(1, 3).Select(i => NewKey($"10.0.7.{i}")).ToArray();
        private readonly K[] _casters = Enumerable.Range(1, 3).Select(i => NewKey($"10.0.8.{i}")).ToArray();
        private readonly K _holder = NewKey("");
        private readonly SignerNodes _nodes;
        private bool _contractReadable = true;
        /// <summary>A caster on the contract that this node has no address for, in the place of the contract's third.</summary>
        private readonly K _stranger = NewKey("10.0.8.9");
        private bool _thirdCasterIsAStranger;
        /// <summary>ETH the holder's derived Base address holds for gas, as Base would answer.</summary>
        private decimal _gasEth = 0.01M;
        /// <summary>Each mint this node started after a lock: the lock and the Base address it sends mintWithProof from.</summary>
        private readonly List<(string LockId, string From)> _mintsStarted = new();
        private readonly SemaphoreSlim _mintStarted = new(0);

        /// <summary>A peer takes what this node sends: what it relays is not what these tests check.</summary>
        private readonly PeersTakeEverySend _peers = new();

        public BaseMintReadinessTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"mintready_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            // A vault with 1 vBTC of the holder's, and the holder's key in this node's wallet.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Vault,
                OwnerAddress = "xContractOwnerNotTheHolder00000002",
                ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = new() { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = _holder.Address, Amount = 1.0M } },
            });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 100M, Nonce = 0 });
            AccountData.GetAccounts().InsertSafe(new Account { Address = _holder.Address, PublicKey = _holder.Pub, PrivateKey = "0" + _holder.Key.secret.ToString("x") });

            // The contract's validators are registered vBTC validators; its casters are in the caster record.
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = Height - 10, Hash = "registrations",
                Transactions = _validators.Select((v, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = v.Ip, FrostPublicKey = v.Pub, IsS3C = false }),
                }).ToList(),
            });
            var record = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = 0,
                Casters = _casters.Select(c => new CasterInfo { Address = c.Address, PeerIP = c.Ip, PublicKey = c.Pub }).ToList(),
            };
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();

            Globals.LastBlock = new Block { Height = Height, Timestamp = TimeUtil.GetTime() };
            Globals.IsChainSynced = true;
            Globals.IsResyncing = false;
            Globals.StopAllTimers = false;
            VBTCValidatorRegistry.InvalidateCache();
            BaseBridgeService.ContractAddress = Proxy;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(_contractReadable
                ? new BaseBridgeService.SignerView(_validators.Select(v => v.Base).ToList(), 4, 2, 7,
                    (_thirdCasterIsAStranger ? _casters.Take(2).Append(_stranger) : _casters).Select(c => c.Base).ToList(), 2)
                : null);
            _nodes = new SignerNodes(_validators.Concat(_casters).ToDictionary(k => k.Ip, k => k.Address));
            NodeHttp.PeerHandlerForTests = _nodes;
            BaseBridgeService.EthBalanceForTests = _ => Task.FromResult((true, _gasEth, "OK"));
            UserBridgeMintService.MintAfterLockForTests = (record, _, from) =>
            {
                lock (_mintsStarted) _mintsStarted.Add((record.LockId, from));
                _mintStarted.Release();
                return Task.CompletedTask;
            };
        }

        public void Dispose()
        {
            _peers.Dispose();
            NodeHttp.PeerHandlerForTests = _priorHandler;
            BaseBridgeService.EthBalanceForTests = null;
            UserBridgeMintService.MintAfterLockForTests = null;
            BaseBridgeService.ReadSignerViewForTests = null;
            BaseBridgeService.ContractAddress = _priorContract;
            Globals.ValidatorAddress = _priorValidator;
            Globals.IsChainSynced = _priorSynced;
            Globals.IsResyncing = _priorResyncing;
            Globals.StopAllTimers = _priorStopTimers;
            Globals.LastBlock = _priorLastBlock;
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            VerifiedXCore.Services.CasterMembershipStore.InvalidateCache();
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static K NewKey(string ip)
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new K(key, pub, AccountData.GetHumanAddress(pub), ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(pub).ToLowerInvariant(), ip);
        }

        /// <summary>
        /// The signers' nodes as this node reaches them, by IP: down (no answer), or answering Health through the route as a
        /// node serves it, one at a time, as the validator at that IP and in the state the test gives its node (how old its
        /// tip is, whether it is synced). A signer on an older build answers without ReadyToAttest.
        /// </summary>
        private sealed class SignerNodes : HttpMessageHandler
        {
            private readonly TestServer _server = new(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            private readonly SemaphoreSlim _oneAtATime = new(1, 1);
            private readonly Dictionary<string, string> _validatorAt;
            public readonly HashSet<string> Down = new();
            public readonly HashSet<string> OlderBuild = new();
            public readonly Dictionary<string, Action> NodeState = new();
            public readonly Dictionary<string, JObject> LastAnswer = new();
            public int Asked;

            public SignerNodes(Dictionary<string, string> validatorAt) => _validatorAt = validatorAt;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref Asked);
                var ip = request.RequestUri!.Host;
                var path = request.RequestUri.AbsolutePath;
                if (Down.Contains(ip) || !_validatorAt.TryGetValue(ip, out var address) || !path.EndsWith("/valapi/validator/Health", StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("unreachable");

                string text;
                await _oneAtATime.WaitAsync(ct);
                var (validator, tip, synced) = (Globals.ValidatorAddress, Globals.LastBlock, Globals.IsChainSynced);
                try
                {
                    Globals.ValidatorAddress = address;                            // the node at that IP answers
                    if (NodeState.TryGetValue(ip, out var itsState)) itsState();
                    var ctx = await _server.SendAsync(c =>
                    {
                        c.Request.Method = "GET";
                        c.Request.Path = path;
                        c.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
                    });
                    using var reader = new StreamReader(ctx.Response.Body);
                    text = await reader.ReadToEndAsync();
                    if (ctx.Response.StatusCode != 200) return new HttpResponseMessage((HttpStatusCode)ctx.Response.StatusCode);
                }
                finally
                {
                    (Globals.ValidatorAddress, Globals.LastBlock, Globals.IsChainSynced) = (validator, tip, synced);
                    _oneAtATime.Release();
                }
                var answer = JObject.Parse(text.TrimStart().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text);
                if (OlderBuild.Contains(ip))
                {
                    answer.Remove("ReadyToAttest");
                    text = answer.ToString(Formatting.None);
                }
                lock (LastAnswer) LastAnswer[ip] = answer;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) };
            }
        }

        private int Pooled() =>
            TransactionData.GetPool().Find(x => x.FromAddress == _holder.Address).Count(x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK);

        /// <summary>The wallet's own request to lock vBTC for Base, through the route.</summary>
        private async Task<JObject> BridgeToBase() => JObject.Parse(await new VBTCController().BridgeToBase(new VBTCBridgeLockPayload
        {
            SmartContractUID = Vault, OwnerAddress = _holder.Address, Amount = VBTCService.MinBridgeLockSats / 100_000_000M, EvmDestination = "0x" + new string('3', 40),
        }));

        private async Task Refused(string because)
        {
            var before = Pooled();
            var answer = await BridgeToBase();
            Assert.False(answer.Value<bool>("Success"), answer.ToString());
            Assert.Contains(because, answer.Value<string>("Message"));
            Assert.Contains("Nothing was locked", answer.Value<string>("Message"));
            Assert.Equal(before, Pooled());                                        // no lock was sent
            Assert.Equal(0M, BridgeLockRecord.GetLockedAmount(_holder.Address, Vault) - before * (VBTCService.MinBridgeLockSats / 100_000_000M)); // and none is reserved
        }

        private async Task Made(int locksInAll)
        {
            var answer = await BridgeToBase();
            Assert.True(answer.Value<bool>("Success"), answer.ToString());
            Assert.Equal(locksInAll, Pooled());
        }

        /// <summary>A signer's node whose latest block is this old: cut off from new blocks, it still calls itself synced.</summary>
        private static Action TipIs(int secondsOld) => () => Globals.LastBlock = new Block { Height = Height, Timestamp = TimeUtil.GetTime() - secondsOld };

        [Fact]
        public async Task ALockIsMade_OnlyWhileEnoughOfTheContractsOwnSignersWouldSignItsMint()
        {
            // Every signer the contract lists is ready: the lock is made.
            await Made(1);
            Assert.Equal(6, _nodes.Asked);                                         // each listed signer was asked once

            // Two of the contract's three casters are gone (the validators all answer): Base needs two casters.
            _nodes.Down.UnionWith(_casters.Take(2).Select(c => c.Ip));
            await Refused("3 of the contract's 3 validators and 1 of its 3 casters are ready to sign a mint, and it needs 2 and 2");
            _nodes.Down.Clear();

            // Two of its three validators are cut off from new blocks: their tip is 301 seconds old. Each still reports
            // itself synced, healthy and on no fork, and each refuses to sign a mint.
            _nodes.NodeState[_validators[0].Ip] = _nodes.NodeState[_validators[1].Ip] = TipIs(301);
            await Refused("1 of the contract's 3 validators and 3 of its 3 casters are ready to sign a mint");
            var cutOff = _nodes.LastAnswer[_validators[0].Ip];
            Assert.True(cutOff.Value<bool>("IsValidator") && cutOff.Value<bool>("IsChainSynced"));
            Assert.Equal("Healthy", cutOff.Value<string>("SyncState"));
            Assert.DoesNotContain(cutOff.Value<string>("ForkStatus"), new[] { "Resolving", "Unresolved" });
            Assert.False(cutOff.Value<bool>("ReadyToAttest"));
            // With a tip a little younger than that they sign, and the lock is made.
            _nodes.NodeState[_validators[0].Ip] = _nodes.NodeState[_validators[1].Ip] = TipIs(240);
            await Made(2);

            // Two validators that are not synced.
            _nodes.NodeState[_validators[0].Ip] = _nodes.NodeState[_validators[1].Ip] = () => Globals.IsChainSynced = false;
            await Refused("1 of the contract's 3 validators");
            _nodes.NodeState.Clear();

            // Two validators on a build that does not say whether it would sign: not counted.
            _nodes.OlderBuild.UnionWith(_validators.Take(2).Select(v => v.Ip));
            await Refused("1 of the contract's 3 validators and 3 of its 3 casters are ready to sign a mint");
            _nodes.OlderBuild.Clear();

            // The contract cannot be read: not known, so not locked.
            _contractReadable = false;
            await Refused("Could not read the Base contract's signers");
            _contractReadable = true;

            // One validator and one caster down leaves 2/3 and a majority: enough.
            _nodes.Down.UnionWith(new[] { _validators[2].Ip, _casters[2].Ip });
            await Made(3);
            _nodes.Down.Clear();

            // A caster the contract lists that this node has no address for cannot be asked, and this node could not collect
            // its signature for the mint either: it is not counted. With the two known casters ready, that is enough.
            _thirdCasterIsAStranger = true;
            await Made(4);
            // One known caster down leaves one ready and one this node cannot reach: Base needs two, so nothing is locked.
            _nodes.Down.Add(_casters[1].Ip);
            await Refused("1 of its 3 casters are ready to sign a mint, and it needs 2 and 2 (1 more could not be asked");
        }

        /// <summary>The holder's lock as a wallet signs it and sends it raw (TXV1Controller.SendRawTransaction).</summary>
        private async Task<JObject> SendRawLock(long nonce)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = _holder.Address,
                ToAddress = _holder.Address,
                Amount = 0.0M.ToNormalizeDecimal(),                             // as the raw route reads it (GetTxHash gives the same)
                Nonce = nonce,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()",
                    ContractUID = Vault,
                    LockId = Guid.NewGuid().ToString("N"),
                    Amount = VBTCService.MinBridgeLockSats / 100_000_000M,
                    AmountSats = VBTCService.MinBridgeLockSats,
                    EvmDestination = "0x" + new string('3', 40),
                }),
            };
            tx.Data = JToken.Parse(tx.Data).ToString(Formatting.None);             // the text the raw route reads the call as, at any height
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _holder.Key, _holder.Pub);
            // As a wallet sends it: Data is the call itself, in the exact text that was signed, not a string of it.
            var envelope = JObject.Parse(JsonConvert.SerializeObject(tx));
            envelope["Data"] = "__DATA__";
            var bodyText = envelope.ToString(Formatting.None).Replace("\"__DATA__\"", tx.Data);
            var body = System.Text.Json.JsonSerializer.Deserialize<object>(bodyText,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            return JObject.Parse(await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(body));
        }

        /// <summary>
        /// A lock signed by the wallet and sent raw is held to the same check as one this node makes: while Base cannot
        /// mint it, it is not taken into the mempool or sent on; once Base can, it is.
        /// </summary>
        [Fact]
        public async Task ALockSentRaw_IsTakenOnlyWhileBaseCanMintIt()
        {
            _nodes.Down.UnionWith(_casters.Take(2).Select(c => c.Ip));
            var refused = await SendRawLock(nonce: 0);
            Assert.Equal("Fail", (string?)refused["Result"]);
            Assert.Contains("Base cannot mint a bridge lock right now", (string?)refused["Message"]);
            Assert.Equal(0, Pooled());

            _nodes.Down.Clear();
            var taken = await SendRawLock(nonce: 0);
            Assert.True("Success" == (string?)taken["Result"], taken.ToString());
            Assert.Equal(1, Pooled());
        }

        /// <summary>
        /// A node with no bridge contract configured could not mint a lock on Base, so it makes none: the route refuses before
        /// anything is locked, sent or reserved, and no signer is asked.
        /// </summary>
        [Fact]
        public async Task ANodeWithNoBridgeContract_LocksNothing()
        {
            BaseBridgeService.ContractAddress = "";
            var answer = await BridgeToBase();
            Assert.False(answer.Value<bool>("Success"), answer.ToString());
            Assert.Contains("Base bridge not configured", answer.Value<string>("Message"));
            Assert.Equal(0, Pooled());
            Assert.Equal(0M, BridgeLockRecord.GetLockedAmount(_holder.Address, Vault));
            Assert.Equal(0, _nodes.Asked);
            Assert.Empty(_mintsStarted);
        }

        /// <summary>
        /// A lock no peer took, every peer refusing it or none answering in time, waits in the mempool, which sends it again:
        /// it is recorded and minted as any lock (nothing of it is taken back because of the peers' answers).
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ALockNoPeerTook_IsRecorded_AsItWaitsInTheMempool(bool everyPeerRefused)
        {
            TransactionData.HearPeers = _ => Task.FromResult(everyPeerRefused ? new P2PClient.RelayAnswers(0, 3, 0) : new P2PClient.RelayAnswers(0, 1, 2));

            var answer = await BridgeToBase();

            Assert.True(answer.Value<bool>("Success"), answer.ToString());
            Assert.Equal(1, Pooled());
            Assert.NotNull(BridgeLockRecord.GetByLockId(answer.Value<string>("LockId")!));
        }

        /// <summary>
        /// A block carries the lock while its send waits for the peers, before its record exists: the record saved afterwards
        /// is marked confirmed with the chain's height, so the mint recovery finds it and the lock is not counted twice.
        /// </summary>
        [Fact]
        public async Task ALockAppliedWhileItsSendWaits_HasItsRecordMarkedConfirmed()
        {
            TransactionData.HearPeers = tx =>
            {
                var data = JObject.Parse(tx.Data);
                Assert.Equal(VBTCBridgeLockState.LockInsert.Inserted, VBTCBridgeLockState.InsertFromLockTx(tx, (string)data["ContractUID"]!, (string)data["LockId"]!,
                    (decimal)data["Amount"]!, (long)data["AmountSats"]!, (string)data["EvmDestination"]!, 777));
                return Task.FromResult(new P2PClient.RelayAnswers(0, 0, 1));
            };

            var answer = await BridgeToBase();

            Assert.True(answer.Value<bool>("Success"), answer.ToString());
            var record = BridgeLockRecord.GetByLockId(answer.Value<string>("LockId")!)!;
            Assert.True(record.VfxLockConfirmedOnChain);
            Assert.Equal(777, record.VfxLockBlockHeight);
            Assert.Equal(0M, BridgeLockRecord.GetLockedAmount(_holder.Address, Vault));
        }

        /// <summary>
        /// Two requests for one balance: the second comes while the first, which takes all of it, waits for its peers. The first already counts,
        /// so the second is refused. Both were answered as made, and only one of them could be mined.
        /// </summary>
        [Fact]
        public async Task ASecondBridgeOfTheSameBalance_WhileTheFirstWaitsForItsPeers_IsRefused()
        {
            var asked = new SemaphoreSlim(0);
            var answerNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TransactionData.HearPeers = async _ => { asked.Release(); await answerNow.Task; return new P2PClient.RelayAnswers(1, 0, 0); };
            async Task<JObject> Bridge(decimal amount) => JObject.Parse(await new VBTCController().BridgeToBase(new VBTCBridgeLockPayload
            {
                SmartContractUID = Vault, OwnerAddress = _holder.Address, Amount = amount, EvmDestination = "0x" + new string('3', 40),
            }));

            var first = Bridge(0.7M);
            Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(20)), first.IsCompleted ? (await first).ToString() : "the first lock asked no peer");
            var second = await Bridge(0.7M);

            Assert.False(second.Value<bool>("Success"), second.ToString());
            Assert.Contains("Insufficient", second.Value<string>("Message"));
            Assert.False(first.IsCompleted);
            answerNow.SetResult();
            Assert.True((await first).Value<bool>("Success"), first.Result.ToString());
            Assert.Equal(1, Pooled());
            Assert.Equal(0.7M, BridgeLockRecord.GetLockedAmount(_holder.Address, Vault));
        }

        /// <summary>A lock this node's own mempool refuses is answered as not sent, with its id, and keeps nothing back of the balance.</summary>
        [Fact]
        public async Task ALockTheOwnMempoolRefuses_IsAnsweredAsNotSent_WithItsId()
        {
            TransactionData.GetPool().InsertBulkSafe(Enumerable.Range(0, 200).Select(i => new Transaction // more than a sender may have waiting
            {
                Hash = $"waiting{i}", FromAddress = _holder.Address, ToAddress = "xSomeone", Nonce = 1_000 + i, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(),
            }));

            var answer = JObject.Parse((string)((Microsoft.AspNetCore.Mvc.ObjectResult)await WalletSendPeerAnswerTests.ThroughTheApiFilter("VBTC", "BridgeToBase",
                async () => new Microsoft.AspNetCore.Mvc.ObjectResult(await new VBTCController().BridgeToBase(new VBTCBridgeLockPayload
                {
                    SmartContractUID = Vault, OwnerAddress = _holder.Address, Amount = 0.7M, EvmDestination = "0x" + new string('3', 40),
                })))).Value!);

            Assert.False(answer.Value<bool>("Success"), answer.ToString());
            Assert.Contains(TransactionData.MempoolRefusedPrefix, answer.Value<string>("Message"));
            Assert.Equal(("NotSent", 64), (answer.Value<string>("RelayStatus"), answer.Value<string>("Hash")!.Length));
            Assert.Equal(0M, BridgeLockRecord.GetLockedAmount(_holder.Address, Vault));
        }

        /// <summary>The same for two that read the balance at the same moment: one is made, one is refused, whichever comes first.</summary>
        [Fact]
        public async Task TwoBridgesOfTheSameBalance_AtTheSameMoment_MakeOneLock()
        {
            TransactionData.HearPeers = async _ => { await Task.Delay(300); return new P2PClient.RelayAnswers(0, 1, 0); };
            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => VBTCService.CreateBridgeLockTx(Vault, _holder.Address, 0.7M, "0x" + new string('3', 40),
                pooled: (lockId, hash) => BridgeLockRecord.Save(new BridgeLockRecord
                {
                    LockId = lockId, SmartContractUID = Vault, OwnerAddress = _holder.Address, Amount = 0.7M, AmountSats = 70_000_000, EvmDestination = "0x" + new string('3', 40), VfxLockTxHash = hash,
                })))));

            Assert.Single(answers, a => a.Success);
            Assert.All(answers.Where(a => !a.Success), a => Assert.Contains("Insufficient balance", a.TxHashOrError));
            Assert.Equal(1, Pooled());
        }

        // ── The REST route bridges as the wallet route does ─────────────────────────────────────────────────

        /// <summary>
        /// A lock made through the REST route is minted by this node, as one made through the wallet route is: once it is
        /// broadcast, this node starts collecting its signatures and sends mintWithProof from the holder's derived Base
        /// address. Before, the route only saved the lock, and on a node that is not a caster nothing ever minted it.
        /// </summary>
        [Fact]
        public async Task ALockMadeThroughTheRestRoute_IsMintedByThisNode_FromTheHoldersBaseAddress()
        {
            var answer = await BridgeToBase();
            Assert.True(answer.Value<bool>("Success"), answer.ToString());
            var lockId = answer.Value<string>("LockId")!;

            // The mint runs in the background: wait for it to start.
            Assert.True(await _mintStarted.WaitAsync(TimeSpan.FromSeconds(10)), "no mint was started for the lock");
            var started = Assert.Single(_mintsStarted);
            Assert.Equal(lockId, started.LockId);
            Assert.Equal(ValidatorEthKeyService.DeriveBaseAddressFromAccount(_holder.Address), started.From);

            var record = BridgeLockRecord.GetByLockId(lockId)!;
            var pooled = TransactionData.GetPool().FindOne(x => x.FromAddress == _holder.Address && x.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK);
            Assert.Equal(pooled.Hash, record.VfxLockTxHash);
            Assert.Equal(pooled.Hash, answer.Value<string>("VfxLockTxHash"));
        }

        /// <summary>
        /// When the holder's derived Base address has no ETH to pay for the mint, the route refuses before anything is
        /// broadcast and names the address to fund: no lock is sent, recorded or reserved, and no signer is asked.
        /// </summary>
        [Fact]
        public async Task ABaseAddressWithNoGas_IsRefusedBeforeAnythingIsBroadcast_NamingTheAddressToFund()
        {
            _gasEth = 0M;
            var answer = await BridgeToBase();
            Assert.False(answer.Value<bool>("Success"), answer.ToString());
            var baseAddress = ValidatorEthKeyService.DeriveBaseAddressFromAccount(_holder.Address);
            Assert.Contains(baseAddress, answer.Value<string>("Message"));
            Assert.Contains("no ETH for gas", answer.Value<string>("Message"));
            Assert.Equal(0, Pooled());
            Assert.Equal(0M, BridgeLockRecord.GetLockedAmount(_holder.Address, Vault));
            Assert.Equal(0, _nodes.Asked);
            Assert.Empty(_mintsStarted);

            // Funded, the same request goes through.
            _gasEth = 0.01M;
            await Made(1);
        }

        /// <summary>The route answers a lock with the same fields as before, so callers that read them keep working.</summary>
        [Fact]
        public async Task TheRestRoutesAnswer_KeepsItsFields()
        {
            var answer = await BridgeToBase();
            Assert.True(answer.Value<bool>("Success"), answer.ToString());
            Assert.Equal(
                new[] { "Success", "Message", "LockId", "VfxLockTxHash", "SmartContractUID", "Amount", "AmountSats", "EvmDestination", "Status", "BridgeEnabled" },
                answer.Properties().Select(p => p.Name).ToArray());
            Assert.Equal(Vault, answer.Value<string>("SmartContractUID"));
            Assert.Equal(VBTCService.MinBridgeLockSats, answer.Value<long>("AmountSats"));
            Assert.Equal("0x" + new string('3', 40), answer.Value<string>("EvmDestination"));
            Assert.False(string.IsNullOrEmpty(answer.Value<string>("Status")));
        }

        /// <summary>
        /// The mint threshold this node collects signatures to is the one the providers agree on (the signer view), never one
        /// provider's word: an agreed 5 is 5, and with no agreed view it is the contract's floor of 2.
        /// </summary>
        [Fact]
        public async Task TheMintThresholdCollectedTo_IsTheAgreedSignerViews()
        {
            BaseBridgeService.ContractAddress = Proxy;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(new BaseBridgeService.SignerView(new[] { "0x01" }, 4, 5, 0));
            Assert.Equal(5, await BaseBridgeService.GetRequiredMintSignaturesFromChainAsync());
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(null);
            Assert.Equal(2, await BaseBridgeService.GetRequiredMintSignaturesFromChainAsync());
        }
    }
}
