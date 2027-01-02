using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.BrowserWalletServices;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcBlock = NBitcoin.Block;
using BtcTx = NBitcoin.Transaction;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>What a node has heard of Bitcoin, as its probe of the Electrum servers and its look-ups of addresses leave it. Put back when disposed.</summary>
    internal sealed class HeardOfBitcoin : IDisposable
    {
        private readonly ElectrumServerPool.NamedTip? _priorTip = ElectrumServerPool.LastTip;
        private readonly BtcReportService.OwnLook? _priorLook = BtcReportService.LastLook;
        private readonly Func<string, long, Task<VaultAddressLookups.Heard?>> _priorAsk = VaultAddressLookups.Ask;
        private readonly TimeSpan _priorPace = VaultAddressLookups.Pace, _priorAgain = VaultAddressLookups.AskAgainAfter;
        private readonly int _priorMost = VaultAddressLookups.MostAddresses;
        private readonly bool _priorSynced = Globals.IsChainSynced, _priorResyncing = Globals.IsResyncing;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly ConcurrentDictionary<string, Dictionary<string, int>> _histories = new();
        private readonly HashSet<string> _noCoin = new();

        public HeardOfBitcoin()
        {
            (Globals.IsChainSynced, Globals.IsResyncing, ElectrumServerPool.LastTip, BtcReportService.LastLook) = (true, false, null, null);
            VaultAddressLookups.ForgetForTests();
            VaultAddressLookups.Pace = TimeSpan.Zero;
            VaultAddressLookups.Ask = async (address, _) =>
            {
                Asked.Enqueue(address);
                if (Until is { } until) await until;
                var history = _histories.GetValueOrDefault(address) ?? new();
                return Answers ? new VaultAddressLookups.Heard(HasThrough ?? ElectrumServerPool.LastTip?.Height ?? 1_000_000, history, history.Keys.Where(t => !_noCoin.Contains(t)).ToHashSet()) : null;
            };
        }

        public ConcurrentQueue<string> Asked { get; } = new();
        public bool Answers { get; set; } = true;
        /// <summary>The servers answer no earlier than this ends.</summary>
        public Task? Until { get; set; }

        /// <summary>The servers' last block, as a probe so many minutes ago heard it.</summary>
        public void Tip(long height, double minutesAgo = 0, double blockHoursOld = 0) =>
            ElectrumServerPool.LastTip = new("s1", height, TimeUtil.GetTime() - (long)(blockHoursOld * 3600), RunningTime.UtcNow - TimeSpan.FromMinutes(minutesAgo));

        /// <summary>The last block of the server that lists the transactions, when it is not the one named.</summary>
        public long? HasThrough { get; set; }

        public void Lists(string address, string txid, long height, bool gaveACoin = true)
        {
            _histories.GetOrAdd(address, _ => new())[txid] = (int)height;
            if (!gaveACoin) _noCoin.Add(txid);
        }

        public void Forgets(string address) => _histories.TryRemove(address, out _);

        /// <summary>The servers themselves are asked, as the node does.</summary>
        public void AskTheServers() => VaultAddressLookups.Ask = _priorAsk;

        /// <summary>What a route says of the reports, once the look-ups it began have ended.</summary>
        public static async Task<JToken> Says(Func<Task<string>> route, string field = "BitcoinReporting")
        {
            _ = await route();
            await Idle();
            return JObject.Parse(await route())[field]!;
        }

        public static async Task Idle() { for (var i = 0; i < 500 && !VaultAddressLookups.IdleForTests; i++) await Task.Delay(10); }

        public void Dispose()
        {
            (ElectrumServerPool.LastTip, BtcReportService.LastLook, VaultAddressLookups.Ask, VaultAddressLookups.MostAddresses) = (_priorTip, _priorLook, _priorAsk, _priorMost);
            (Globals.IsChainSynced, Globals.IsResyncing, Globals.ValidatorAddress, VaultAddressLookups.Pace, VaultAddressLookups.AskAgainAfter) = (_priorSynced, _priorResyncing, _priorValidator, _priorPace, _priorAgain);
            VaultAddressLookups.ForgetForTests();
        }
    }

    /// <summary>
    /// The wallet says when Bitcoin's reports are late. Every answer is asked for through the route that gives it, on a chain whose reports are mined as the node mines
    /// them, by a node that has heard of Bitcoin from its servers, or from its own view as a validator.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcReportDelayTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        /// <summary>A report of a block can be mined once this many are above it, and is late after as many more as <see cref="BtcReportDelay.LateBlocks"/>.</summary>
        private const int Late = 3 + BtcReportDelay.LateBlocks;
        private readonly Btc _btc = new(Checkpoint - 11, (uint)(TimeUtil.GetTime() - 60 * 600));
        private readonly VBTCController _api = new();
        private readonly HeardOfBitcoin _heard = new();

        public BtcReportDelayTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
        }

        public override void Dispose()
        {
            _heard.Dispose();
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;
        private static long Through => BtcAttestStore.GetMeta()!.EventsThroughHeight;

        private async Task Report(long bitcoinHeight)
        {
            _btc.MineEmpty((int)Math.Max(0, bitcoinHeight + BtcAttestRules.Depth - _btc.Tip));
            var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            await Mine(Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, 0))));
        }

        private async Task<VfxTx> Mine(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
            return tx;
        }

        /// <summary>A vault with a deposit the chain has credited.</summary>
        private async Task<(string Uid, string Address, NBitcoin.Script Script)> FundedVault()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 1_000_000);
            var at = _btc.Mine(deposit);
            _heard.Lists(vault.Address, deposit.GetHash().ToString(), at);
            await Report(at);
            return vault;
        }

        private Task<VfxTx> Request(string vault)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = 0.001M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return Mine(tx);
        }

        private Task<JToken> Network() => HeardOfBitcoin.Says(_api.GetBitcoinAttestationStatus);
        private Task<JToken> Vault(string uid) => HeardOfBitcoin.Says(() => _api.GetVaultBitcoin(uid));

        private static void SaysNothing(JToken said)
        {
            Assert.Equal(BtcReportDelay.NoDelaySeen, (string)said["Status"]!);
            Assert.Equal(JTokenType.Null, said["Warning"]!.Type);
            Assert.Empty((JArray)said["WaitingTransactions"]!);
        }

        private static void CannotTell(JToken said, string why, string what = "Bitcoin progress")
        {
            Assert.Equal(BtcReportDelay.CannotVerify, (string)said["Status"]!);
            Assert.StartsWith($"This node can't check {what} right now. The last verified report covers block {Through}", (string)said["Warning"]!);
            Assert.Contains(why, (string)said["Reason"]!);
        }

        // ── Bitcoin as the servers name it ───────────────────────────────────────────────────────

        /// <summary>A hundred blocks without anything for the chain, the next regular report not due: no warning anywhere. The source, its age and the last verified block are shown.</summary>
        [Fact]
        public async Task OnAQuietDay_NoRouteWarns()
        {
            var vault = await FundedVault();
            _heard.Tip(Through + 100, minutesAgo: 2);
            foreach (var route in new Func<Task<string>>[] { _api.GetBitcoinAttestationStatus, () => _api.GetVaultBitcoin(vault.Uid), () => _api.GetContractDetails(vault.Uid), () => _api.GetWithdrawalStatus(vault.Uid) })
            {
                var said = await HeardOfBitcoin.Says(route);
                SaysNothing(said);
                Assert.Equal(Through, (long)said["LastVerifiedBitcoinHeight"]!);
                Assert.Equal(Through + 100, (long)said["BitcoinHeight"]!);
                Assert.Equal("Electrum server s1", (string)said["BitcoinSource"]!);
                Assert.InRange((long)said["BitcoinHeightAgeSeconds"]!, 120, 180);
                Assert.Contains("This node's own view", (string)said["View"]!);
            }
        }

        /// <summary>A deposit is named as late 24 blocks after it could have been reported, not one before, and no longer once its report is mined.</summary>
        [Fact]
        public async Task ALateDeposit_IsNamed_UntilItsReportIsMined()
        {
            var vault = await FundedVault();
            var through = Through;
            _btc.MineEmpty(4);
            var deposit = Pay(vault.Script, 250_000);
            var at = _btc.Mine(deposit);
            _heard.Lists(vault.Address, deposit.GetHash().ToString(), at);

            _heard.Tip(at + Late - 1);
            SaysNothing(await Vault(vault.Uid));

            _heard.Tip(at + Late);
            foreach (var route in new Func<Task<string>>[] { () => _api.GetVaultBitcoin(vault.Uid), () => _api.GetContractDetails(vault.Uid), () => _api.GetWithdrawalStatus(vault.Uid) })
            {
                var said = await HeardOfBitcoin.Says(route);
                Assert.Equal(BtcReportDelay.Delayed, (string)said["Status"]!);
                Assert.Equal($"Bitcoin reporting is delayed. The last verified report covers block {through}. Your deposit credit is pending.", (string)said["Warning"]!);
                Assert.Equal((at, 24), ((long)said["LateSinceBitcoinHeight"]!, (long)said["BlocksLate"]!));
                var named = Assert.Single((JArray)said["WaitingTransactions"]!);
                Assert.Equal(("Deposit", deposit.GetHash().ToString(), at), ((string)named["Kind"]!, (string)named["BitcoinTxid"]!, (long)named["BitcoinBlockHeight"]!));
            }
            // The chain's own answer is what it was: the same on every node.
            Assert.Null(JObject.Parse(await _api.GetVaultBitcoin(vault.Uid))["Bitcoin"]!["BitcoinReporting"]);
            // The network's reports are late then too, as this node knows by now.
            Assert.Equal($"Bitcoin reporting is delayed. The last verified report covers block {through}. Deposits and withdrawals Bitcoin has confirmed after that block are pending.", (string)(await Network())["Warning"]!);

            await Report(at);
            SaysNothing(await Vault(vault.Uid));
            SaysNothing(await Network());
        }

        /// <summary>With nothing for the chain in any block, a report is due every 144 blocks all the same.</summary>
        [Fact]
        public async Task ALateRegularReport_IsSaid_ByTheNetworkAndByAVaultNothingWaitsIn()
        {
            var vault = await FundedVault();
            var due = Through + BtcAttestRules.QuietBlocks;
            _heard.Tip(due + Late - 1);
            SaysNothing(await Network());
            SaysNothing(await Vault(vault.Uid));
            _heard.Tip(due + Late);
            foreach (var said in new[] { await Network(), await Vault(vault.Uid) })
            {
                Assert.Equal(BtcReportDelay.Delayed, (string)said["Status"]!);
                Assert.Equal(due, (long)said["LateSinceBitcoinHeight"]!);
                Assert.Empty((JArray)said["WaitingTransactions"]!);
                Assert.DoesNotContain("Your deposit", (string)said["Warning"]!);
            }
        }

        /// <summary>
        /// A node that is behind may lack the newest reports, so it calls nothing late; and it says how old the last report it has is, which no other write to the
        /// chain's view of Bitcoin makes younger.
        /// </summary>
        [Fact]
        public async Task ANodeThatIsBehind_SaysItCannotTell_AndHowOldTheLastReportIs()
        {
            var vault = await FundedVault();
            _heard.Tip(Through + BtcAttestRules.QuietBlocks + Late + 50);
            var reported = Tip;
            Store(reported, 5 * 3600 + 60);
            await AdvanceTo(reported + 3);
            var meta = BtcAttestStore.GetMeta()!;
            meta.LastModifiedHeight = Tip;
            BtcAttestStore.SaveMeta(meta);

            var synced = Globals.LastBlock;
            Globals.LastBlock = new VfxBlock { Height = synced.Height, Hash = synced.Hash, Timestamp = TimeUtil.GetTime() - 600 };
            foreach (var restarted in new[] { false, true })
            {
                if (restarted) BtcReportDelay.ForgetCoveredForTests();
                foreach (var said in new[] { await Network(), await Vault(vault.Uid) })
                {
                    CannotTell(said, "last VFX block is 10 minutes old");
                    Assert.EndsWith(" and is 5 hours old.", (string)said["Warning"]!);
                    Assert.Equal((reported, 5), ((long)said["LastReportVfxHeight"]!, (long)said["LastReportAgeHours"]!));
                }
            }
            Globals.LastBlock = synced;
            Globals.IsChainSynced = false;
            CannotTell(await Network(), "still catching up");
            Globals.IsChainSynced = true;
            Assert.Equal(BtcReportDelay.Delayed, (string)(await Network())["Status"]!);
        }

        private static void Store(long height, long secondsOld) =>
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = height, Hash = $"stored-{height}", Timestamp = TimeUtil.GetTime() - secondsOld, Transactions = new List<VfxTx>() });

        /// <summary>The last report is as old as the part that completed it, and a report that only replaces Bitcoin's headers does not make it younger.</summary>
        [Fact]
        public async Task TheLastReport_IsAsOldAsItsLastPart()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Enumerable.Range(0, 450).Select(i => Pay(vault.Script, 1_000 + i)).ToArray());
            _btc.MineEmpty(BtcAttestRules.Depth);
            var parts = BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, at + BtcAttestRules.Depth), 0);
            Assert.True(parts.Count >= 2, $"expected several parts, got {parts.Count}");
            _heard.Tip(at + 10);

            await Mine(Signed(parts[0]));
            Store(Tip, 5 * 3600 + 60);
            foreach (var part in parts.Skip(1)) await Mine(Signed(part));
            var completed = Tip;
            Store(completed, 2 * 3600 + 60);
            Assert.Equal(at, Through);
            var said = await Network();
            Assert.Equal((completed, 2), ((long)said["LastReportVfxHeight"]!, (long)said["LastReportAgeHours"]!));

            var heavier = _btc.ForkAfter(at + 1);
            heavier.MineEmpty(BtcAttestRules.Depth);
            await Mine(Signed(BtcBlockScanner.BuildHeaderReplacement(at + 1, heavier.HeaderHexes(at + 2, heavier.Tip), 0)));
            Store(Tip, 60);
            said = await Network();
            Assert.Equal((at, completed, 2), ((long)said["LastVerifiedBitcoinHeight"]!, (long)said["LastReportVfxHeight"]!, (long)said["LastReportAgeHours"]!));
        }

        /// <summary>No server has named a block, or it was long ago, or the block named tells nothing of now: this node cannot tell, which is another thing than a delay.</summary>
        [Fact]
        public async Task WithoutASource_TheNodeSaysItCannotTell()
        {
            var vault = await FundedVault();
            CannotTell(await Vault(vault.Uid), "No Electrum server has named");
            Assert.Equal(JTokenType.Null, (await Network())["BitcoinSource"]!.Type);
            _heard.Tip(Through + 200, minutesAgo: 31);
            CannotTell(await Network(), "31 minutes ago");
            _heard.Tip(Through + 200, blockHoursOld: 4.1);
            CannotTell(await Network(), "is 4 hours old");
            _heard.Tip(BtcAttestStore.GetMeta()!.TipHeight - 4);
            CannotTell(await Network(), "below the last one the chain knows");
            _heard.Tip(2_000_000);
            CannotTell(await Network(), "further on than Bitcoin can be");
            _heard.Tip(Through + 100);
            SaysNothing(await Network());
        }

        // ── The vault's addresses ────────────────────────────────────────────────────────────────

        /// <summary>No answer waits for a server: until one has given the vault's transactions the route says that it is looking, and once it refuses, that it cannot tell.</summary>
        [Fact]
        public async Task ARouteNeverWaitsForAServer()
        {
            var vault = await FundedVault();
            _heard.Tip(Through + 100);
            var answers = new TaskCompletionSource();
            (_heard.Until, _heard.Answers) = (answers.Task, false);
            var asked = _api.GetVaultBitcoin(vault.Uid);
            Assert.True(asked.IsCompleted);
            var said = JObject.Parse(await asked)["BitcoinReporting"]!;
            Assert.Equal((BtcReportDelay.Checking, JTokenType.Null), ((string)said["Status"]!, said["Warning"]!.Type));
            _ = await _api.GetVaultBitcoin(vault.Uid);
            answers.SetResult();
            await HeardOfBitcoin.Idle();
            CannotTell(JObject.Parse(await _api.GetVaultBitcoin(vault.Uid))["BitcoinReporting"]!, "No Bitcoin server that has the latest blocks", "this vault's Bitcoin transactions");
            Assert.Equal(new[] { vault.Address }, _heard.Asked); // one look-up for all three
        }

        /// <summary>However many addresses are asked for, so many are kept, and of each so many transactions: the earliest, which a report is late for first.</summary>
        [Fact]
        public async Task TheLookUpsKept_AreBounded()
        {
            VaultAddressLookups.MostAddresses = 3;
            for (var i = 0; i < 150; i++) _heard.Lists("a0", i.ToString("x64"), 1_150 - i);
            for (var i = 0; i < 10; i++)
            {
                VaultAddressLookups.Of($"a{i}", 1_000, out _);
                await HeardOfBitcoin.Idle();
                if (i != 0) continue;
                var kept = VaultAddressLookups.Of("a0", 1_000, out _)!.Transactions;
                Assert.Equal((100, 1_001), (kept.Count, kept[0].Height));
                Assert.Equal(1_001, VaultAddressLookups.EarliestAbove(1_000, TimeSpan.FromHours(1)));
                Assert.Equal(1_051, VaultAddressLookups.EarliestAbove(1_050, TimeSpan.FromHours(1)));
                Assert.Null(VaultAddressLookups.EarliestAbove(1_000, TimeSpan.Zero)); // not lately
            }
            Assert.Null(VaultAddressLookups.EarliestAbove(1_000, TimeSpan.FromHours(1))); // the first has made room
            Assert.Equal(10, _heard.Asked.Count);
            Assert.NotNull(VaultAddressLookups.Of("a9", 1_000, out _));
            Assert.Equal(10, _heard.Asked.Count); // kept, not asked for again
        }

        // ── A withdrawal ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Bitcoin has confirmed a withdrawal's payment and no report says so. Its routes still say that nothing needs to be done, which is true, and now also why it does
        /// not go on. Once the report is mined the withdrawal is closed and waits for nothing.
        /// </summary>
        [Fact]
        public async Task ALatePaymentOfAWithdrawal_IsNamed_OnEveryRouteThatShowsTheWithdrawal()
        {
            var vault = await FundedVault();
            var request = await Request(vault.Uid);
            var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!;
            Assert.Equal(VaultWithdrawalState.Pinned, row.State);
            Func<Task<string>> pin = () => _api.GetWithdrawalPin(vault.Uid, request.Hash);

            // Its payment is not on Bitcoin yet, and the regular report is late: the withdrawal waits for reports whatever Bitcoin does.
            _heard.Tip(Through + BtcAttestRules.QuietBlocks + Late);
            var said = await HeardOfBitcoin.Says(pin);
            Assert.EndsWith("This withdrawal can't be completed until reports go on.", (string)said["Warning"]!);
            Assert.Empty((JArray)said["WaitingTransactions"]!);

            var payment = BtcTx.Parse(row.Pins.Single().TxHex, NBitcoin.Network.Main);
            var at = _btc.Mine(payment);
            _heard.Lists(vault.Address, row.Pins.Single().Txid, at);
            VaultAddressLookups.ForgetForTests();
            _heard.Tip(at + Late);
            said = await HeardOfBitcoin.Says(pin);
            Assert.EndsWith("Bitcoin has confirmed this withdrawal's transaction. The withdrawal is completed once a report covers it.", (string)said["Warning"]!);
            var named = Assert.Single((JArray)said["WaitingTransactions"]!);
            Assert.Equal(("Withdrawal", row.Pins.Single().Txid, request.Hash), ((string)named["Kind"]!, (string)named["BitcoinTxid"]!, (string)named["WithdrawalRequestHash"]!));
            Assert.Contains("Nothing needs to be done", (string)JObject.Parse(await pin())["Withdrawal"]!["Summary"]!);

            var completion = JObject.FromObject(BtcVaultView.CompletionAnswer(vault.Uid, request.Hash)!);
            Assert.Equal((string)said["Warning"]!, (string)completion["BitcoinReporting"]!["Warning"]!);
            var inTheVault = await Vault(vault.Uid);
            Assert.EndsWith("A payment from this vault is not recorded yet.", (string)inTheVault["Warning"]!);
            Assert.Single((JArray)inTheVault["WaitingTransactions"]!);
            var browser = JObject.FromObject(((Microsoft.AspNetCore.Mvc.OkObjectResult)new VerifiedXCore.Controllers.WalletController().VBTCWithdrawPin(vault.Uid, request.Hash)).Value!);
            Assert.Equal((string)said["Warning"]!, (string)browser["bitcoinReporting"]!["Warning"]!);

            await Report(at);
            _heard.Tip(Through + BtcAttestRules.QuietBlocks + Late);
            Assert.Equal(JTokenType.Null, (await HeardOfBitcoin.Says(pin)).Type);
        }

        /// <summary>A withdrawal several vaults pay is followed by its one request: what waits in any of them is named there.</summary>
        [Fact]
        public async Task TheRouteOfAllSharesOfAWithdrawal_SaysItToo()
        {
            var vault = await FundedVault();
            var request = await Request(vault.Uid);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins.Single();
            var at = _btc.Mine(BtcTx.Parse(pin.TxHex, NBitcoin.Network.Main));
            _heard.Lists(vault.Address, pin.Txid, at);
            _heard.Tip(at + Late);
            var said = await HeardOfBitcoin.Says(() => Task.FromResult(_api.GetWithdrawalRequestShares(request.Hash)));
            Assert.Equal(BtcReportDelay.Delayed, (string)said["Status"]!);
            Assert.Equal(pin.Txid, (string)Assert.Single((JArray)said["WaitingTransactions"]!)["BitcoinTxid"]!);
        }

        // ── What a list of an address says, and does not ─────────────────────────────────────────

        /// <summary>
        /// A transaction listed in a block a reorganisation may still drop is not taken up, and one vault's list says nothing of another vault: neither does one server's list
        /// for a vault nobody asks about any more make every vault's reports late.
        /// </summary>
        [Fact]
        public async Task OneVaultsList_DoesNotMakeAnotherVaultsReportsLate()
        {
            var vault = await FundedVault();
            var other = await CreateVault(Tip + 1);
            var listed = Through + 60;
            _heard.Lists(other.Address, new string('a', 64), listed);
            _heard.Tip(listed); // in the last block
            SaysNothing(await Vault(other.Uid));
            _heard.Forgets(other.Address);
            _heard.Tip(listed + Late);
            SaysNothing(await Vault(vault.Uid));
            SaysNothing(await Network());

            VaultAddressLookups.ForgetForTests();
            _heard.Lists(other.Address, new string('a', 64), listed); // there for good
            Assert.Equal(listed, (long)(await Vault(other.Uid))["LateSinceBitcoinHeight"]!);
            Assert.Equal(listed, (long)(await Network())["LateSinceBitcoinHeight"]!);
            SaysNothing(await Vault(vault.Uid));
        }

        /// <summary>A list of a server that is behind is no proof that nothing waits.</summary>
        [Fact]
        public async Task AListOfAServerThatIsBehind_IsNotTakenForTheWhole()
        {
            var vault = await FundedVault();
            _heard.Tip(Through + 100);
            _heard.HasThrough = Through + 40;
            CannotTell(await Vault(vault.Uid), "No Bitcoin server that has the latest blocks", "this vault's Bitcoin transactions");
            VaultAddressLookups.ForgetForTests();
            _heard.HasThrough = Through + 99;
            SaysNothing(await Vault(vault.Uid));
        }

        /// <summary>
        /// A list that goes as far as a report can be late for tells what waits there, also when the servers give no newer one: what is in those blocks does not change. Once
        /// a report can be late for a block after them it tells no more.
        /// </summary>
        [Fact]
        public async Task AListThatGoesFarEnough_Holds_WhenTheServersGiveNoNewerOne()
        {
            var vault = await FundedVault();
            VaultAddressLookups.AskAgainAfter = TimeSpan.Zero;
            var listedTo = Through + 100;
            _heard.Tip(listedTo);
            SaysNothing(await Vault(vault.Uid));
            await HeardOfBitcoin.Idle();
            var asked = _heard.Asked.Count;
            _heard.Answers = false;
            SaysNothing(await Vault(vault.Uid));
            Assert.Equal(asked + 1, _heard.Asked.Count); // asked again, without an answer
            _heard.Tip(listedTo + BtcReportDelay.LateBlocks);
            SaysNothing(await Vault(vault.Uid));
            _heard.Tip(listedTo + BtcReportDelay.LateBlocks + 1);
            CannotTell(await Vault(vault.Uid), "No Bitcoin server that has the latest blocks", "this vault's Bitcoin transactions");
        }

        /// <summary>A list made above a report lacks what that report covered. When Bitcoin reorganises and the report is taken back, the list is made again at once.</summary>
        [Fact]
        public async Task WhenAReportIsTakenBack_TheListIsMadeAgain()
        {
            var vault = await FundedVault();
            _btc.MineEmpty(4);
            var deposit = Pay(vault.Script, 250_000);
            var at = _btc.Mine(deposit);
            _heard.Lists(vault.Address, deposit.GetHash().ToString(), at);
            await Report(at);
            _heard.Tip(at + 60);
            SaysNothing(await Vault(vault.Uid));

            var heavier = _btc.ForkAfter(at - 1);
            heavier.MineEmpty(1);
            var again = heavier.Mine(deposit);
            heavier.MineEmpty(BtcAttestRules.Depth);
            await Mine(Signed(BtcBlockScanner.BuildRewind(at - 1, heavier.HeaderHexes(at, heavier.Tip), 0)));
            Assert.Equal(at - 1, Through);
            _heard.Lists(vault.Address, deposit.GetHash().ToString(), again);

            Assert.Equal(BtcReportDelay.Checking, (string)JObject.Parse(await _api.GetVaultBitcoin(vault.Uid))["BitcoinReporting"]!["Status"]!);
            await HeardOfBitcoin.Idle();
            var said = await Vault(vault.Uid);
            Assert.Equal((BtcReportDelay.Delayed, again), ((string)said["Status"]!, (long)said["LateSinceBitcoinHeight"]!));
            Assert.Equal(deposit.GetHash().ToString(), (string)Assert.Single((JArray)said["WaitingTransactions"]!)["BitcoinTxid"]!);
        }

        /// <summary>Of a busy address only the earliest transactions are kept. Once reports have covered all of those, the list is made again: the ones after them can be late too.</summary>
        [Fact]
        public async Task WhenAllThatIsKeptOfABusyAddressIsReported_TheListIsMadeAgain()
        {
            var vault = await FundedVault();
            _btc.MineEmpty(36);
            var at = _btc.Mine(Pay(vault.Script, 250_000));
            for (var i = 0; i < VaultAddressLookups.MostOfAnAddress; i++) _heard.Lists(vault.Address, i.ToString("x64"), at);
            var (after, later) = (new string('b', 64), at + 10);
            _heard.Lists(vault.Address, after, later);
            _heard.Tip(later + BtcAttestRules.Depth);
            SaysNothing(await Vault(vault.Uid));
            Assert.Single(_heard.Asked);

            await Report(at);
            _heard.Tip(later + Late);
            var said = await Vault(vault.Uid);
            Assert.Equal((BtcReportDelay.Delayed, later), ((string)said["Status"]!, (long)said["LateSinceBitcoinHeight"]!));
            Assert.Equal(after, (string)Assert.Single((JArray)said["WaitingTransactions"]!)["BitcoinTxid"]!);
            Assert.Equal(2, _heard.Asked.Count); // once more, and not at every answer
        }

        /// <summary>A transaction that gave the vault no coin and is no payment the chain has fixed is not called a deposit: it can be Bitcoin leaving the vault.</summary>
        [Fact]
        public async Task ATransactionThatGaveTheVaultNothing_IsNotCalledADeposit()
        {
            var vault = await FundedVault();
            var at = Through + 5;
            _heard.Lists(vault.Address, new string('b', 64), at, gaveACoin: false);
            _heard.Tip(at + Late);
            var said = await Vault(vault.Uid);
            Assert.EndsWith("A Bitcoin transaction of this vault is not recorded yet.", (string)said["Warning"]!);
            Assert.Equal("Transaction", (string)Assert.Single((JArray)said["WaitingTransactions"]!)["Kind"]!);
        }

        /// <summary>A deposit that a rewind took back and that Bitcoin has mined again waits for its credit like any other.</summary>
        [Fact]
        public async Task ADepositTakenBackByARewind_WaitsForItsCreditAgain()
        {
            var vault = await FundedVault();
            var (deposit, at) = (Pay(vault.Script, 10_000), Through + 5);
            _heard.Lists(vault.Address, deposit.GetHash().ToString(), at);
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = Outpoint(deposit, 0), SmartContractUID = vault.Uid, ValueSats = 10_000, CreatedInHeight = at - 1, Status = VaultCoinStatus.Orphaned, LastModifiedHeight = Tip }, null);
            _heard.Tip(at + Late);
            Assert.EndsWith("Your deposit credit is pending.", (string)(await Vault(vault.Uid))["Warning"]!);
        }

        /// <summary>The newest keys' addresses are looked up, those of ten keys a vault, and it is said when there are more.</summary>
        [Fact]
        public async Task OfAVaultWithManyKeys_TheNewestAreLookedUp_AndThatIsSaid()
        {
            var vault = await FundedVault();
            var first = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            var newer = Enumerable.Range(1, BtcReportDelay.KeysOfAVault).Select(_ => NewTaprootAddress()).ToList();
            foreach (var (address, i) in newer.Select((a, i) => (a, i)))
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    ScriptHex = ScriptOf(address).ToHex(), SmartContractUID = vault.Uid, DepositAddress = address, Generation = i + 1, CreatedAtVfxHeight = Tip,
                    WatchFromBitcoinHeight = first.WatchFromBitcoinHeight, MinSigners = first.MinSigners,
                });
            _heard.Tip(Through + 100);
            var said = await Vault(vault.Uid);
            SaysNothing(said);
            Assert.Contains("newest keys", (string)said["Reason"]!);
            Assert.Equal(Enumerable.Reverse(newer), _heard.Asked);
        }

        /// <summary>However fast addresses are asked for, the servers are asked for one at a time and at a pace.</summary>
        [Fact]
        public async Task LookUpsKeepAPace()
        {
            VaultAddressLookups.Pace = TimeSpan.FromMilliseconds(200);
            var from = RunningTime.UtcNow;
            for (var i = 0; i < 4; i++) VaultAddressLookups.Of($"p{i}", 1_000, out _);
            await HeardOfBitcoin.Idle();
            Assert.Equal(4, _heard.Asked.Count);
            Assert.True(RunningTime.UtcNow - from >= TimeSpan.FromMilliseconds(550), // (three waits; each can end a little early)
                 $"{RunningTime.UtcNow - from}");
        }

        /// <summary>Before the chain's first report there is none to speak of, only the block its view begins from.</summary>
        [Fact]
        public async Task BeforeTheFirstReport_NoneIsSpokenOf()
        {
            await Start();
            Assert.Equal($"This node can't check Bitcoin progress right now. No report has been verified yet; the chain's view of Bitcoin begins after block {Checkpoint}.", (string)(await Network())["Warning"]!);
            _heard.Tip(Checkpoint + BtcAttestRules.QuietBlocks + Late);
            Assert.StartsWith("Bitcoin reporting is delayed. No report has been verified yet;", (string)(await Network())["Warning"]!);
        }

        /// <summary>Of a block reported in parts, a deposit the parts so far have credited waits for nothing; the one after it does.</summary>
        [Fact]
        public async Task WhileABlockIsReportedInParts_WhatIsCreditedAlreadyIsNotNamed()
        {
            var vault = await FundedVault();
            var (first, second) = (Pay(vault.Script, 10_000), Pay(vault.Script, 20_000));
            var at = _btc.Mine(first, second);
            foreach (var tx in new[] { first, second }) _heard.Lists(vault.Address, tx.GetHash().ToString(), at);
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = Outpoint(first, 0), SmartContractUID = vault.Uid, ValueSats = 10_000, CreatedInHeight = at, LastModifiedHeight = Tip }, null);
            var meta = BtcAttestStore.GetMeta()!;
            (meta.PendingPartBlockHeight, meta.PendingNextPart) = (at, 2);
            BtcAttestStore.SaveMeta(meta);
            _heard.Tip(at + Late);
            var said = await Vault(vault.Uid);
            Assert.Equal((BtcReportDelay.Delayed, at), ((string)said["Status"]!, (long)said["LateSinceBitcoinHeight"]!));
            Assert.Equal(second.GetHash().ToString(), (string)Assert.Single((JArray)said["WaitingTransactions"]!)["BitcoinTxid"]!);
        }

        // ── A validator ──────────────────────────────────────────────────────────────────────────

        private sealed class View : IBtcChainView
        {
            private readonly Btc _chain;
            public View(Btc chain) { _chain = chain; }
            public long TipHeight => _chain.Tip;
            public BtcHeader? HeaderAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Header(height) : null;
            public BtcBlock? BlockAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Block(height) : null;
        }

        private Task Round()
        {
            Globals.ValidatorAddress = Signers[0].Address;
            return BtcReportService.StepAsync(new View(_btc), (_, _, _, _) => Task.CompletedTask, CancellationToken.None);
        }

        /// <summary>A validator goes by its own view of Bitcoin, which has read the blocks: it needs no server to call a report late, nor to say that none is.</summary>
        [Fact]
        public async Task AValidator_GoesByItsOwnViewOfBitcoin()
        {
            var vault = await FundedVault();
            (_heard.Answers, ElectrumServerPool.LastTip) = (false, null);
            _btc.MineEmpty(30);
            await Round();
            var said = await Vault(vault.Uid);
            SaysNothing(said);
            Assert.Equal(("this validator's own view of Bitcoin", _btc.Tip), ((string)said["BitcoinSource"]!, (long)said["BitcoinHeight"]!));

            var at = _btc.Mine(Pay(vault.Script, 250_000));
            _btc.MineEmpty(Late - 1);
            await Round();
            SaysNothing(await Network());
            _btc.MineEmpty(1);
            await Round();
            said = await Network();
            Assert.Equal((BtcReportDelay.Delayed, at, 24), ((string)said["Status"]!, (long)said["LateSinceBitcoinHeight"]!, (long)said["BlocksLate"]!));
            Assert.Equal(BtcReportDelay.Delayed, (string)(await Vault(vault.Uid))["Status"]!);

            await Report(at);
            await Round();
            SaysNothing(await Network());

            // Its own view has stopped: a server's word is taken, and without one it cannot tell.
            BtcReportService.LastLook = BtcReportService.LastLook! with { AtUtc = RunningTime.UtcNow - TimeSpan.FromMinutes(31) };
            CannotTell(await Network(), "31 minutes ago");
            _heard.Tip(Through + 10);
            Assert.Equal("Electrum server s1", (string)(await Network())["BitcoinSource"]!);
        }

        // ── The browser wallet ───────────────────────────────────────────────────────────────────

        [Fact]
        public async Task TheBrowserWallet_ShowsTheWarningOnTheVault()
        {
            var vault = await FundedVault();
            _heard.Tip(Through + BtcAttestRules.QuietBlocks + Late);
            JToken Listed() => JArray.FromObject(WalletVbtcService.GetVBTCContracts(Minter.Address, out _)).Single(c => (string)c["scUID"]! == vault.Uid)["bitcoinReporting"]!;
            Assert.StartsWith("Bitcoin reporting is delayed.", (string)Listed()["Warning"]!);
            Assert.StartsWith("Bitcoin reporting is delayed.", (string)JObject.FromObject(WalletVbtcService.GetWithdrawStatus(vault.Uid))["bitcoinReporting"]!["Warning"]!);
            // As its route writes it, and as its page reads it.
            var written = System.Text.Json.JsonSerializer.Serialize(WalletVbtcService.GetWithdrawStatus(vault.Uid), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.Contains("\"bitcoinReporting\":{\"view\":", written);
            Assert.Contains("\"warning\":\"Bitcoin reporting is delayed.", written);
            var page = new VerifiedXCore.Controllers.WalletController().Index().Content;
            Assert.Contains("vbtcReports(c.bitcoinReporting)", page);
            Assert.Contains("esc(r.warning)", page);
            _heard.Tip(Through + 50);
            await HeardOfBitcoin.Idle();
            SaysNothing(Listed());
        }
    }

    /// <summary>A route that shows a watched vault's Bitcoin, which says how far the reports go and not that they are late, also gives this node's view of the reports.</summary>
    [Trait("Category", "CodeRules")]
    public class BitcoinReportingRouteTests
    {
        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") => Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        [Fact]
        public void EveryAnswerWithAVaultsBitcoin_SaysWhetherReportsAreLate()
        {
            var path = Path.Combine(Root(), "VerifiedXCore", "Bitcoin", "Controllers", "VBTCController.cs");
            var answers = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes().OfType<AnonymousObjectCreationExpressionSyntax>()
                .Where(a => a.Initializers.Any(i => i.NameEquals?.Name.Identifier.Text is "Bitcoin" or "Exit" || i.Expression.ToString().Contains("BtcVaultView.Network(")))
                .Select(a => a.Initializers.Select(i => i.NameEquals?.Name.Identifier.Text).ToList()).ToList();
            Assert.True(answers.Count >= 7, $"only {answers.Count} found: the rule looks for the wrong names");
            Assert.All(answers, names => Assert.Contains("BitcoinReporting", names));
        }
    }
}
