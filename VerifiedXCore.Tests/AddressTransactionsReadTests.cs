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
        private readonly BitcoinServer _server = new();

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
            var exit = typeof(VerifiedXCore.Bitcoin.Bitcoin).GetField("exit", BindingFlags.NonPublic | BindingFlags.Static)!;
            var before = VerifiedXCore.Globals.BTCAccountLastCheckedDate;
            VerifiedXCore.Globals.BTCAccountCheckRunning = false;
            exit.SetValue(null, false);
            _ = VerifiedXCore.Bitcoin.Bitcoin.AccountCheck();
            exit.SetValue(null, true);
            for (var i = 0; i < 600 && VerifiedXCore.Globals.BTCAccountLastCheckedDate == before; i++) await Task.Delay(50);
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
            Assert.InRange(_server.BytesGiven - given, 1, 700_000 + 110_000);

            var smaller = await Build(0.004M);
            Assert.True(smaller.Success, smaller.ErrorMessage);
            Assert.All(smaller.SpentCoins, c => Assert.Equal(coins.Single(t => t.GetHash() == c.Outpoint.Hash).Outputs[0].Value, c.Amount));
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
                        return new JObject { ["confirmed"] = _listed.Where(t => Its(_transactions[t].Outputs[0]) && !Spent(t)).Sum(t => _transactions[t].Outputs[0].Value.Satoshi), ["unconfirmed"] = 0 };
                    case "blockchain.scripthash.listunspent":
                        return new JArray(_listed.Where(t => Its(_transactions[t].Outputs[0]) && !Spent(t))
                            .Select(t => new JObject { ["tx_hash"] = t, ["tx_pos"] = 0, ["height"] = 100 + _listed.IndexOf(t), ["value"] = _transactions[t].Outputs[0].Value.Satoshi }));
                    case "blockchain.scripthash.get_history":
                        return new JArray(_listed.Select((t, i) => new JObject { ["tx_hash"] = t, ["height"] = 100 + i }));
                    case "blockchain.block.headers":
                        return new JObject { ["hex"] = Convert.ToHexString(Net.GetGenesis().Header.ToBytes()).ToLowerInvariant(), ["count"] = 1, ["max"] = 2016 };
                    case "blockchain.transaction.get":
                        var txid = (string)p[0]!;
                        Asked.Enqueue(txid);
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
