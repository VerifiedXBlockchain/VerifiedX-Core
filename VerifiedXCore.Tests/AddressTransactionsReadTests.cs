using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Anyone can send to an address, as many and as long transactions as they pay for. What a pass of the wallet, or the building of a withdrawal, reads of them has
    /// an end. The wallet's next pass goes on from there, and a withdrawal of less can be built. (The look for a spent coin: Round37_OutpointCreatedOnChainTests.)
    /// Through the wallet's import and its account check, against a server on loopback that counts what it gives.
    /// </summary>
    [Collection("DbContextSequential")]
    public class AddressTransactionsReadTests : IDisposable
    {
        private static readonly Network Net = Network.TestNet;
        private static readonly BitcoinAddress Mine = new Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net);
        private static readonly BitcoinAddress Other = new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Net);

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"atr_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly string? _priorCustomPath = VerifiedXCore.Globals.CustomPath;
        private readonly Network? _priorNetwork = VerifiedXCore.Globals.BTCNetwork;
        private readonly List<ClientSettings>? _priorServers = VerifiedXCore.Globals.ClientSettings;
        private readonly long _priorLimit = LookupAllowance.MostOfAnAddress;
        private readonly (bool Running, DateTime Last, bool Syncing, TimeSpan Interval, object? Exit) _priorCheck = (VerifiedXCore.Globals.BTCAccountCheckRunning,
            VerifiedXCore.Globals.BTCAccountLastCheckedDate, VerifiedXCore.Globals.BTCSyncing, VerifiedXCore.Bitcoin.Bitcoin.AccountCheckInterval, Exit.GetValue(null));
        private readonly BitcoinServer _server = new();
        private static FieldInfo Exit => typeof(VerifiedXCore.Bitcoin.Bitcoin).GetField("exit", BindingFlags.NonPublic | BindingFlags.Static)!;

        public AddressTransactionsReadTests()
        {
            Directory.CreateDirectory(_root);
            VerifiedXCore.Globals.CustomPath = _root;
            VerifiedXCore.Globals.BTCNetwork = Net;
            VerifiedXCore.Globals.ClientSettings = new List<ClientSettings> { _server.Settings };
            DbContext.Initialize();
            BitcoinAccount.GetBitcoin()!.Insert(new BitcoinAccount { Address = Mine.ToString(), Balance = 0M });
        }

        public void Dispose()
        {
            _server.Dispose();
            LookupAllowance.MostOfAnAddress = _priorLimit;
            (VerifiedXCore.Globals.BTCAccountCheckRunning, VerifiedXCore.Globals.BTCAccountLastCheckedDate, VerifiedXCore.Globals.BTCSyncing, VerifiedXCore.Bitcoin.Bitcoin.AccountCheckInterval) =
                (_priorCheck.Running, _priorCheck.Last, _priorCheck.Syncing, _priorCheck.Interval);
            Exit.SetValue(null, _priorCheck.Exit);
            VerifiedXCore.Globals.ClientSettings = _priorServers;
            VerifiedXCore.Globals.BTCNetwork = _priorNetwork;
            try { DbContext.CloseDB(); } catch { }
            VerifiedXCore.Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        /// <summary>A transaction with one coin of <paramref name="value"/> for <paramref name="to"/> and some change, that spends <paramref name="spent"/> or a coin of someone else's.</summary>
        private NBitcoin.Transaction Pays(BitcoinAddress to, long value, int signature = 0, bool onChain = true, bool change = true, params NBitcoin.Transaction[] spent)
        {
            if (spent.Length == 0)
            {
                var before = Net.CreateTransaction();
                before.Inputs.Add(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0));
                before.Outputs.Add(Money.Satoshis(value + 10_000), Other);
                spent = new[] { before };
                _server.Add(before, listed: false);
            }
            var tx = Net.CreateTransaction();
            foreach (var one in spent) tx.Inputs.Add(new OutPoint(one.GetHash(), 0));
            if (signature > 0) tx.Inputs[0].WitScript = new WitScript(new[] { new byte[signature] });
            tx.Outputs.Add(Money.Satoshis(value), to);
            if (change) tx.Outputs.Add(Money.Satoshis(1_000), Other);
            _server.Add(tx, listed: onChain);
            return tx;
        }

        private static List<BitcoinTransaction> Stored() => BitcoinTransaction.GetAllTXs();

        /// <summary>One pass of the account check (which goes on every two minutes until the wallet is left).</summary>
        private static async Task AccountCheckPass()
        {
            var before = VerifiedXCore.Globals.BTCAccountLastCheckedDate;
            VerifiedXCore.Globals.BTCAccountCheckRunning = false;
            VerifiedXCore.Bitcoin.Bitcoin.AccountCheckInterval = TimeSpan.Zero;
            Exit.SetValue(null, false);
            var check = VerifiedXCore.Bitcoin.Bitcoin.AccountCheck();
            Exit.SetValue(null, true);
            await check.WaitAsync(TimeSpan.FromSeconds(60)); // to its end: nothing of it goes on beside or behind a test
            Assert.False(VerifiedXCore.Globals.BTCAccountCheckRunning);
            Assert.NotEqual(before, VerifiedXCore.Globals.BTCAccountLastCheckedDate);
        }

        /// <summary>
        /// Twelve long transactions, some of which the wallet lists under neither address (all goes to the address, with no change). The import reads its
        /// allowance, and each pass of the account check goes on, also when the balance is as it was, until all are stored.
        /// </summary>
        [Fact]
        public async Task ManyLongTransactions_AreReadInParts_AndAllAreStored()
        {
            for (var i = 0; i < 12; i++) Pays(Mine, 1_000 + i, signature: 50_000, change: i % 3 != 0);
            LookupAllowance.MostOfAnAddress = 700_000;
            var stored = new List<int>();
            for (var pass = 0; pass < 3; pass++)
            {
                var given = _server.BytesGiven;
                if (pass == 0) await AddressSyncService.SyncAddress(Mine.ToString());
                else await AccountCheckPass();
                Assert.InRange(_server.BytesGiven - given, 1, 700_000 + 110_000);
                stored.Add(Stored().Count);
            }
            Assert.True(stored[0] is > 0 and < 12 && stored[1] > stored[0], string.Join(", ", stored));
            Assert.Equal(12, stored[2]);
            Assert.Equal(Enumerable.Range(1_000, 12).Select(v => v / 100_000_000M), Stored().Select(t => t.Amount).OrderBy(a => a));
            Assert.All(Stored(), t => Assert.True(t.IsConfirmed && t.TransactionType == BTCTransactionType.Receive && t.Fee > 0M));

            // Done: another pass asks for no transaction.
            var asked = _server.Asked.Count;
            await AccountCheckPass();
            Assert.Equal(asked, _server.Asked.Count);
        }

        /// <summary>
        /// One transaction alone leads to more than a pass reads, by the many it spends. It is stored without its fee, as sent when one of the coins was the
        /// address's, and the next pass goes on behind it. One whose own text no server gives is left out, and holds nothing up either.
        /// </summary>
        [Fact]
        public async Task ATransactionThatSpendsMoreThanAPassReads_HoldsNothingUp()
        {
            var mine = Pays(Mine, 5_000);
            var spent = Enumerable.Range(0, 11).Select(_ => Pays(Other, 700, signature: 50_000, onChain: false)).Append(mine).ToArray();
            var sent = Pays(Other, 6_000, spent: spent);
            var missing = Pays(Mine, 2_000);
            _server.Without.Add(missing.GetHash().ToString());
            var last = Pays(Mine, 3_000);
            LookupAllowance.MostOfAnAddress = 700_000;

            await AddressSyncService.SyncAddress(Mine.ToString());
            Assert.Equal(mine.GetHash().ToString(), Assert.Single(Stored()).Hash);
            for (var pass = 0; pass < 3 && Stored().Count < 3; pass++) await AddressSyncService.SyncAddress(Mine.ToString());
            Assert.Equal(new[] { mine, sent, last }.Select(t => t.GetHash().ToString()).OrderBy(h => h), Stored().Select(t => t.Hash).OrderBy(h => h));
            var large = Stored().Single(t => t.Hash == sent.GetHash().ToString());
            Assert.Equal((BTCTransactionType.Send, 0M), (large.TransactionType, large.Fee));
        }

        /// <summary>
        /// The coins that a withdrawal needs are in more, or longer, transactions than are read for one. It is refused with a text that says so, and one
        /// of less is built, over the coins as they are in their transactions.
        /// </summary>
        [Fact]
        public async Task AWithdrawalOverTooManyLongTransactions_IsRefused_AndASmallerOneIsBuilt()
        {
            var coins = Enumerable.Range(0, 12).Select(i => Pays(Mine, 100_000 + i, signature: 50_000)).ToList();
            Task<(bool Success, NBitcoin.Transaction? UnsignedTx, ulong Fee, List<Coin> SpentCoins, List<VerifiedXCore.Bitcoin.ElectrumX.Results.BlockchainScripthashListunspentResult> UsedUtxos, string ErrorMessage)> Build(decimal amount) =>
                BitcoinTransactionService.BuildUnsignedTaprootTransaction(Mine.ToString(), Other.ToString(), amount, 1);

            var all = await Build(0.012M);
            Assert.True(all.Success, all.ErrorMessage);
            Assert.Equal(12, all.SpentCoins.Count);

            LookupAllowance.MostOfAnAddress = 700_000 / 4;
            var given = _server.BytesGiven;
            var refused = await Build(0.012M);
            Assert.False(refused.Success);
            Assert.Contains("Withdraw a smaller amount", refused.ErrorMessage);
            Assert.Contains(BitcoinTransactionService.TransientUtxoErrorMarker, refused.ErrorMessage); // (a bridge exit then puts no vault aside for it)
            Assert.InRange(_server.BytesGiven - given, 1, 700_000 + 110_000);

            var smaller = await Build(0.004M);
            Assert.True(smaller.Success, smaller.ErrorMessage);
            Assert.All(smaller.SpentCoins, c => Assert.Equal(coins.Single(t => t.GetHash() == c.Outpoint.Hash).Outputs[0].Value, c.Amount));
        }

        /// <summary>
        /// The coins are there, and the server does not give the transaction of one. That is no lack of funds, and not the doing of another withdrawal that
        /// holds a coin: the refusal is one to try again, and a caller puts no vault aside for it. A real lack is named as before.
        /// </summary>
        [Fact]
        public async Task ACoinThatCouldNotBeRead_IsNoLackOfFunds()
        {
            var coins = Enumerable.Range(0, 3).Select(_ => Pays(Mine, 100_000)).ToList();
            var held = new HashSet<string> { $"{coins[2].GetHash()}:0" };
            _server.Without.Add(coins[1].GetHash().ToString());
            var refused = await BitcoinTransactionService.BuildUnsignedTaprootTransaction(Mine.ToString(), Other.ToString(), 0.002M, 1, excludedOutpoints: held);
            Assert.False(refused.Success);
            Assert.Contains("could be read", refused.ErrorMessage);
            Assert.Contains(BitcoinTransactionService.TransientUtxoErrorMarker, refused.ErrorMessage);
            Assert.DoesNotContain(BitcoinTransactionService.PinnedCoinsShortfallMarker, refused.ErrorMessage);

            _server.Without.Clear();
            var built = await BitcoinTransactionService.BuildUnsignedTaprootTransaction(Mine.ToString(), Other.ToString(), 0.002M, 1, excludedOutpoints: held);
            Assert.True(built.Success, built.ErrorMessage);
            Assert.Equal(coins.Take(2).Select(c => c.GetHash().ToString()).OrderBy(h => h), built.SpentCoins.Select(c => c.Outpoint.Hash.ToString()).OrderBy(h => h));

            var lack = await BitcoinTransactionService.BuildUnsignedTaprootTransaction(Mine.ToString(), Other.ToString(), 0.01M, 1);
            Assert.Contains("Insufficient funds", lack.ErrorMessage);
            Assert.DoesNotContain(BitcoinTransactionService.TransientUtxoErrorMarker, lack.ErrorMessage);
        }

        /// <summary>
        /// The server lists twenty coins of a transaction and does not give it. It is asked for once, not once for each coin, so the withdrawal gets to the coins
        /// behind them within what is read for one. A connection lost at one of those is no answer: it is asked for once more. The same when what it gives is no transaction.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATransactionThatIsNotGiven_IsAskedForOnce(bool noTransaction)
        {
            var missing = Pays(Mine, 50_000, onChain: false);
            for (var i = 0; i < 19; i++) missing.Outputs.Add(Money.Satoshis(50_000), Mine);
            _server.Add(missing, listed: true);
            (noTransaction ? _server.Garbled : _server.Without).Add(missing.GetHash().ToString());
            var others = Enumerable.Range(0, 3).Select(_ => Pays(Mine, 40_000)).ToList();
            LookupAllowance.MostOfAnAddress = 700_000 / 4;

            _server.DropsOnce = others[1].GetHash().ToString();
            var asked = _server.Asked.Count;
            var built = await BitcoinTransactionService.BuildUnsignedTaprootTransaction(Mine.ToString(), Other.ToString(), 0.0012M, 1);
            Assert.True(built.Success, built.ErrorMessage);
            Assert.Null(_server.DropsOnce);
            Assert.Equal(others.Select(c => c.GetHash().ToString()).OrderBy(h => h), built.SpentCoins.Select(c => c.Outpoint.Hash.ToString()).OrderBy(h => h));
            Assert.Equal(new[] { missing }.Concat(others).Select(c => c.GetHash().ToString()).OrderBy(h => h), _server.Asked.Skip(asked).OrderBy(h => h));
        }

        /// <summary>The address's own payment that spends more of its coins than a pass reads is stored as sent, without its fee.</summary>
        [Fact]
        public async Task AnOwnPaymentOfVeryManyCoins_IsListed()
        {
            var coins = Enumerable.Range(0, 12).Select(i => Pays(Mine, 1_000 + i, signature: 50_000)).ToArray();
            var sent = Pays(Other, 9_000, spent: coins);
            Pays(Mine, 5_000);
            LookupAllowance.MostOfAnAddress = 700_000;
            for (var pass = 0; pass < 5; pass++) await AddressSyncService.SyncAddress(Mine.ToString());
            Assert.Equal(14, Stored().Count);
            var row = Stored().Single(t => t.Hash == sent.GetHash().ToString());
            Assert.Equal((BTCTransactionType.Send, 0M), (row.TransactionType, row.Fee));
        }

        /// <summary>
        /// The server drops one connection: at a payment, at the transaction before it, at the header of its block, or at the history when a pass goes on. Nothing is
        /// left out for it, nor a fee.
        /// </summary>
        [Theory]
        [InlineData("payment")]
        [InlineData("before")]
        [InlineData("header")]
        [InlineData("history")]
        public async Task OneLostConnection_LeavesNothingOut(string at)
        {
            var paid = Enumerable.Range(0, 12).Select(i => Pays(Mine, 1_000 + i, signature: at == "history" ? 50_000 : 0, change: at != "history")).ToList();
            LookupAllowance.MostOfAnAddress = at == "history" ? 700_000 : _priorLimit;
            if (at == "payment") _server.DropsOnce = paid[0].GetHash().ToString();
            if (at == "header") _server.DropsOnce = "blockchain.block.headers";
            if (at == "before") _server.DropsOnce = paid[0].Inputs[0].PrevOut.Hash.ToString();
            await AddressSyncService.SyncAddress(Mine.ToString());
            if (at == "history")
            {
                Assert.InRange(Stored().Count, 1, 11);
                _server.DropsOnce = "blockchain.scripthash.get_history";
                await AddressSyncService.SyncAddress(Mine.ToString());
                Assert.True(AddressPass.IsUnfinished(Mine.ToString()));
                for (var pass = 0; pass < 2; pass++) await AddressSyncService.SyncAddress(Mine.ToString());
            }
            Assert.Null(_server.DropsOnce);
            Assert.Equal(12, Stored().Count);
            Assert.All(Stored(), t => Assert.True(t.Fee > 0M));
        }

        /// <summary>
        /// The import reads a payment and does not store it: the header of its block does not come at all, or the store refuses the row. It is not done with then: later
        /// passes read it again, whether the import went through the rest or ended before (<paramref name="inParts"/>), and though the balance is as it was.
        /// </summary>
        [Theory]
        [InlineData("header", false)]
        [InlineData("header", true)]
        [InlineData("store", false)]
        [InlineData("store", true)]
        public async Task APaymentThatWasReadAndNotStored_IsReadAgain(string at, bool inParts)
        {
            for (var i = 0; i < 12; i++) Pays(Mine, 1_000 + i, signature: inParts ? 50_000 : 0);
            LookupAllowance.MostOfAnAddress = inParts ? 700_000 : _priorLimit;
            var rows = BitcoinTransaction.GetBitcoinTX()!;
            if (at == "header") _server.HeadersLost = 2;
            else
            {
                rows.Insert(new BitcoinTransaction { Hash = "in the way", FromAddress = "x", ToAddress = "x", ConfirmedHeight = 100, BitcoinUTXOs = new() });
                rows.EnsureIndex("only_one", "$.ConfirmedHeight", unique: true);
            }
            await AddressSyncService.SyncAddress(Mine.ToString());
            Assert.Equal(0, _server.HeadersLost);
            if (at == "store")
            {
                rows.DropIndex("only_one");
                rows.DeleteMany(t => t.Hash == "in the way");
            }
            Assert.InRange(Stored().Count, 1, 11);
            Assert.DoesNotContain(Stored(), t => t.Amount == 0.00001M);
            for (var pass = 0; pass < (inParts ? 3 : 1); pass++) await AccountCheckPass();
            Assert.Equal(12, Stored().Count);
            Assert.False(AddressPass.IsUnfinished(Mine.ToString()));
        }

        /// <summary>What is stored of an address is looked up by a few fields: the text of its transactions, 48 MB here once read, is not made for it.</summary>
        [Fact]
        public void WhatIsStored_IsLookedUpWithoutItsText()
        {
            var text = new string('a', 800_000);
            for (var i = 0; i < 30; i++)
                Assert.True(BitcoinTransaction.SaveBitcoinTX(new BitcoinTransaction { Hash = $"{i}", ToAddress = Mine.ToString(), IsConfirmed = i % 2 == 0, Signature = text, BitcoinUTXOs = new() }));
            long Made(Action look)
            {
                look(); // (the first one fills the database's own store of pages)
                var before = GC.GetAllocatedBytesForCurrentThread();
                look();
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Assert.InRange(Made(() => Assert.Equal(15, BitcoinTransaction.GetStored(Mine.ToString()).Values.Count(s => s.InABlock))), 1, 4_000_000);
            Assert.InRange(Made(() => Assert.True(BitcoinTransaction.SaveBitcoinTX(new BitcoinTransaction { Hash = "7", ToAddress = Mine.ToString() }))), 1, 4_000_000);
            Assert.Equal(30, BitcoinTransaction.GetBitcoinTX()!.Count());
        }

        /// <summary>
        /// The account check reads the record of a vault only when it comes to it: a deposit address written while the one before waits for its answer
        /// is the one asked for.
        /// </summary>
        [Fact]
        public async Task TheAccountCheck_ReadsAVaultsRecord_OnceTheOneBeforeWasAnswered()
        {
            BitcoinAccount.GetBitcoin()!.DeleteAll();
            var addresses = Enumerable.Range(0, 3).Select(_ => new Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Net)).ToArray();
            static string HashOf(BitcoinAddress address) => Convert.ToHexString(SHA256.HashData(address.ScriptPubKey.ToBytes()).Reverse().ToArray()).ToLowerInvariant();
            for (var i = 0; i < 2; i++)
                TokenizedBitcoin.GetDb()!.Insert(new TokenizedBitcoin { SmartContractUID = "atr:" + i, RBXAddress = "xOwner", DepositAddress = addresses[i].ToString(), TokenName = "vBTC", TokenDescription = "d" });
            var asked = new ConcurrentQueue<string>();
            _server.BalanceAsked = of =>
            {
                if (asked.IsEmpty)
                {
                    var second = TokenizedBitcoin.GetDb()!.FindById(2L);
                    second.DepositAddress = addresses[2].ToString();
                    TokenizedBitcoin.GetDb()!.Update(second);
                }
                asked.Enqueue(of);
            };

            await AccountCheckPass();

            Assert.Equal(new[] { HashOf(addresses[0]), HashOf(addresses[2]) }, asked.Distinct());
        }

        /// <summary>
        /// The account check over an address of the wallet and over the deposit address of a vault. Payments with an output that pays no address end no pass; one that
        /// waited is marked once it is in a block, and keeps its text; and the check goes on where it ended though the balance is as it was.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheAccountCheck_GoesThroughAllThatWasSent(bool vault)
        {
            if (vault)
            {
                BitcoinAccount.GetBitcoin()!.DeleteAll();
                TokenizedBitcoin.GetDb()!.Insert(new TokenizedBitcoin { SmartContractUID = "atr:1", RBXAddress = "xOwner", DepositAddress = Mine.ToString(), TokenName = "vBTC", TokenDescription = "" });
            }
            var nobody = new TxOut(Money.Zero, TxNullDataTemplate.Instance.GenerateScriptPubKey(new byte[] { 1, 2, 3 }));
            NBitcoin.Transaction WithData(long value)
            {
                var tx = Pays(Mine, value, onChain: false);
                tx.Outputs.Add(nobody);
                _server.Add(tx, listed: true);
                return tx;
            }
            Pays(Mine, 500);
            await AddressSyncService.SyncAddress(Mine.ToString());
            Assert.Single(Stored());

            var waiting = WithData(600);
            _server.Waiting.Add(waiting.GetHash().ToString());
            WithData(700);
            for (var i = 0; i < 6; i++) Pays(Mine, 1_000 + i, signature: 50_000);
            LookupAllowance.MostOfAnAddress = 700_000;
            await AccountCheckPass();
            Assert.InRange(Stored().Count, 4, 8);
            Assert.False(Stored().Single(t => t.Hash == waiting.GetHash().ToString()).IsConfirmed);
            _server.Waiting.Clear();
            await AccountCheckPass();
            Assert.Equal(9, Stored().Count);
            var row = Stored().Single(t => t.Hash == waiting.GetHash().ToString());
            Assert.True(row.IsConfirmed && row.ConfirmedHeight > 0 && row.Signature == waiting.ToHex() && row.Amount == 0.000006M);
        }

        /// <summary>
        /// Whatever a payment pays (the address alone, no address at all, someone else with nothing back, a bare public key), it is stored once, under the address,
        /// with its amount. More passes store nothing more, a waiting one is marked, and one that was stored under neither address is replaced.
        /// </summary>
        [Fact]
        public async Task EachPayment_IsStoredOnce_WhateverItPays()
        {
            NBitcoin.Transaction Made(NBitcoin.Transaction? spent, params (long Value, Script To)[] outputs)
            {
                var tx = Net.CreateTransaction();
                spent ??= Pays(Other, 200_000, onChain: false);
                tx.Inputs.Add(new OutPoint(spent.GetHash(), 0));
                foreach (var (value, to) in outputs) tx.Outputs.Add(Money.Satoshis(value), to);
                _server.Add(tx, listed: true);
                return tx;
            }
            var data = TxNullDataTemplate.Instance.GenerateScriptPubKey(new byte[] { 1, 2, 3 });
            var (coinA, coinB) = (Pays(Mine, 100_000), Pays(Mine, 90_000));
            await AddressSyncService.SyncAddress(Mine.ToString());
            Assert.Equal(2, Stored().Count);

            var amounts = new Dictionary<string, decimal> { [coinA.GetHash().ToString()] = 0.001M, [coinB.GetHash().ToString()] = 0.0009M };
            string Expect(NBitcoin.Transaction tx, decimal amount) { amounts[tx.GetHash().ToString()] = amount; return tx.GetHash().ToString(); }
            var alone = Expect(Made(null, (30_000, Mine.ScriptPubKey)), 0.0003M);
            var withData = Expect(Made(null, (31_000, Mine.ScriptPubKey), (0, data)), 0.00031M);
            var waiting = Expect(Made(null, (32_000, Mine.ScriptPubKey)), 0.00032M);
            var nothingBack = Expect(Made(coinA, (80_000, Other.ScriptPubKey), (0, data)), 0.0008M);
            var toAKey = Expect(Made(coinB, (50_000, new Key().PubKey.ScriptPubKey), (30_000, Mine.ScriptPubKey)), 0.0005M);
            for (var i = 0; i < 3; i++) BitcoinTransaction.GetBitcoinTX()!.Insert(new BitcoinTransaction { Hash = alone, FromAddress = "", ToAddress = "", Amount = 0.0003M, BitcoinUTXOs = new() });
            _server.Waiting.Add(waiting);
            _server.Unconfirmed = 32_000;

            for (var pass = 0; pass < 3; pass++)
            {
                await AccountCheckPass();
                Assert.Equal(amounts.OrderBy(a => a.Key), Stored().Select(t => KeyValuePair.Create(t.Hash, t.Amount)).OrderBy(a => a.Key));
                Assert.All(Stored(), t => Assert.Contains(Mine.ToString(), new[] { t.FromAddress, t.ToAddress }));
                Assert.Equal(new[] { nothingBack, toAKey }.OrderBy(h => h), Stored().Where(t => t.TransactionType == BTCTransactionType.Send && t.FromAddress == Mine.ToString()).Select(t => t.Hash).OrderBy(h => h));
                Assert.Equal(pass < 1 ? new[] { waiting } : Array.Empty<string>(), Stored().Where(t => !t.IsConfirmed).Select(t => t.Hash));
                _server.Waiting.Clear();
            }
        }

        /// <summary>
        /// Someone pays an address many small coins in one long transaction. It is read once for all of them; and when all free coins together are not enough,
        /// because another withdrawal holds one, nothing is read and the reason is that, which the coordinator goes by.
        /// </summary>
        [Fact]
        public async Task ManyCoinsOfOneLongTransaction_AreReadOnce()
        {
            var large = Pays(Mine, 1_000_000);
            var small = Pays(Mine, 330, signature: 50_000, onChain: false);
            for (var i = 0; i < 40; i++) small.Outputs.Add(Money.Satoshis(330), Mine);
            _server.Add(small, listed: true);
            LookupAllowance.MostOfAnAddress = 700_000 / 4;

            var asked = _server.Asked.Count;
            var all = await BitcoinTransactionService.BuildUnsignedTaprootTransaction(Mine.ToString(), Other.ToString(), (1_000_000 + 41 * 330) / 100_000_000M, 1);
            Assert.True(all.Success, all.ErrorMessage);
            Assert.Equal((42, 2), (all.SpentCoins.Count, _server.Asked.Count - asked));

            asked = _server.Asked.Count;
            var refused = await BitcoinTransactionService.BuildUnsignedTaprootTransaction(Mine.ToString(), Other.ToString(), 0.005M, 1, excludedOutpoints: new HashSet<string> { $"{large.GetHash()}:0" });
            Assert.False(refused.Success);
            Assert.Contains(BitcoinTransactionService.PinnedCoinsShortfallMarker, refused.ErrorMessage);
            Assert.Contains(BitcoinTransactionService.TransientUtxoErrorMarker, refused.ErrorMessage);
            Assert.Equal(asked, _server.Asked.Count);
        }

        /// <summary>A Bitcoin server over TLS on loopback, one request a connection. Each transaction is in a block of its own.</summary>
        private sealed class BitcoinServer : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            private readonly X509Certificate2 _cert = MakeCertificate();
            private readonly ConcurrentDictionary<string, NBitcoin.Transaction> _transactions = new();
            private readonly List<string> _listed = new();
            private long _bytesGiven;

            public BitcoinServer()
            {
                _listener.Start();
                Settings = new() { Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port, UseSsl = true, CertSha256 = _cert.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant() };
                _ = Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        TcpClient client;
                        try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                        catch { return; }
                        _ = Task.Run(() => Serve(client));
                    }
                });
            }

            public ClientSettings Settings { get; }
            public ConcurrentQueue<string> Asked { get; } = new();
            public HashSet<string> Without { get; } = new();
            /// <summary>Given as something that is no transaction.</summary>
            public HashSet<string> Garbled { get; } = new();
            /// <summary>In no block yet.</summary>
            public HashSet<string> Waiting { get; } = new();
            /// <summary>What the address has in no block yet. Above 0 every pass of the account check goes through the history.</summary>
            public long Unconfirmed { get; set; }
            /// <summary>The next question with this method, or for this transaction, gets no answer.</summary>
            public string? DropsOnce { get; set; }
            /// <summary>Told of whose balance is asked, before the answer.</summary>
            public Action<string>? BalanceAsked { get; set; }
            /// <summary>So many of the next questions for a header get no answer.</summary>
            public int HeadersLost { get; set; }
            public long BytesGiven => Interlocked.Read(ref _bytesGiven);

            public void Add(NBitcoin.Transaction tx, bool listed)
            {
                _transactions[tx.GetHash().ToString()] = tx;
                if (listed) _listed.Add(tx.GetHash().ToString());
            }

            private JToken? Answer(string? method, JArray p)
            {
                bool Its(TxOut coin) => coin.ScriptPubKey == Mine.ScriptPubKey;
                bool Spent(string txid) => _transactions.Values.Any(t => t.Inputs.Any(i => i.PrevOut.Hash.ToString() == txid));
                switch (method)
                {
                    case "server.version": return new JArray("Loopback", "1.4");
                    case "blockchain.scripthash.get_balance":
                        BalanceAsked?.Invoke((string)p[0]!);
                        return new JObject { ["confirmed"] = _listed.Where(t => Its(_transactions[t].Outputs[0]) && !Spent(t)).Sum(t => _transactions[t].Outputs[0].Value.Satoshi), ["unconfirmed"] = Unconfirmed };
                    case "blockchain.scripthash.listunspent":
                        return new JArray(_listed.Where(t => !Spent(t)).SelectMany(t => _transactions[t].Outputs.AsIndexedOutputs().Where(o => Its(o.TxOut))
                            .Select(o => new JObject { ["tx_hash"] = t, ["tx_pos"] = o.N, ["height"] = 100 + _listed.IndexOf(t), ["value"] = o.TxOut.Value.Satoshi })));
                    case "blockchain.scripthash.get_history":
                        return new JArray(_listed.Select((t, i) => new JObject { ["tx_hash"] = t, ["height"] = Waiting.Contains(t) ? 0 : 100 + i }));
                    case "blockchain.block.headers":
                        return new JObject { ["hex"] = Convert.ToHexString(Net.GetGenesis().Header.ToBytes()).ToLowerInvariant(), ["count"] = 1, ["max"] = 2016 };
                    case "blockchain.transaction.get":
                        var txid = (string)p[0]!;
                        Asked.Enqueue(txid);
                        if (Garbled.Contains(txid)) return "00ff";
                        return _transactions.TryGetValue(txid, out var tx) && !Without.Contains(txid) ? tx.ToHex() : null;
                    default: return null;
                }
            }

            private async Task Serve(TcpClient client)
            {
                try
                {
                    using (client)
                    using (var ssl = new SslStream(client.GetStream(), false))
                    {
                        await ssl.AuthenticateAsServerAsync(_cert);
                        using var reader = new StreamReader(ssl, Encoding.UTF8, false, 1024, leaveOpen: true);
                        if (await reader.ReadLineAsync() is not { } line) return;
                        var request = JObject.Parse(line);
                        if (DropsOnce != null && line.Contains(DropsOnce)) { DropsOnce = null; return; }
                        if (HeadersLost > 0 && line.Contains("blockchain.block.headers")) { HeadersLost--; return; }
                        var reply = new JObject { ["jsonrpc"] = "2.0", ["id"] = request["id"] };
                        if (Answer((string?)request["method"], request["params"] as JArray ?? new JArray()) is { } result) reply["result"] = result;
                        else reply["error"] = new JObject { ["code"] = 2, ["message"] = "not found" };
                        var bytes = Encoding.UTF8.GetBytes(reply.ToString(Newtonsoft.Json.Formatting.None) + "\n");
                        Interlocked.Add(ref _bytesGiven, bytes.Length);
                        await ssl.WriteAsync(bytes);
                        await ssl.FlushAsync();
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
                _cert.Dispose();
            }
        }
    }
}
