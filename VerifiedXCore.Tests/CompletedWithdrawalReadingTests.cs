using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.CompletedWithdrawalConfirmation;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Who completes a withdrawal names any transaction. What a balance check reads from Bitcoin servers does not follow from the names:
    /// only the vault's own transactions are read, each once, and what is read in a check, and in a pass of many, has an end, from
    /// which the next goes on. Through the checks themselves, over stored withdrawals, against servers on loopback that count what
    /// they are asked for and what they give.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class CompletedWithdrawalReadingTests : IDisposable
    {
        private static readonly Network Net = Network.TestNet;
        private static readonly BitcoinAddress Vault = new NBitcoin.Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net);
        private static readonly BitcoinAddress Dest = new NBitcoin.Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Net);
        private static long Height => Globals.V2WithdrawalOwnerAddBackFixHeight + 1;

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"cwr_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly List<ClientSettings>? _priorServers = Globals.ClientSettings;
        private readonly Func<string, string?> _priorResolve = ResolveDepositAddress;
        private readonly (long, long, long, int, TimeSpan, int, TimeSpan, TimeSpan) _priorLimits = (LookupAllowance.MostOfACheck, LookupAllowance.LeastOfARequest, LookupAllowance.MostMsOfAFill, MostRowsKept, SeenTtl, DepositBalanceLookup.MostHistoryRows, DepositBalanceLookup.SteadyFor, FoundTtl);
        private readonly BitcoinServer _server = new();
        private readonly string _vault = "vault:" + Guid.NewGuid().ToString("N");
        private long _clock = 1_700_000_000;

        public CompletedWithdrawalReadingTests()
        {
            Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            Globals.BTCNetwork = Net;
            Globals.ClientSettings = new List<ClientSettings> { _server.Settings };
            ResolveDepositAddress = _ => Vault.ToString();
            ResetForTests();
            DepositBalanceLookup.ClearCache();
            DepositBalanceLookup.ForgetSteadyForTests();
            DbContext.Initialize();
        }

        public void Dispose()
        {
            _server.Dispose();
            (LookupAllowance.MostOfACheck, LookupAllowance.LeastOfARequest, LookupAllowance.MostMsOfAFill, MostRowsKept, SeenTtl, DepositBalanceLookup.MostHistoryRows, DepositBalanceLookup.SteadyFor, FoundTtl) = _priorLimits;
            ResolveDepositAddress = _priorResolve;
            ResetForTests();
            DepositBalanceLookup.ClearCache();
            DepositBalanceLookup.ForgetSteadyForTests();
            Globals.ClientSettings = _priorServers;
            Globals.BTCNetwork = _priorNetwork;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        /// <summary>
        /// A withdrawal of 0.01 BTC for each of <paramref name="inputs"/> coins of the vault (or of <paramref name="from"/>), as the validators sign them, each coin from a deposit
        /// transaction of its own that is <paramref name="depositBytes"/> longer than it has to be.
        /// </summary>
        private (string Txid, decimal Amount) Withdrawal(int inputs, int confirmations, int depositBytes = 0, BitcoinAddress? from = null)
        {
            var tx = Net.CreateTransaction();
            for (var i = 0; i < inputs; i++)
            {
                var deposit = Net.CreateTransaction();
                deposit.Inputs.Add(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0), new Script(new byte[depositBytes]));
                deposit.Outputs.Add(Money.Coins(0.01M), from ?? Vault);
                _server.Add(deposit, 100);
                tx.Inputs.Add(new OutPoint(deposit.GetHash(), 0));
            }
            tx.Outputs.Add(Money.Coins(0.01M * inputs) - Money.Satoshis(1_000), Dest);
            _server.Add(tx, confirmations);
            return (tx.GetHash().ToString(), 0.01M * inputs);
        }

        private void Completed((string Txid, decimal Amount) withdrawal, string? vault = null, string? to = null) =>
            Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
            {
                RequestorAddress = "xOwner", OriginalUniqueId = Guid.NewGuid().ToString("N"), SmartContractUID = vault ?? _vault, TransactionHash = "req-" + Guid.NewGuid().ToString("N"),
                Amount = withdrawal.Amount, BTCDestination = to ?? Dest.ToString(), FeeRate = 10, Timestamp = _clock, RequestBlockHeight = 100, Status = VBTCWithdrawalStatus.Completed,
                IsCompleted = true, BTCTxHash = withdrawal.Txid, CompletionTimestamp = _clock++,
            }));

        /// <summary>A transaction of someone else's: <paramref name="outputs"/> payments, and <paramref name="signature"/> bytes of signatures.</summary>
        private (string Txid, decimal Amount) Foreign(int outputs, int signature = 0, int confirmations = 100)
        {
            var spent = Net.CreateTransaction();
            spent.Inputs.Add(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0));
            spent.Outputs.Add(Money.Coins(1), Dest);
            _server.Add(spent, 200);
            var tx = Net.CreateTransaction();
            tx.Inputs.Add(new OutPoint(spent.GetHash(), 0));
            if (signature > 0) tx.Inputs[0].WitScript = new WitScript(new[] { new byte[signature] });
            for (var i = 0; i < outputs; i++) tx.Outputs.Add(Money.Satoshis(1_000), Dest);
            _server.Add(tx, confirmations);
            return (tx.GetHash().ToString(), 0.01M);
        }

        private static Task<OwnerDepositCheck> OwnerNeeds(decimal amount, string vault) => VbtcOwnerDeposit.CheckAsync(() => Vault.ToString(), amount, false, false, vault, Height);

        /// <summary>One check, a while after the last: what it says is not counted, and what it asked the server for and got.</summary>
        private async Task<(decimal? NotCounted, int Requests, long Bytes)> Check(string? vault = null)
        {
            DepositBalanceLookup.ClearCache();
            var (requests, bytes) = (_server.Asked.Count, _server.BytesGiven);
            var notCounted = await NotYetCountedAmountAsync(vault ?? _vault, Height);
            return (notCounted, _server.Asked.Count - requests, _server.BytesGiven - bytes);
        }

        private async Task Expect(decimal? notCounted, int requests)
        {
            var check = await Check();
            Assert.Equal((notCounted, requests), (check.NotCounted, check.Requests));
        }

        [Fact]
        public async Task AWithdrawalIsReadOnce_AndItsConfirmationComesWithTheVaultsHistory()
        {
            var withdrawal = Withdrawal(3, 0);
            Completed(withdrawal);
            await Expect(0.03M, 0);                                // not in a block: nothing of it is needed
            _server.Confirm(withdrawal.Txid, 2);
            await Expect(0M, 4);                                   // the transaction, and the three deposits it spends
            for (var i = 0; i < 3; i++)
                await Expect(0M, 0);
            _server.Confirm(withdrawal.Txid, 0);
            await Expect(0.03M, 0);                                // what is kept says nothing of whether it is confirmed
            _server.Confirm(withdrawal.Txid, CacheAfterConfirmations);
            await Expect(0M, 0);
            var histories = _server.Histories;
            await Expect(0M, 0);                                   // deep: not even the history
            Assert.Equal(histories, _server.Histories);
        }

        /// <summary>
        /// A withdrawal that names a transaction of someone else's, large by its payments or its signatures, one no server knows, or something
        /// that is none: nothing is read of it, in no check, and it is not added back. The vault's owner has an answer all the same.
        /// </summary>
        [Fact]
        public async Task NothingIsReadOfATransactionThatIsNotTheVaults()
        {
            for (var i = 0; i < 4; i++) Completed(Foreign(1, signature: 1_000_000));
            for (var i = 0; i < 4; i++) Completed(Foreign(3_150));
            Completed(Foreign(1, confirmations: 0));
            Completed((new string('a', 64), 0.01M));
            Completed(("not a transaction", 0.01M));
            Completed((Withdrawal(1, 100).Txid, 0.01M), to: new string('x', 28_000)); // paid nobody that can be paid
            Completed(Withdrawal(1, 3));
            _server.Balance = 100_000_000;
            for (var i = 0; i < 4; i++)
                using (i < 2 ? null : ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                {
                    var check = await Check();
                    Assert.Equal((0.12M, i == 0 ? 2 : 0), (check.NotCounted, check.Requests));
                    Assert.InRange(check.Bytes, 0, 2_000);
                    Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.88M), await OwnerNeeds(0.5M, _vault));
                }
            Assert.InRange(RowsKeptForTests, 1, 11);
        }

        /// <summary>
        /// A transaction that pays the vault something, so that it is in its history, and spends coins of others: it is read, those it spends
        /// are not. Each later history is asked about them, with nothing read again: a server can leave a deposit out once.
        /// </summary>
        [Fact]
        public async Task ATransactionThatOnlyPaysTheVault_IsReadWithoutThoseItSpends()
        {
            var tx = Net.CreateTransaction();
            for (var i = 0; i < 300; i++) tx.Inputs.Add(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0));
            tx.Outputs.Add(Money.Satoshis(600), Vault);
            tx.Outputs.Add(Money.Coins(1), Dest);
            _server.Add(tx, 100);
            Completed((tx.GetHash().ToString(), 0.5M));
            await Expect(0.5M, 1);
            Assert.Equal(0, RowsKeptForTests);                     // its 300 inputs are not kept
            await Expect(0.5M, 0);

            foreach (var confirmations in new[] { 3, 100 })
            {
                var withdrawal = Withdrawal(1, confirmations);
                Completed(withdrawal);
                _server.Hidden = _server.Get(withdrawal.Txid).Inputs[0].PrevOut.Hash.ToString();
                await Expect(0.51M, 1);
                await Expect(0.51M, 0);
                _server.Hidden = null;
                await Expect(0.5M, 2);                             // the withdrawal again, and its deposit
                await Expect(0.5M, 0);
            }
        }

        /// <summary>A transaction Bitcoin's nodes would not pass on is no withdrawal's: it is not added back, and nothing about it is asked again.</summary>
        [Theory]
        [InlineData(1, MaxWeight / 4)]
        [InlineData(MaxInputs + 1, 0)]
        public async Task ATransactionTooLargeForAWithdrawal_IsAskedForOnce(int inputs, int extraBytes)
        {
            var tx = Net.CreateTransaction();
            for (var i = 0; i < inputs; i++) tx.Inputs.Add(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0));
            tx.Outputs.Add(Money.Coins(1), Vault);
            tx.Outputs.Add(Money.Zero, new Script(new byte[extraBytes]));
            _server.Add(tx, 3);
            Completed((tx.GetHash().ToString(), 0.5M));

            await Expect(0.5M, 1);
            await Expect(0.5M, 0);
        }

        // ── Without a history ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// No server gives the vault's history (it is too long for them): each transaction is asked for by its txid. The balance is then of any
        /// server, which can be some blocks behind, so a withdrawal is added back once it is deep, and nothing else is read of it before.
        /// </summary>
        [Fact]
        public async Task WithoutAHistory_AWithdrawalCountsOnceItIsDeep_AndIsReadOnce()
        {
            _server.NoHistory = true;
            var withdrawal = Withdrawal(3, 0);
            Completed(withdrawal);
            await Expect(0.03M, 1);                                // its confirmations
            await Expect(0.03M, 0);                                // remembered for a while: it has no fewer later
            SeenTtl = TimeSpan.Zero;
            _server.Confirm(withdrawal.Txid, CacheAfterConfirmations - 1);
            await Expect(0.03M, 1);
            _server.Confirm(withdrawal.Txid, CacheAfterConfirmations);
            await Expect(0M, 5);                                   // its confirmations, the transaction, the three deposits it spends
            await Expect(0M, 0);
        }

        /// <summary>
        /// However large the named transactions are, and by what, each is read once, also while blocks are filled, where a single answer can be
        /// more than a vault's share.
        /// </summary>
        [Theory]
        [InlineData(5, 1, 1_000_000)]
        [InlineData(12, 3_000, 0)]
        public async Task WithoutAHistory_LargeTransactionsAreReadOnceToo(int names, int outputs, int signature)
        {
            (_server.NoHistory, MostRowsKept, LookupAllowance.MostOfACheck) = (true, 10 * names, 4_000_000);
            for (var i = 0; i < names; i++) Completed(Foreign(outputs, signature));
            await Fill(until: 0.01M * names, passes: 3 * names);
            await Expect(0.01M * names, 0);
            Assert.All(_server.Asked.GroupBy(a => a), g => Assert.Single(g));
        }

        /// <summary>A vault with many withdrawals of the last hour is verified while blocks are filled: what was said of each is not asked again in every one.</summary>
        [Fact]
        public async Task WithoutAHistory_ManyRecentWithdrawalsAreGoneThrough()
        {
            (_server.NoHistory, LookupAllowance.MostOfACheck) = (true, 40 * LookupAllowance.LeastOfARequest);
            for (var i = 0; i < 35; i++) Completed(Withdrawal(1, i % 5));
            await Fill(until: 0.35M, passes: 4);
            Assert.Equal(35, _server.Asked.Count);
        }

        /// <summary>One server that says less than there is, holds no withdrawal back: the others are asked until one says it is deep.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task WithoutAHistory_TheMostConfirmationsAServerSaysCount(int first)
        {
            _server.NoHistory = true;
            Completed(Withdrawal(1, 100));
            using var behind = new BitcoinServer(_server) { NoHistory = true };
            behind.Confirm(Assert.Single(VBTCWithdrawalRequest.GetCompletedWithdrawalRows(_vault, Height)).BTCTxHash!, first);
            behind.Settings.LastLatencyMs = 0;
            Globals.ClientSettings = new List<ClientSettings> { behind.Settings, _server.Settings };
            Assert.Equal(0M, (await Check()).NotCounted);
        }

        /// <summary>
        /// The servers take longer to refuse the history, or to send one that is too long, than a pass that fills a block waits. The next pass does not
        /// ask for it again and gets on without. A while later it is asked for again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WithoutAHistory_ASlowRefusalIsHeardOnce(bool tooLong)
        {
            (_server.NoHistory, _server.HistoryDelayMs, LookupAllowance.MostMsOfAFill) = (true, 700, 600);
            if (tooLong) _server.LongHistory = new string('0', 10_600_000);
            Completed(Withdrawal(3, 100));
            var passes = 0;
            for (decimal? found = null; found == null; passes++)
            {
                Assert.True(passes < 10, "it does not get on");
                _server.Settings.CooldownUntilUtc = DateTime.MinValue; // (a history that is too long puts the server aside for a moment)
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                    found = await NotYetCountedAmountAsync(_vault, Height);
                Assert.Equal((found == null ? null : 0M, 1), (found, _server.Histories));
                if (passes == 0) Assert.Equal((null, 0), (found, _server.Asked.Count));
            }

            DepositBalanceLookup.ClearCache();
            _server.Settings.CooldownUntilUtc = DateTime.MinValue;
            _server.NoHistory = false;                             // a while later it is asked again
            Assert.NotEmpty((await DepositBalanceLookup.GetHistoryAsync(Vault.ToString()))!.Heights);
        }

        /// <summary>
        /// Servers that hang up when they are asked for a vault's history, which some do when it is very long. A look-up ends after three, and the
        /// next goes on with the others. None is asked again for a while: the vault is verified without its history, and no other vault waits.
        /// </summary>
        [Fact]
        public async Task ServersThatHangUpOnAHistory_AreLeftAloneWithIt()
        {
            Completed(Withdrawal(3, 100));
            _server.Balance = 100_000_000;
            var servers = Enumerable.Range(0, 4).Select(_ => new BitcoinServer(_server) { HangsUpOnHistory = true }).ToList();
            try
            {
                Globals.ClientSettings = servers.Select(s => s.Settings).ToList();
                Assert.Equal(OwnerDepositStatus.Unverifiable, (await OwnerNeeds(1M, _vault)).Status);
                Assert.Equal(3, servers.Sum(s => s.Histories));
                foreach (var server in servers) server.Settings.CooldownUntilUtc = DateTime.MinValue;
                Assert.Null(await DepositBalanceLookup.GetHistoryAsync(Vault.ToString()));
                Assert.All(servers, s => Assert.Equal(1, s.Histories));

                foreach (var server in servers) (server.Settings.CooldownUntilUtc, server.Settings.FailCount) = (DateTime.MinValue, 0);
                Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 1M), await OwnerNeeds(1M, _vault));
                Assert.All(servers, s => Assert.Equal(1, s.Histories));
                Assert.Equal(4, ElectrumServerPool.GetCandidates().Count); // none is put aside for it any more
            }
            finally { servers.ForEach(s => s.Dispose()); }
        }

        /// <summary>
        /// One server is asked for a history after the other, and each counts with all it sent, of use or not: none sends one that nobody waits for and
        /// nobody counted. When the allowance ends before a server gave one, that is no answer, and the next look-up goes on with the others.
        /// </summary>
        [Fact]
        public async Task AHistory_IsAskedOfOneServerAfterTheOther()
        {
            LookupAllowance.MostOfACheck = 11_000_000;
            Completed(Withdrawal(1, 3));
            using var refuses = new BitcoinServer(_server) { NoHistory = true };
            using var tooLong = new BitcoinServer(_server) { NoHistory = true, LongHistory = new string('0', 10_600_000) };
            using var last = new BitcoinServer(_server);
            Globals.ClientSettings = new List<ClientSettings> { refuses.Settings, tooLong.Settings, _server.Settings, last.Settings };
            for (var i = 0; i < 4; i++) Globals.ClientSettings[i].LastLatencyMs = i;
            (int, int, int, int) Asked() => (refuses.Histories, tooLong.Histories, _server.Histories, last.Histories);

            var allowance = LookupAllowance.OfACheck(null, null);
            LookupAllowance.MostOfACheck = 10_400_000;             // (for the next)
            Assert.NotNull((await DepositBalanceLookup.GetHistoryAsync(Vault.ToString(), allowance: allowance))!.Heights);
            Assert.Equal((1, 1, 1, 0), Asked());
            Assert.True(allowance.Another);

            DepositBalanceLookup.ClearCache();
            tooLong.Settings.CooldownUntilUtc = DateTime.MinValue;
            for (var i = 0; i < 4; i++) (Globals.ClientSettings[i].LastLatencyMs, Globals.ClientSettings[i].FailCount) = (i, 0);
            allowance = LookupAllowance.OfACheck(null, null);
            Assert.Same(DepositHistory.NoAnswer, await DepositBalanceLookup.GetHistoryAsync(Vault.ToString(), allowance: allowance));
            Assert.Equal((2, 2, 1, 0), Asked());
            Assert.False(allowance.Another);
            Assert.Equal(0M, await NotYetCountedAmountAsync(_vault, Height));
            Assert.Equal((2, 2, 2, 0), Asked());
        }

        /// <summary>One check of the vault in each pass that fills a block, until it has an answer.</summary>
        private async Task Fill(decimal until, int passes)
        {
            for (decimal? found = null; found == null; passes--)
            {
                Assert.True(passes > 0, "it does not get on");
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                    found = (await Check()).NotCounted;
                Assert.True(found is null || found == until, $"{found}");
            }
        }

        // ── How much ────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A withdrawal of coins from very long deposits: one check reads no more than its allowance and the answer that used it up, says it
        /// has no answer, and the next goes on, until the withdrawal is counted. Nothing is read twice.
        /// </summary>
        [Fact]
        public async Task ACheckReadsItsAllowance_AndTheNextGoesOn()
        {
            LookupAllowance.MostOfACheck = 1_000_000;
            Completed(Withdrawal(30, 3, depositBytes: 100_000));  // 200,000 characters each, six million in all
            var checks = new List<(decimal? NotCounted, int Requests, long Bytes)>();
            do checks.Add(await Check()); while (checks[^1].NotCounted == null && checks.Count < 50);

            Assert.Equal(0M, checks[^1].NotCounted);
            Assert.InRange(checks.Count, 6, 9);
            Assert.All(checks, c => Assert.InRange(c.Bytes, 0, 1_000_000 + 205_000));
            Assert.All(_server.Asked.GroupBy(a => a.Txid), g => Assert.Single(g));
        }

        /// <summary>Short answers count by the request: neither many inputs nor many withdrawals make a check longer. Once read they cost none.</summary>
        [Theory]
        [InlineData(1, 60)]
        [InlineData(30, 1)]
        public async Task ManyRequests_AreNoneOfThemFree(int withdrawals, int inputs)
        {
            LookupAllowance.MostOfACheck = 10 * LookupAllowance.LeastOfARequest;
            for (var i = 0; i < withdrawals; i++) Completed(Withdrawal(inputs, 3));
            var checks = new List<(decimal? NotCounted, int Requests, long Bytes)>();
            do checks.Add(await Check()); while (checks[^1].NotCounted == null && checks.Count < 50);

            Assert.Equal(0M, checks[^1].NotCounted);
            Assert.All(checks, c => Assert.InRange(c.Requests, 0, 10));
            Assert.InRange(checks.Count, 7, 8);                    // (one of the ten is the vault's history)
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                await Expect(0M, 0);
        }

        /// <summary>
        /// The checks made while a block is filled share an allowance. One vault takes a quarter of it at most, however many of its owner's
        /// transactions wait, so the withdrawals of the others are still read.
        /// </summary>
        [Fact]
        public async Task APassReadsItsAllowance_AndOneVaultLeavesTheOthersTheirs()
        {
            LookupAllowance.MostOfACheck = 60 * LookupAllowance.LeastOfARequest;
            var addresses = new Dictionary<string, BitcoinAddress>();
            ResolveDepositAddress = v => (addresses.TryGetValue(v, out var own) ? own : Vault).ToString();
            Completed(Withdrawal(200, CacheAfterConfirmations));
            foreach (var other in Enumerable.Range(0, 12).Select(i => "other:" + i))
            {
                addresses[other] = new NBitcoin.Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net);
                Completed(Withdrawal(1, CacheAfterConfirmations, from: addresses[other]), other);
            }

            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
            {
                await Expect(null, 15);
                for (var i = 0; i < 20; i++) await Expect(null, 0);
                foreach (var other in addresses.Keys)
                    Assert.Equal(0M, (await Check(other)).NotCounted);
            }
            Assert.Equal((15 + 2 * 12, 1 + 12), (_server.Asked.Count, _server.Histories));

            // A check that is part of no pass has an allowance of its own.
            Assert.Equal(60 - 1, (await Check()).Requests);
        }

        /// <summary>A block waits for the pass that fills it: however slow the servers are, that pass does not wait for them for long, and it gets on each time.</summary>
        [Fact]
        public async Task APassThatFillsABlock_DoesNotWaitLong()
        {
            (LookupAllowance.MostMsOfAFill, _server.DelayMs) = (400, 60);
            Completed(Withdrawal(9, 3));
            var passes = 0;
            for (decimal? found = null; found == null; passes++)
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                {
                    Assert.True(passes < 20);
                    var check = await Check();
                    Assert.InRange(check.Requests, 1, 3);
                    found = check.NotCounted;
                }
            Assert.InRange(passes, 4, 10);
            Completed(Withdrawal(9, 3));
            await Expect(0M, 10);                                  // an owner who asks waits
        }

        /// <summary>
        /// The histories count too, and with a withdrawal that is in no block the balances. A pass that has used up its allowance asks for none, however many
        /// vaults are left; these have no answer in it, and the next pass gets on to them for as long as it remembers what was asked for before.
        /// </summary>
        [Fact]
        public async Task APassAsksForNoMoreHistories_ThanItsAllowanceIsFor()
        {
            LookupAllowance.MostOfACheck = 8 * LookupAllowance.LeastOfARequest;
            _server.Balance = 100_000_000;
            var vaults = Enumerable.Range(0, 20).Select(i => (Uid: "many:" + i, Address: new NBitcoin.Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net).ToString())).ToList();
            foreach (var vault in vaults) Completed(Foreign(1), vault.Uid);

            for (var pass = 1; vaults.Count > 0; pass++)
            {
                var before = _server.Histories;
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                    foreach (var vault in vaults.ToList())
                    {
                        var check = await VbtcOwnerDeposit.CheckAsync(() => vault.Address, 0.5M, false, false, vault.Uid, Height);
                        if (check == new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.99M)) vaults.Remove(vault);
                        else Assert.Equal(OwnerDepositStatus.Unverifiable, check.Status);
                    }
                Assert.Equal((20 - 4 * pass, 4), (vaults.Count, _server.Histories - before));
            }
        }

        /// <summary>Work started in a pass that goes on after it does not go on with what the pass had left.</summary>
        [Fact]
        public async Task WhatOutlivesAPass_HasItsOwnAllowance()
        {
            LookupAllowance.MostOfACheck = 40 * LookupAllowance.LeastOfARequest;
            Completed(Withdrawal(30, 3));
            var over = new TaskCompletionSource();
            Task<(decimal? NotCounted, int Requests, long Bytes)> later;
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
            {
                await Expect(null, 10);
                later = Task.Run(async () => { await over.Task; return await Check(); });
            }
            over.SetResult();
            Assert.Equal(0M, (await later).NotCounted);
        }

        /// <summary>What is kept of transactions has an end too, and what was let go is read again.</summary>
        [Fact]
        public async Task WhatIsKept_HasAnEnd()
        {
            MostRowsKept = 60;
            for (var i = 0; i < 30; i++) Completed(Withdrawal(3, CacheAfterConfirmations - 1), "vault" + i);
            for (var round = 0; round < 2; round++)
                for (var i = 0; i < 30; i++)
                {
                    Assert.Equal(0M, (await Check("vault" + i)).NotCounted);
                    Assert.InRange(RowsKeptForTests, 1, 60);
                }
            Completed(Withdrawal(80, 1));                          // more rows than all that is kept: it is still read
            await Expect(0M, 81);
            await Expect(0M, 0);
        }

        /// <summary>
        /// A vault with more withdrawals than there is room for transactions is verified all the same: what a deep one comes to is not let go. Nor
        /// is what one that only pays the vault spends, so those make no check longer either.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AVaultWithMoreWithdrawalsThanAreKept_IsVerified(bool onlyPayTheVault)
        {
            (MostRowsKept, LookupAllowance.MostOfACheck) = (60, 10 * LookupAllowance.LeastOfARequest);
            for (var i = 0; i < 30; i++)
                if (!onlyPayTheVault) Completed(Withdrawal(1, CacheAfterConfirmations));
                else
                {
                    var (tx, outputs) = (Net.CreateTransaction(), 1 + i % 2);
                    tx.Inputs.Add(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0));
                    for (var o = 0; o < outputs; o++) tx.Outputs.Add(Money.Satoshis(600), Vault);
                    _server.Add(tx, 100);
                    Completed((tx.GetHash().ToString(), 0.01M));
                }
            await Fill(until: onlyPayTheVault ? 0.3M : 0M, passes: 40);
            Assert.All(_server.Asked.GroupBy(a => a), g => Assert.Single(g));
            await Expect(onlyPayTheVault ? 0.3M : 0M, 0);
        }

        /// <summary>One without any transaction takes room too: what is remembered of addresses has an end whatever their histories are.</summary>
        [Fact]
        public async Task RememberedHistories_HaveAnEnd()
        {
            DepositBalanceLookup.MostHistoryRows = 1_000;
            for (var i = 0; i < 25; i++)
            {
                var address = new NBitcoin.Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net).ToString();
                Assert.Empty((await DepositBalanceLookup.GetHistoryAsync(address))!.Heights);
                Assert.Same(await DepositBalanceLookup.GetHistoryAsync(address), await DepositBalanceLookup.GetHistoryAsync(address));
                Assert.InRange(DepositBalanceLookup.HistoriesForTests, 1, 10);
            }
            Assert.Equal(25, _server.Histories);
        }

        [Fact]
        public async Task ChecksAtTheSameTime_FindTheSame()
        {
            LookupAllowance.MostOfACheck = 8 * LookupAllowance.LeastOfARequest;
            Completed(Withdrawal(25, 3));
            for (var i = 0; ; i++)
            {
                Assert.True(i < 20);
                var found = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => NotYetCountedAmountAsync(_vault, Height))));
                Assert.All(found, f => Assert.True(f is null or 0M));
                if (found.All(f => f == 0M)) break;
            }
        }

        // ── The owner's deposit check, and the servers ──────────────────────────────────────────────────────

        /// <summary>Not verified while there is more to read, and not refused either.</summary>
        [Fact]
        public async Task TheOwnersCheck_WaitsUntilItsWithdrawalsAreRead()
        {
            LookupAllowance.MostOfACheck = 10 * LookupAllowance.LeastOfARequest;
            Completed(Withdrawal(12, 3));
            _server.Balance = 100_000_000;
            Assert.Equal(OwnerDepositStatus.Unverifiable, (await OwnerNeeds(0.5M, _vault)).Status);
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 1M), await OwnerNeeds(0.5M, _vault));
        }

        /// <summary>
        /// A withdrawal is added back once the balance is without it. The balance of a moment before its confirmation, remembered or from a
        /// server that is behind, still has it: together the two would give the owner the coin twice.
        /// </summary>
        [Fact]
        public async Task ABalanceFromBeforeAWithdrawalConfirmed_IsNotTakenWithIt()
        {
            var withdrawal = Withdrawal(10, 0);                    // 0.1 of the vault's 1 BTC
            Completed(withdrawal);
            _server.Balance = 100_000_000;
            var left = new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.9M);
            Assert.Equal(left, await OwnerNeeds(0.5M, _vault));

            using var behind = new BitcoinServer(_server);
            _server.Confirm(withdrawal.Txid, 1);
            _server.Balance = 90_000_000;
            Assert.Equal(left, await OwnerNeeds(0.5M, _vault));    // both are remembered from before
            Assert.NotNull(await DepositBalanceLookup.GetHistoryAsync(Vault.ToString(), bypassCache: true));
            Assert.Equal(left, await OwnerNeeds(0.5M, _vault));    // the history is new, so the balance is asked for again

            DepositBalanceLookup.ClearCache();
            Globals.ClientSettings = new List<ClientSettings> { _server.Settings, behind.Settings };
            _server.NoBalance = true;                              // after its history this server has no more to say
            Assert.Equal(left, await OwnerNeeds(0.5M, _vault));
            Assert.Equal(1, behind.Histories);

            // Without a history from the one that is behind: whether its balance is without the withdrawal is not known, so the 0.1 is
            // not given on it, and nothing is refused on it either.
            (_server.NoBalance, behind.NoHistory) = (false, true);
            DepositBalanceLookup.ClearCache();
            Assert.Equal(left, await OwnerNeeds(0.9M, _vault));
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            (_server.NoHistory, behind.Balance) = (true, 90_000_000);  // from neither
            DepositBalanceLookup.ClearCache();
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.8M), await OwnerNeeds(0.8M, _vault));
            Assert.Equal(NotVerified, await OwnerNeeds(0.85M, _vault));
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.8M), await OwnerNeeds(0.95M, _vault)); // more than there can be
        }

        private static readonly OwnerDepositCheck NotVerified = new(OwnerDepositStatus.Unverifiable, 0M);

        /// <summary>
        /// The owner sends all that is left after a withdrawal that has 3 confirmations, at a moment when no history goes with the balance: no
        /// server gives one, the one that would is put aside or hangs up, or the only one fails once, at the history or after it. The
        /// transaction is not in this block. It stays in the pool, and is in a later one.
        /// </summary>
        [Theory]
        [InlineData("none gives it")]
        [InlineData("put aside")]
        [InlineData("hangs up")]
        [InlineData("history fails once")]
        [InlineData("balance fails once")]
        public async Task WhatMayHaveLeftTheVault_DropsNoTransaction(string trouble)
        {
            await InAPool(async () =>
            {
                _server.Balance = 90_000_000;
                var (_, tx) = Pending(1, 0.9M, address: Vault, withdrawn: Withdrawal(10, 3));
                using var first = new BitcoinServer(_server) { NoHistory = true };
                using var second = new BitcoinServer(_server) { NoHistory = true };
                if (!trouble.EndsWith("once")) Globals.ClientSettings = new List<ClientSettings> { first.Settings, second.Settings, _server.Settings };
                if (trouble == "none gives it") _server.NoHistory = true;
                if (trouble == "put aside") _server.Settings.CooldownUntilUtc = DateTime.UtcNow.AddMinutes(1);
                if (trouble == "hangs up") _server.HangsUpOnHistory = true;
                if (trouble == "history fails once") _server.FailsOnce = "blockchain.scripthash.get_history";
                if (trouble == "balance fails once") _server.FailsOnce = "blockchain.scripthash.get_balance";

                Assert.Empty(await TransactionData.ProcessTxPool());
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash));

                (_server.NoHistory, _server.HangsUpOnHistory, _server.Settings.CooldownUntilUtc) = (false, false, DateTime.MinValue);
                DepositBalanceLookup.ClearCache();                 // a while later
                Assert.Equal(tx.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
            });
        }

        /// <summary>One server, and a withdrawal is mined after its history was given and before its balance is: that is no shortfall.</summary>
        [Fact]
        public async Task AWithdrawalMinedAfterTheHistory_IsNoShortfall()
        {
            var withdrawal = Withdrawal(10, 0);
            Completed(withdrawal);
            Assert.NotNull(await DepositBalanceLookup.GetHistoryAsync(Vault.ToString()));
            _server.Confirm(withdrawal.Txid, 1);
            _server.Balance = 90_000_000;
            Assert.Equal(NotVerified, await OwnerNeeds(0.9M, _vault));
            DepositBalanceLookup.ClearCache();
            var left = new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.9M);
            Assert.Equal(left, await OwnerNeeds(0.9M, _vault));

            // A second server's new history settles it at once, whether there is as much or not.
            using (var second = new BitcoinServer(_server))
            {
                _server.Confirm(withdrawal.Txid, 0);
                Globals.ClientSettings = new List<ClientSettings> { _server.Settings, second.Settings };
                foreach (var need in new[] { 0.9M, 0.95M })
                {
                    DepositBalanceLookup.ClearCache();
                    (_server.Settings.LastLatencyMs, second.Settings.LastLatencyMs) = (0, 1_000); // the first is asked first
                    Assert.Equal(_server.Settings.Label, (await DepositBalanceLookup.GetHistoryAsync(Vault.ToString()))!.Server);
                    Assert.Equal(left, await OwnerNeeds(need, _vault));
                }
                _server.Confirm(withdrawal.Txid, 1);
                Globals.ClientSettings = new List<ClientSettings> { _server.Settings };
            }

            // Without a history nothing says whether the balance is with it, whatever its confirmations are.
            var next = Withdrawal(10, 0);
            Completed(next);
            _server.NoHistory = true;
            DepositBalanceLookup.ClearCache();
            Assert.Equal(NotVerified, await OwnerNeeds(0.85M, _vault));
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.7M), await OwnerNeeds(0.95M, _vault)); // more than there can be
            _server.Confirm(next.Txid, 1);
            _server.Balance = 80_000_000;
            DepositBalanceLookup.ClearCache();
            Assert.Equal(NotVerified, await OwnerNeeds(0.8M, _vault));
        }

        /// <summary>
        /// A Bitcoin block comes while a vault is looked at: a server's history, or what it says of the withdrawal's confirmations, is from before it, and
        /// its balance from after it, without the withdrawal that counts as still in the vault. The owner's transaction over all that is
        /// left stays in the pool, and is in the next block, whether the vault had been looked at before or not.
        /// </summary>
        [Theory]
        [InlineData("one server", false)]
        [InlineData("one server", true)]
        [InlineData("two servers, both at that moment", false)]
        [InlineData("two servers, both at that moment", true)]
        [InlineData("two servers, with a deposit, and the second is behind", false)]
        [InlineData("two servers, with a deposit, and the second is behind", true)]
        [InlineData("two servers without a history", false)]
        public async Task ABlockThatComesDuringTheLook_DropsNoTransaction(string servers, bool watched)
        {
            await InAPool(async () =>
            {
                _server.Balance = 100_000_000;
                var withdrawal = Withdrawal(10, 0);
                var (deposit, behind, none) = (servers.Contains("deposit"), servers.Contains("behind"), servers.Contains("without"));
                var amount = deposit ? 0.95M : 0.9M;
                var (uid, tx) = Pending(1, amount, address: Vault, withdrawn: withdrawal);
                using var second = new BitcoinServer(_server) { NoHistory = none };
                _server.NoHistory = none;
                if (servers != "one server") Globals.ClientSettings = new List<ClientSettings> { _server.Settings, second.Settings };
                if (watched)
                {
                    DepositBalanceLookup.SteadyFor = TimeSpan.Zero;
                    Assert.Equal(NotVerified, await OwnerNeeds(0.95M, uid));
                    DepositBalanceLookup.ClearCache();
                    Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.9M), await OwnerNeeds(0.95M, uid));
                    DepositBalanceLookup.ClearCache();
                }
                (_server.Settings.LastLatencyMs, second.Settings.LastLatencyMs) = (0, 1_000); // the first is asked first
                void Mined(BitcoinServer at)
                {
                    at.Confirm(withdrawal.Txid, 1);
                    at.Balance = deposit ? 95_000_000 : 90_000_000;
                }
                foreach (var one in new[] { _server, second })
                    one.AfterAnswer = method =>
                    {
                        if (none && method == "blockchain.transaction.get" && _server.Asked.Count + second.Asked.Count == 2) { Mined(_server); Mined(second); }
                        if (!none && method == "blockchain.scripthash.get_history" && !(behind && one == second)) Mined(one);
                    };

                Assert.Empty(await TransactionData.ProcessTxPool());
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash));

                (_server.NoHistory, second.NoHistory) = (false, false);
                Mined(second);
                DepositBalanceLookup.ClearCache();                 // a while later
                Assert.Equal(tx.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
            });
        }

        /// <summary>
        /// A server gives the history it gave before a block for some seconds after it, and the balance at once without the withdrawal in it. However often it is
        /// asked in that time, the transaction stays in the pool.
        /// </summary>
        [Fact]
        public async Task AHistoryThatIsBehindItsServersBalance_DropsNoTransaction()
        {
            await InAPool(async () =>
            {
                _server.Balance = 90_000_000;
                var withdrawal = Withdrawal(10, 0);
                var (_, tx) = Pending(1, 0.9M, address: Vault, withdrawn: withdrawal);
                for (var i = 0; i < 3; i++)
                {
                    Assert.Empty(await TransactionData.ProcessTxPool());
                    Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash));
                    DepositBalanceLookup.ClearCache();
                }
                _server.Confirm(withdrawal.Txid, 1);
                Assert.Equal(tx.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
            });
        }

        /// <summary>
        /// With no block in between, too little is too little: once the balance has been the same for a minute the transaction leaves the pool. Nothing more is
        /// asked for that: a history and a balance of each server a look. When even without the withdrawal there would be too little, it
        /// leaves at once.
        /// </summary>
        [Theory]
        [InlineData(1, 0.95, true)]
        [InlineData(2, 0.95, true)]
        [InlineData(1, 1.05, false)]
        [InlineData(2, 1.05, false)]
        public async Task TooLittleWithAWithdrawalThatWaits_IsRefusedAfterAMinute(int servers, decimal amount, bool waits)
        {
            await InAPool(async () =>
            {
                _server.Balance = 100_000_000;
                var withdrawal = Withdrawal(10, 0);
                var (uid, tx) = Pending(1, amount, address: Vault, withdrawn: withdrawal);
                using var second = new BitcoinServer(_server);
                if (servers == 2) Globals.ClientSettings = new List<ClientSettings> { _server.Settings, second.Settings };
                bool InThePool() => TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash) != null;

                Assert.Empty(await TransactionData.ProcessTxPool());
                Assert.Equal((waits, servers, servers), (InThePool(), _server.Histories + second.Histories, _server.Balances + second.Balances));
                DepositBalanceLookup.SteadyFor = TimeSpan.Zero;    // a minute later
                DepositBalanceLookup.ClearCache();
                Assert.Empty(await TransactionData.ProcessTxPool());
                Assert.False(InThePool());
                var looks = waits ? 2 : 1;
                Assert.Equal((looks * servers, looks * servers), (_server.Histories + second.Histories, _server.Balances + second.Balances));

                // From then on it is refused when it is sent, until the balance changes.
                DepositBalanceLookup.ClearCache();
                Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.9M), await OwnerNeeds(amount, uid));
                (_server.Balance, second.Balance) = (100_000_001, 100_000_001);
                DepositBalanceLookup.ClearCache();
                Assert.Equal(waits ? NotVerified : new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.90000001M), await OwnerNeeds(amount, uid));
            });
        }

        [Fact]
        public void SteadyBalances_HaveAnEnd()
        {
            var history = new DepositHistory("server", RunningTime.UtcNow, null, new Dictionary<string, int>());
            for (var i = 0; i < 2_500; i++)
            {
                Assert.False(DepositBalanceLookup.IsSteady("address" + i, new DepositBalanceAnswer(true, 1M, "server", false), history));
                Assert.InRange(DepositBalanceLookup.SteadyForTests, 1, 1_000);
            }
        }

        /// <summary>
        /// What an owner can spend is then so much in any case, and it is said that there may be more: a plan that does not reach for that says so, and
        /// a peer's second transaction is not refused for it. A block takes only what there is in any case.
        /// </summary>
        [Fact]
        public async Task WhatMayHaveLeftTheVault_IsSaidWithTheBalance()
        {
            await InAPool(async () =>
            {
                (_server.Balance, _server.NoHistory) = (90_000_000, true);
                var withdrawn = Withdrawal(10, 3);
                var (uid, tx) = Pending(1, 0.5M, address: Vault, withdrawn: withdrawn);
                var balance = await VBTCService.TryGetAvailableTransparentVbtcBalance(uid, tx.FromAddress);
                Assert.Equal((true, 0.8M, VbtcOwnerDeposit.UnverifiableReason), balance);
                Assert.Contains("could not be verified yet", (await VBTCService.BuildTransferAllocationPlan(tx.FromAddress, 0.35M)).Error);
                Assert.True((await VBTCService.BuildTransferAllocationPlan(tx.FromAddress, 0.3M)).Ok);

                var second = Send(uid, tx.FromAddress, 0.35M, nonce: 1);
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                    Assert.False(await TransactionData.DoubleSpendReplayCheck(second));
                TransactionData.GetPool().InsertSafe(second);
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                    Assert.True(await TransactionData.DoubleSpendReplayCheck(Send(uid, tx.FromAddress, 0.06M, nonce: 2))); // more than there can be
                Assert.Equal(tx.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == second.Hash));
                _server.Confirm(withdrawn.Txid, CacheAfterConfirmations);
                ResetForTests();                                   // a while later
                Assert.Equal(2, (await TransactionData.ProcessTxPool()).Count);
            });
        }

        /// <summary>
        /// Each block that is filled comes by all that waits for a withdrawal that may have left the vault. However many they are, that costs one
        /// question to each of two servers. The second gives no history, so it can say no more of a withdrawal that names nothing, and it
        /// can say of the balance that there is more.
        /// </summary>
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(true, 100_000)]
        public async Task ThoseThatWaitForIt_CostABlockNoMoreThanOneDoes(bool oneGivesAHistory, long more)
        {
            await InAPool(async () =>
            {
                _server.Balance = 90_000_000;
                var named = oneGivesAHistory ? Foreign(1, confirmations: 0) : Withdrawal(1, 3);
                using var second = new BitcoinServer(_server) { NoHistory = true };
                (_server.NoHistory, second.Balance) = (!oneGivesAHistory, _server.Balance + more);
                Globals.ClientSettings = new List<ClientSettings> { _server.Settings, second.Settings };
                var (uid, tx) = Pending(1, 0.895M, address: Vault, withdrawn: named);
                for (var i = 1; i < 25; i++) TransactionData.GetPool().InsertSafe(Send(uid, tx.FromAddress, 0.895M, nonce: i));
                _ = await OwnerNeeds(0.895M, uid);                 // looked at before, as when it was let in
                for (var pass = 0; pass < 4; pass++)
                {
                    var before = (_server.Balances + second.Balances, _server.Histories + second.Histories);
                    Assert.Empty(await TransactionData.ProcessTxPool());
                    Assert.InRange(_server.Balances + second.Balances - before.Item1, 0, 1);
                    Assert.Equal(before.Item2, _server.Histories + second.Histories);
                    Assert.Equal(25, TransactionData.GetPool().Count());
                }
            });
        }

        /// <summary>
        /// Nor is a block held up by many vaults for which something waits: they are asked about until the pass has used up its allowance, and an
        /// owner of whose vault nothing is open is in the block all the same.
        /// </summary>
        [Fact]
        public async Task VaultsForWhichSomethingWaits_HoldNoBlockUp()
        {
            LookupAllowance.MostOfACheck = 8 * LookupAllowance.LeastOfARequest;
            await InAPool(async () =>
            {
                (_server.Balance, _server.NoHistory) = (90_000_000, true);
                for (var i = 0; i < 20; i++) Pending(i, 0.895M, secondsAgo: 60, withdrawn: Withdrawal(1, 3));
                var (_, other) = Pending(20, 0.895M);
                for (var pass = 0; pass < 3; pass++)
                {
                    DepositBalanceLookup.ClearCache();
                    var before = _server.Balances + _server.Histories + _server.Asked.Count;
                    Assert.Equal(other.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
                    Assert.InRange(_server.Balances + _server.Histories + _server.Asked.Count - before, 1, 8 + 1);
                    Assert.Equal(21, TransactionData.GetPool().Count());
                }
            });
        }

        /// <summary>No server gives the history, and the first is behind with a deposit: what the second has counts at once, whatever waits for the withdrawal.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WithoutAHistory_AServerThatIsBehind_KeepsNoOwnerWaiting(bool fillsABlock)
        {
            Completed(Withdrawal(10, 3));
            (_server.Balance, _server.NoHistory) = (85_000_000, true);
            using var second = new BitcoinServer(_server) { NoHistory = true, Balance = 95_000_000 };
            Globals.ClientSettings = new List<ClientSettings> { _server.Settings, second.Settings };
            for (var i = 0; i < 3; i++)
                using (fillsABlock ? ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal) : null)
                {
                    Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.85M), await OwnerNeeds(0.8M, _vault));
                    Assert.Equal(NotVerified, await OwnerNeeds(0.9M, _vault));
                }
        }

        /// <summary>
        /// The server that is asked first does not know a withdrawal the owner made, leaves the deposit it spends out, has made it large with
        /// signatures, or answers with an error when it is asked for the balance or for a transaction it lists. The owner's transaction is
        /// neither refused nor kept waiting for it: a shortfall counts when another server's whole answer agrees.
        /// </summary>
        [Theory]
        [InlineData("balance")]
        [InlineData("transactions")]
        [InlineData("withdrawal")]
        [InlineData("deposit")]
        [InlineData("signatures")]
        public async Task OneServersWord_RefusesNoOwner(string wrong)
        {
            var withdrawal = Withdrawal(1, 3);
            Completed(withdrawal);
            _server.Balance = 50_000_000;
            using var first = new BitcoinServer(_server);
            Globals.ClientSettings = new List<ClientSettings> { first.Settings, _server.Settings };
            if (wrong == "balance") first.NoBalance = true;
            if (wrong == "transactions") first.Body = _ => null;
            if (wrong == "withdrawal") first.Hidden = withdrawal.Txid;
            if (wrong == "deposit") first.Hidden = _server.Get(withdrawal.Txid).Inputs[0].PrevOut.Hash.ToString();
            if (wrong == "signatures") first.Body = tx =>
            {
                var padded = NBitcoin.Transaction.Parse(tx.ToHex(), Net);
                padded.Inputs[0].WitScript = new WitScript(new[] { new byte[MaxWeight] });
                Assert.Equal(tx.GetHash(), padded.GetHash());
                return padded.ToHex();
            };
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.5M), await OwnerNeeds(0.5M, _vault));
            // More than there is: a shortfall both agree on, or one that the first cannot be asked about.
            Assert.Equal(wrong == "balance" ? new OwnerDepositCheck(OwnerDepositStatus.Unverifiable, 0M) : new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.5M),
                await OwnerNeeds(0.51M, _vault));
        }

        /// <summary>
        /// The first server takes longer to say it has not found a transaction than a vault has while a block is filled. The next is asked all
        /// the same, so each pass gets on. No server is put aside for it: who names a transaction can choose one that some do not send.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASlowServerWithoutTheTransaction_DoesNotKeepTheNextFromBeingAsked(bool listsIt)
        {
            Completed(Withdrawal(1, 3));
            using var first = new BitcoinServer(_server) { Body = _ => null, NoHistory = !listsIt, DelayMs = 120 };
            first.Settings.LastLatencyMs = 0;                      // (as the health probe measured it)
            Globals.ClientSettings = new List<ClientSettings> { first.Settings, _server.Settings };
            LookupAllowance.MostMsOfAFill = 400;
            await Fill(until: 0M, passes: 2);
            Assert.InRange(first.Asked.Count, 1, 2);
            Assert.Equal(2, ElectrumServerPool.GetCandidates().Count);
        }

        /// <summary>
        /// The three fastest servers say they do not have a transaction (some do not send a very long one, or give no confirmations). The fourth has it
        /// and is asked in the same check, while the allowance lasts.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ServersWithoutTheTransaction_DoNotKeepTheFourthFromBeingAsked(bool historyGiven)
        {
            var withdrawal = Withdrawal(1, 100);
            Completed(withdrawal);
            var deposit = _server.Get(withdrawal.Txid).Inputs[0].PrevOut.Hash;
            var without = Enumerable.Range(0, 3).Select(_ => historyGiven ? new BitcoinServer(_server) { Body = tx => tx.GetHash() == deposit ? null : tx.ToHex() } : new BitcoinServer { NoHistory = true }).ToList();
            foreach (var one in without) one.Settings.LastLatencyMs = 0;
            (_server.Settings.LastLatencyMs, _server.DelayMs, _server.NoHistory) = (5_000, 50, !historyGiven);
            Globals.ClientSettings = without.Select(s => s.Settings).Append(_server.Settings).ToList();
            try
            {
                // The history (or four refusals), the withdrawal where it is given, and three servers without what is wanted next.
                LookupAllowance.MostOfACheck = (historyGiven ? 5 : 7) * LookupAllowance.LeastOfARequest;
                Assert.Null((await Check()).NotCounted);
                Assert.Empty(_server.Asked);

                LookupAllowance.MostOfACheck = _priorLimits.Item1;
                ResetForTests();
                Assert.Equal(0M, (await Check()).NotCounted);
                Assert.NotEmpty(_server.Asked);
                Assert.Equal(4, ElectrumServerPool.GetCandidates().Count); // none is put aside for it
            }
            finally { without.ForEach(s => s.Dispose()); }
        }

        /// <summary>
        /// The first server gives a history, fails once at the balance and is behind with a deposit; the second gives no history. The first server's
        /// balance is not taken again as the second opinion on itself: the owner has what the second server says.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASecondOpinion_IsNotTheFirstServersOwn(bool fillsABlock)
        {
            Completed(Withdrawal(10, 10));
            _server.Balance = 85_000_000;
            using var second = new BitcoinServer(_server) { NoHistory = true, Balance = 95_000_000 };
            Globals.ClientSettings = new List<ClientSettings> { _server.Settings, second.Settings };
            (_server.Settings.LastLatencyMs, second.Settings.LastLatencyMs) = (0, 5_000);
            _server.FailsOnce = "blockchain.scripthash.get_balance";
            var looks = new List<OwnerDepositCheck>();
            for (var i = 0; i < 2; i++)
                using (fillsABlock ? ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal) : null)
                    looks.Add(await OwnerNeeds(0.9M, _vault));
            Assert.DoesNotContain(looks, l => l.Status == OwnerDepositStatus.Checked && l.DepositBalance < 0.9M);
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.95M), looks[^1]);
        }

        /// <summary>A transaction mined a moment ago is listed twice by some servers, in its block and as waiting. It is in the block.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransactionListedTwice_IsInItsBlock(bool waitingFirst)
        {
            Completed(Withdrawal(1, 1));
            _server.ListsTwice = waitingFirst;
            await Expect(0M, 2);
        }

        /// <summary>
        /// A server that sends something else for a transaction, however much of it, is put aside, and another is asked with the check's
        /// allowance as it was.
        /// </summary>
        [Theory]
        [InlineData(10_600_000, false)]
        [InlineData(10_600_000, true)]
        [InlineData(4_100_000, true)]
        [InlineData(0, true)]
        public async Task AServerThatSendsSomethingElse_IsPutAside(int length, bool fillsABlock)
        {
            Completed(Withdrawal(2, 3));
            var other = _server.Get(Foreign(1).Txid).ToHex();
            using var first = new BitcoinServer(_server) { Body = _ => length == 0 ? other : new string('0', length) };
            Globals.ClientSettings = new List<ClientSettings> { first.Settings, _server.Settings };
            using (fillsABlock ? ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal) : null)
                await Expect(0M, 3);
            Assert.Single(first.Asked);
            Assert.Equal(_server.Settings, Assert.Single(ElectrumServerPool.GetCandidates()));
        }

        /// <summary>
        /// Through the pool a block is filled from: the owners of four vaults, whose withdrawals name large transactions of others, do not keep
        /// a fifth owner's transaction out of the block, and theirs are in it too.
        /// </summary>
        [Fact]
        public async Task WhatOthersWithdrawalsName_KeepsNoOwnerOutOfABlock()
        {
            await InAPool(async () =>
            {
                _server.Balance = 500_000_000;
                for (var i = 0; i < 4; i++) Pending(i, 0.5M, secondsAgo: 60, withdrawn: new[] { Foreign(1, signature: 1_000_000), Foreign(1, signature: 1_000_000) });
                var fifth = new NBitcoin.Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net);
                Pending(4, 0.5M, address: fifth, withdrawn: Withdrawal(1, 3, from: fifth));
                Assert.Equal(5, (await TransactionData.ProcessTxPool()).Count);
                Assert.Equal(2, _server.Asked.Count);              // the fifth owner's withdrawal and the deposit it spends
            });
        }

        /// <summary>On a validator, at a height at which the rules for blocks apply.</summary>
        private static async Task InAPool(Func<Task> test)
        {
            var (priorBlock, priorValidator) = (Globals.LastBlock, Globals.ValidatorAddress);
            try
            {
                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = Height + 200_000, Timestamp = TimeUtil.GetTime() };
                Globals.ValidatorAddress = "xValidator";
                await test();
            }
            finally { (Globals.LastBlock, Globals.ValidatorAddress) = (priorBlock, priorValidator); }
        }

        private readonly Dictionary<string, (VerifiedXCore.EllipticCurve.PrivateKey Key, string Pub)> _keys = new();

        private string Account()
        {
            var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            _keys[address] = (key, pub);
            return address;
        }

        /// <summary>A vault of a new owner's, who has made these withdrawals of it, and a waiting transaction in which they send <paramref name="amount"/> of it.</summary>
        private (string Uid, VerifiedXCore.Models.Transaction Tx) Pending(int number, decimal amount, int secondsAgo = 0, BitcoinAddress? address = null, params (string Txid, decimal Amount)[] withdrawn)
        {
            var (uid, owner) = ($"1092{number:x28}:1786715889", Account());
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = owner, Balance = 100M, Nonce = 0 });
            address ??= new NBitcoin.Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.VaultContractData(uid, owner, address.ToString()), MinterAddress = owner, OwnerAddress = owner,
                SCStateTreiTokenizationTXes = withdrawn.Select(w => new SmartContractStateTreiTokenizationTX { FromAddress = owner, ToAddress = "-", Amount = -w.Amount }).ToList(),
            });
            foreach (var withdrawal in withdrawn) Completed(withdrawal, uid);
            var tx = Send(uid, owner, amount, secondsAgo: secondsAgo);
            TransactionData.GetPool().InsertSafe(tx);
            return (uid, tx);
        }

        private VerifiedXCore.Models.Transaction Send(string uid, string owner, decimal amount, long nonce = 0, int secondsAgo = 0)
        {
            var to = Account();
            var tx = new VerifiedXCore.Models.Transaction
            {
                Timestamp = TimeUtil.GetTime() - secondsAgo, FromAddress = owner, ToAddress = to, Amount = 0M, Nonce = nonce, TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = owner, ToAddress = to, Amount = amount }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _keys[owner].Key, _keys[owner].Pub);
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        /// <summary>A Bitcoin server over TLS on loopback, one request a connection.</summary>
        private sealed class BitcoinServer : IDisposable
        {
            /// <summary>The height of its last block.</summary>
            public int Tip { get; set; } = 1_000;
            /// <summary>The last block of the node it passes the question for confirmations on to, when that is another.</summary>
            public int? NodeTip { get; set; }
            /// <summary>Said in place of that height.</summary>
            public int? Claims { get; set; }
            /// <summary>It has blocks after this one already, and has not said so yet.</summary>
            public int? Said { get; set; }
            /// <summary>Asked for the blocks after another's, it answers with this.</summary>
            public string? Shows { get; set; }
            /// <summary>Its name stands for these machines, and each new connection reaches the next of them.</summary>
            public BitcoinServer[]? Machines { get; set; }
            /// <summary>From this height on its blocks are others than those of the servers without it.</summary>
            public int Fork { get; set; } = int.MaxValue;
            /// <summary>Who asked for its last block is told of a new one on the same connection, just before the next answer.</summary>
            public bool TellsOfNewBlocks { get; set; }
            private static readonly X509Certificate2 Cert = MakeCertificate();
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly ConcurrentDictionary<string, (NBitcoin.Transaction Tx, int Confirmations)> _transactions = new();
            private long _bytesGiven;
            private int _histories, _balances, _places, _connections, _reached;

            public BitcoinServer()
            {
                _listener.Start();
                Settings = new() { Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port, UseSsl = true, CertSha256 = Cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(), TipHeight = Tip };
                _ = Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        TcpClient client;
                        try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                        catch { return; }
                        var reached = Machines == null ? this : Machines[_reached++ % Machines.Length];
                        _ = Task.Run(() => Serve(client, reached));
                    }
                });
            }

            /// <summary>One that has what <paramref name="other"/> has.</summary>
            public BitcoinServer(BitcoinServer other) : this()
            {
                foreach (var (txid, tx) in other._transactions) _transactions[txid] = tx;
                Balance = other.Balance;
            }

            /// <summary>One that is so many <paramref name="blocks"/> behind <paramref name="other"/>, whose <paramref name="balance"/> was this then.</summary>
            public BitcoinServer(BitcoinServer other, int blocks, long balance) : this()
            {
                (Tip, Balance, Settings.TipHeight) = (other.Tip - blocks, balance, other.Tip - blocks);
                foreach (var (txid, tx) in other._transactions) _transactions[txid] = (tx.Tx, Math.Max(0, tx.Confirmations - blocks));
            }

            public ClientSettings Settings { get; }
            /// <summary>The transactions asked for.</summary>
            public ConcurrentQueue<(string Txid, bool Confirmations)> Asked { get; } = new();
            public int Histories => _histories;
            public int Balances => _balances;
            public int Connections => _connections;
            /// <summary>How often it was asked whether a transaction is in a block.</summary>
            public int Places => _places;
            public long BytesGiven => Interlocked.Read(ref _bytesGiven);
            public long Balance { get; set; }
            public bool NoBalance { get; set; }
            public bool NoHistory { get; set; }
            /// <summary>Given in place of the refusal when there is no history.</summary>
            public string? LongHistory { get; set; }
            public int DelayMs { get; set; }
            public int HistoryDelayMs { get; set; }
            /// <summary>Hangs up when it is asked for a history.</summary>
            public bool HangsUpOnHistory { get; set; }
            /// <summary>The next question of this kind is answered with an error.</summary>
            public string? FailsOnce { get; set; }
            /// <summary>Told of each question once its answer is made, before it is sent.</summary>
            public Action<string?>? AfterAnswer { get; set; }
            /// <summary>Left out of the histories.</summary>
            public string? Hidden { get; set; }
            /// <summary>What was just mined is listed as waiting too, before its block (true) or after it.</summary>
            public bool? ListsTwice { get; set; }
            /// <summary>Given for a transaction in place of its body; null: it is not found.</summary>
            public Func<NBitcoin.Transaction, string?>? Body { get; set; }

            public void Add(NBitcoin.Transaction tx, int confirmations) => _transactions[tx.GetHash().ToString()] = (tx, confirmations);
            public NBitcoin.Transaction Get(string txid) => _transactions[txid].Tx;
            public void Confirm(string txid, int confirmations) => _transactions[txid] = (_transactions[txid].Tx, confirmations);

            private JToken? Answer(string? method, JArray p)
            {
                if (method == FailsOnce)
                {
                    FailsOnce = null;
                    return null;
                }
                switch (method)
                {
                    case "blockchain.headers.subscribe":
                        return new JObject { ["height"] = Claims ?? Said ?? Tip, ["hex"] = Header(Said ?? Tip, Fork) };
                    case "blockchain.block.headers":
                        var heights = Enumerable.Range((int)p[0]!, (int)p[1]!).Where(h => h <= Tip).ToList();
                        return new JObject { ["count"] = heights.Count, ["hex"] = Shows ?? string.Concat(heights.Select(h => Header(h, Fork))), ["max"] = 2016 };
                    case "blockchain.transaction.get_merkle":
                        Interlocked.Increment(ref _places);
                        return _transactions.TryGetValue((string)p[0]!, out var mined) && mined.Confirmations > 0 && (NodeTip ?? Tip) - mined.Confirmations + 1 == (int)p[1]!
                            ? new JObject { ["merkle"] = new JArray(), ["block_height"] = p[1], ["pos"] = 1 } : null;
                    case "blockchain.scripthash.get_balance":
                        Interlocked.Increment(ref _balances);
                        return NoBalance ? null : new JObject { ["confirmed"] = Balance, ["unconfirmed"] = 0 };
                    case "blockchain.scripthash.listunspent":
                        return new JArray(_transactions.Where(t => t.Value.Confirmations > 0).SelectMany(t => t.Value.Tx.Outputs.AsIndexedOutputs()
                            .Where(o => o.TxOut.ScriptPubKey.GetDestinationAddress(Net) is { } to && Client.GetScriptHash(to) == (string?)p[0]
                                && !_transactions.Values.Any(s => s.Tx.Inputs.Any(i => i.PrevOut.Hash.ToString() == t.Key && i.PrevOut.N == o.N)))
                            .Select(o => new JObject { ["tx_hash"] = t.Key, ["tx_pos"] = o.N, ["height"] = Tip - t.Value.Confirmations + 1, ["value"] = o.TxOut.Value.Satoshi })));
                    case "blockchain.scripthash.get_history":
                        Interlocked.Increment(ref _histories);
                        bool Its(TxOut coin) => coin.ScriptPubKey.GetDestinationAddress(Net) is { } address && Client.GetScriptHash(address) == (string?)p[0];
                        var listed = _transactions.Where(t => t.Key != Hidden && (t.Value.Tx.Outputs.Any(Its)
                                || t.Value.Tx.Inputs.Any(i => _transactions.TryGetValue(i.PrevOut.Hash.ToString(), out var spent) && Its(spent.Tx.Outputs[(int)i.PrevOut.N]))))
                            .Select(t => new JObject { ["tx_hash"] = t.Key, ["height"] = t.Value.Confirmations < 1 ? 0 : Tip - t.Value.Confirmations + 1 }).ToList();
                        var waiting = listed.Where(t => ListsTwice != null && (int)t["height"]! == Tip).Select(t => new JObject { ["tx_hash"] = t["tx_hash"], ["height"] = 0 }).ToList();
                        return NoHistory ? LongHistory : new JArray(ListsTwice == true ? waiting.Concat(listed) : listed.Concat(waiting));
                    case "blockchain.transaction.get":
                        var (txid, verbose) = ((string)p[0]!, p.Count > 1 && (bool)p[1]!);
                        Asked.Enqueue((txid, verbose));
                        if (!_transactions.TryGetValue(txid, out var tx)) return null;
                        return verbose ? new JObject { ["hex"] = tx.Tx.ToHex(), ["confirmations"] = tx.Confirmations } : Body == null ? tx.Tx.ToHex() : Body(tx.Tx);
                    default:
                        return null;
                }
            }

            private async Task Serve(TcpClient client, BitcoinServer machine)
            {
                try
                {
                    Interlocked.Increment(ref _connections);
                    using (client)
                    using (var ssl = new SslStream(client.GetStream(), false))
                    {
                        await ssl.AuthenticateAsServerAsync(Cert);
                        using var reader = new StreamReader(ssl, Encoding.UTF8, false, 1024, leaveOpen: true);
                        for (var subscribed = false; await reader.ReadLineAsync() is { } line;)
                        {
                            var request = JObject.Parse(line);
                            var reply = new JObject { ["jsonrpc"] = "2.0", ["id"] = request["id"] };
                            if (machine.Answer((string?)request["method"], (JArray)request["params"]!) is { } result) reply["result"] = result;
                            else reply["error"] = new JObject { ["code"] = 2, ["message"] = "not found" };
                            AfterAnswer?.Invoke((string?)request["method"]);
                            if (HangsUpOnHistory && (string?)request["method"] == "blockchain.scripthash.get_history") return;
                            if (DelayMs > 0) await Task.Delay(DelayMs);
                            if (HistoryDelayMs > 0 && (string?)request["method"] == "blockchain.scripthash.get_history") await Task.Delay(HistoryDelayMs);
                            var told = !(subscribed && TellsOfNewBlocks) ? "" : new JObject { ["jsonrpc"] = "2.0", ["method"] = "blockchain.headers.subscribe",
                                ["params"] = new JArray(new JObject { ["height"] = machine.Tip + 1, ["hex"] = Header(machine.Tip + 1) }) }.ToString(Newtonsoft.Json.Formatting.None) + "\n";
                            subscribed |= (string?)request["method"] == "blockchain.headers.subscribe";
                            var bytes = Encoding.UTF8.GetBytes(told + reply.ToString(Newtonsoft.Json.Formatting.None) + "\n");
                            Interlocked.Add(ref _bytesGiven, bytes.Length);
                            await ssl.WriteAsync(bytes);
                            await ssl.FlushAsync();
                        }
                    }
                }
                catch { /* the client had enough */ }
            }

            private static X509Certificate2 MakeCertificate()
            {
                using var rsa = RSA.Create(2048);
                var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                return new X509Certificate2(made.Export(X509ContentType.Pfx));
            }

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
            }
        }
    }
}
