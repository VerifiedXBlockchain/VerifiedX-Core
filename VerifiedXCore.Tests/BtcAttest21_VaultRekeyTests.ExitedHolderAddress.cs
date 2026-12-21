using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key's holder that has stopped validating stays findable and able to sign. It says where it is now itself, under
    /// its holder key, to the active validators, which keep its newest word and hand it on to a node that asks; leaders
    /// ask it for its share there. And with an encrypted wallet its node keeps the wallet password while it holds a
    /// share to sign with, as a validator's does, so the share still opens.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private const string MovedTo = "52.10.20.30";

        /// <summary>Requests to any validator's signing server arrive at this one, from the address given.</summary>
        private sealed class ArrivingFrom : HttpMessageHandler
        {
            private readonly TestServer _server;
            private readonly string _from;
            public int Asked;
            public ArrivingFrom(TestServer server, string from) { _server = server; _from = from; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Interlocked.Increment(ref Asked);
                var context = await _server.SendAsync(c =>
                {
                    c.Request.Method = request.Method.Method;
                    c.Request.Path = request.RequestUri!.AbsolutePath;
                    c.Request.QueryString = new QueryString(request.RequestUri.Query);
                    c.Connection.RemoteIpAddress = IPAddress.Parse(_from);
                }, cancel);
                using var reader = new System.IO.StreamReader(context.Response.Body);
                return new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode) { Content = new StringContent(await reader.ReadToEndAsync()) };
            }
        }

        /// <summary>A validator that answers every request with one text.</summary>
        private sealed class Answering : HttpMessageHandler
        {
            public string Answer = "";
            public int Asked;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Interlocked.Increment(ref Asked);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer) });
            }
        }

        /// <summary>
        /// A validator that answers with a body of <c>length</c> bytes, sent as it is read; counts the most read of one answer
        /// to a holder's word (POST /frost/holder/address), and how many such words it was sent.
        /// </summary>
        private sealed class AnsweringAtLength : HttpMessageHandler
        {
            private readonly int _length;
            public int Asked;
            public long MostRead;
            public AnsweringAtLength(int length) => _length = length;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var word = request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/frost/holder/address";
                if (word) Interlocked.Increment(ref Asked);
                var body = new CountedBody(_length, word ? this : null);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
            }

            private sealed class CountedBody : System.IO.Stream
            {
                private readonly int _length;
                private readonly AnsweringAtLength? _owner;
                private long _read;
                public CountedBody(int length, AnsweringAtLength? owner) { _length = length; _owner = owner; }
                public override int Read(byte[] buffer, int offset, int count)
                {
                    var n = (int)Math.Min(count, _length - _read);
                    if (n <= 0) return 0;
                    for (var i = 0; i < n; i++) buffer[offset + i] = (byte)' ';
                    if (_read == 0 && n > 0) buffer[offset] = (byte)'{';
                    _read += n;
                    if (_owner != null) lock (_owner) _owner.MostRead = Math.Max(_owner.MostRead, _read);
                    return n;
                }
                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => _read; set => throw new NotSupportedException(); }
                public override void Flush() { }
                public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            }
        }

        /// <summary>The address the <paramref name="i"/>th bad signature into a network's count is sent from: one address uses only a few of it.</summary>
        private static string Spread(string ip, int i)
        {
            var bytes = IPAddress.Parse(ip).GetAddressBytes();
            bytes[^1] = (byte)(bytes[^1] + i / FrostSignatureChecks.FailuresPerAddressAMinute);
            return new IPAddress(bytes).ToString();
        }

        private static string Word(V holder, string ip, long at, V? signedBy = null) =>
            SignatureService.CreateSignature(FrostHolderEndpoints.Message(holder.Address, ip, at), (signedBy ?? holder).Key, (signedBy ?? holder).Pub);

        private static string AnnounceQuery(V holder, string ip, long at, V? signedBy = null) =>
            $"?address={Uri.EscapeDataString(holder.Address)}&ip={Uri.EscapeDataString(ip)}&timestamp={at}&signature={Uri.EscapeDataString(Word(holder, ip, at, signedBy))}";

        private static async Task<(HttpStatusCode Code, JObject Body)> Announce(TestServer server, string query, string from)
        {
            var context = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = "/frost/holder/address";
                c.Request.QueryString = new QueryString(query);
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
            });
            using var reader = new System.IO.StreamReader(context.Response.Body);
            return ((HttpStatusCode)context.Response.StatusCode, JObject.Parse(await reader.ReadToEndAsync()));
        }

        private static string? KeptFor(V holder) =>
            FrostHolderEndpoints.OfInactive(new[] { holder.Address }, new List<VBTCValidator>()).SingleOrDefault()?.IPAddress;

        /// <summary>Files a share of <paramref name="vault"/> under <paramref name="holder"/>, as its own node holds it.</summary>
        private static void FileShareOf(string vault, V holder) =>
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = vault, ValidatorAddress = holder.Address, KeyPackage = $"kp|{vault}|{holder.Address}", PubkeyPackage = "pkp|" + vault,
                CreatedTimestamp = TimeUtil.GetTime(),
            }));

        /// <summary>One pass of the holder's node, which holds its share: the share is filed for the pass only, so the rest of the test runs as the leader's node.</summary>
        private static async Task KeepFoundWithShare(string vault, V holder, string me)
        {
            FileShareOf(vault, holder);
            try { await FrostHolderEndpoints.KeepFoundAsync(me); }
            finally { FrostValidatorKeyStore.DeleteKeyPackages(vault); }
        }

        [Fact]
        public async Task AHolderThatLeftAndMoved_SaysWhereItIsNow_AndIsAskedForItsShareThere()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var request = await Mine(Request(vault.Uid, 0.001M));
            var pin = Assert.Single(Row(request, vault.Uid).Pins);
            var gone = Signers[3];
            var addresses = Signers.Select(s => s.Address).ToList();
            var me = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).First(a => a != gone.Address);
            var askedAt = new List<Dictionary<string, string>>();
            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced, BtcWithdrawalSigner.Reachable, BtcWithdrawalSigner.SignedCopyOnBitcoin, BtcWithdrawalSigner.SignAndBroadcast);
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                askedAt.Add(signers.ToDictionary(v => v.ValidatorAddress, v => v.IPAddress));
                return Task.FromResult((false, "", "", "not signed", (FrostCeremonyOutcome?)null));
            };
            FrostHolderIdentity.ForgetForTests(onDisk: true);
            FrostHolderEndpoints.ForgetFoundForTests();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            try
            {
                async Task Tick() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(me, Math.Max(Tip, pin.PinnedAtVfxHeight + 10 * BtcWithdrawalSigner.TurnBlocks)); }
                await Tick();   // every holder is active, and noted where it registered

                // One exits. This node's list of validators still has where it validated.
                await ToNextEpoch(Signers.Take(3), leaving: new[] { gone });
                VBTCValidatorRegistry.InvalidateCache();
                Globals.NetworkValidators[gone.Address] = new NetworkValidator { Address = gone.Address, IPAddress = "10.0.0.1" };
                await Tick();
                Assert.Equal("10.0.0.1", askedAt[^1][gone.Address]);

                // Its node, at another address now and no longer validating, says where it is to the active validators:
                // it learns the address its requests come from, signs it as the holder, and they keep it.
                AccountData.GetAccounts().InsertSafe(new Account { Address = gone.Address, PublicKey = gone.Pub, PrivateKey = gone.Key.secret.ToString("x") });
                Globals.ValidatorAddress = "";
                Assert.Equal(gone.Address, FrostHolderIdentity.Current);
                FrostPeerHttp.ShortHandlerForTests = new ArrivingFrom(server, MovedTo);
                await KeepFoundWithShare(vault.Uid, gone, FrostHolderIdentity.Current);

                // The leader asks it for its share at the address it said, not where it validated.
                Globals.ValidatorAddress = me;
                await Tick();
                Assert.Equal(MovedTo, askedAt[^1][gone.Address]);
                Assert.Equal("10.0.0.1", askedAt[^1][me]);

                // What a validator keeps is the holder's own signed word, which it hands to any node that asks.
                var held = JObject.Parse(await (await server.CreateClient().GetAsync("/frost/holder/address/" + gone.Address)).Content.ReadAsStringAsync());
                Assert.Equal(MovedTo, held["IPAddress"]!.ToString());
                Assert.True(SignatureService.VerifySignature(gone.Address, FrostHolderEndpoints.Message(gone.Address, MovedTo, (long)held["Timestamp"]!), held["Signature"]!.ToString()));

                // A validator that lost what it knew, or started after the holder left, has it at the holder's next word.
                DbContext.DB_vBTC.DropCollection(FrostHolderEndpoints.Collection);
                Globals.NetworkValidators.TryRemove(gone.Address, out _);
                Assert.Null(KeptFor(gone));
                Globals.ValidatorAddress = "";
                FrostHolderEndpoints.ForgetFoundForTests();
                await KeepFoundWithShare(vault.Uid, gone, FrostHolderIdentity.Current);
                Assert.Equal(MovedTo, KeptFor(gone));

                // A validator says nothing of itself this way: it is found through the registry.
                DbContext.DB_vBTC.DropCollection(FrostHolderEndpoints.Collection);
                Globals.ValidatorAddress = gone.Address;
                FrostHolderEndpoints.ForgetFoundForTests();
                await KeepFoundWithShare(vault.Uid, gone, gone.Address);
                Assert.Null(KeptFor(gone));
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, BtcWithdrawalSigner.Reachable, BtcWithdrawalSigner.SignedCopyOnBitcoin, BtcWithdrawalSigner.SignAndBroadcast) = prior;
                BtcWithdrawalSigner.CeremonyForTests = null;
                BtcWithdrawalSigner.ForgetAttempts();
                BtcWithdrawalSigner.ForgetWithheld();
                FrostPeerHttp.ShortHandlerForTests = null;
                Globals.NetworkValidators.TryRemove(gone.Address, out _);
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }

        [Fact]
        public async Task AWalletWithTheHoldersAddress_ButNotItsShare_DoesNotSayWhereTheHolderIs()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var gone = Signers[3];
            const string otherMachine = "52.66.66.66";
            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced);
            Globals.IsChainSynced = true;
            await ToNextEpoch(Signers.Take(3), leaving: new[] { gone });
            VBTCValidatorRegistry.InvalidateCache();
            Globals.NetworkValidators.TryRemove(gone.Address, out _);
            FrostHolderIdentity.ForgetForTests(onDisk: true);
            FrostHolderEndpoints.ForgetFoundForTests();
            DbContext.DB_vBTC.DropCollection(FrostHolderEndpoints.Collection);
            BtcReportSignatureBudget.Clear();   // earlier tests' words from the same address do not use up this one's minute
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            try
            {
                // A node that is not validating runs a wallet with the exited holder's address, and holds no share under it.
                AccountData.GetAccounts().InsertSafe(new Account { Address = gone.Address, PublicKey = gone.Pub, PrivateKey = gone.Key.secret.ToString("x") });
                Globals.ValidatorAddress = "";
                Assert.Equal(gone.Address, FrostHolderIdentity.Current);
                Assert.DoesNotContain(FrostValidatorKeyStore.Filings(), f => f.ValidatorAddress == gone.Address);

                // It says nothing to the validators, and nothing is kept for the holder.
                var fromOther = new ArrivingFrom(server, otherMachine);
                FrostPeerHttp.ShortHandlerForTests = fromOther;
                await FrostHolderEndpoints.KeepFoundAsync(FrostHolderIdentity.Current);
                Assert.Equal(0, fromOther.Asked);
                Assert.Null(KeptFor(gone));

                // The holder's own node, which holds the share, is kept where it is.
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostPeerHttp.ShortHandlerForTests = new ArrivingFrom(server, MovedTo);
                await KeepFoundWithShare(vault.Uid, gone, FrostHolderIdentity.Current);
                Assert.Equal(MovedTo, KeptFor(gone));

                // The wallet without the share, asked again later, does not move it.
                FrostHolderEndpoints.ForgetFoundForTests();
                fromOther = new ArrivingFrom(server, otherMachine);
                FrostPeerHttp.ShortHandlerForTests = fromOther;
                Assert.Equal(0, await FrostHolderEndpoints.AnnounceAsync(gone.Address, VBTCValidatorRegistry.GetActiveValidators().Where(v => v.ValidatorAddress != gone.Address).ToList()));
                Assert.Equal(0, fromOther.Asked);
                Assert.Equal(MovedTo, KeptFor(gone));
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced) = prior;
                BtcReportSignatureBudget.Clear();
                FrostPeerHttp.ShortHandlerForTests = null;
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }

        [Fact]
        public async Task OnlyAHoldersOwnNewestWord_FromTheAddressItNames_IsKept()
        {
            await Start();
            await CreateVault(H1 + 1, keyHolders: Signers);
            var holder = Signers[3];
            var stranger = NewKey();
            var now = TimeUtil.GetTime();
            FrostHolderIdentity.ForgetForTests();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            try
            {
                // An address that holds no share of a recorded key, though it signs its own word.
                Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(stranger, MovedTo, now), MovedTo)).Code);
                // A holder's address under another key.
                var forged = await Announce(server, AnnounceQuery(holder, MovedTo, now, signedBy: Signers[0]), MovedTo);
                Assert.Equal(HttpStatusCode.Forbidden, forged.Code);
                Assert.Contains("signature", forged.Body["Message"]!.ToString());
                // A word signed long ago, sent again from the address it names.
                Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(holder, MovedTo, now - 2 * FrostHolderEndpoints.FreshSeconds), MovedTo)).Code);
                Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(holder, MovedTo, now + 2 * FrostHolderEndpoints.FreshSeconds), MovedTo)).Code);
                // An address no signer is asked at.
                Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(holder, "10.0.0.7", now), "10.0.0.7")).Code);
                Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(holder, "127.0.0.1", now), "127.0.0.1")).Code);
                // The holder's own word naming a machine the request did not come from: not kept, and told where it came from.
                var elsewhere = await Announce(server, AnnounceQuery(holder, "52.99.99.99", now), MovedTo);
                Assert.Equal(HttpStatusCode.OK, elsewhere.Code);
                Assert.False((bool)elsewhere.Body["Success"]!);
                Assert.Equal(MovedTo, elsewhere.Body["SeenAt"]!.ToString());
                Assert.Null(KeptFor(holder));

                // Its own word, now, from the address it names (an IPv4 connection on a dual-stack listener too).
                var kept = await Announce(server, AnnounceQuery(holder, MovedTo, now), "::ffff:" + MovedTo);
                Assert.True(kept.Code == HttpStatusCode.OK && (bool)kept.Body["Success"]!, kept.Body.ToString());
                Assert.Equal(MovedTo, KeptFor(holder));

                // An earlier word does not replace it, from the holder or handed on; a later one does.
                Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(holder, "52.7.7.7", now - 60), "52.7.7.7")).Code);
                Assert.NotNull(FrostHolderEndpoints.Take(holder.Address, "52.7.7.7", now - 60, Word(holder, "52.7.7.7", now - 60), arrivedFrom: null));
                Assert.Equal(MovedTo, KeptFor(holder));
                Assert.Equal(HttpStatusCode.OK, (await Announce(server, AnnounceQuery(holder, "52.8.8.8", now + 1), "52.8.8.8")).Code);
                Assert.Equal("52.8.8.8", KeptFor(holder));

                // No word is held of a holder that never gave one.
                Assert.Equal(HttpStatusCode.NotFound, (await server.CreateClient().GetAsync("/frost/holder/address/" + Signers[0].Address)).StatusCode);
            }
            finally { FrostHolderIdentity.ForgetForTests(); }
        }

        /// <summary>Validators that take their time: each request is answered after <see cref="Delay"/>, by <see cref="Answer"/> for its path and query.</summary>
        private sealed class Slow : HttpMessageHandler
        {
            public TimeSpan Delay = TimeSpan.Zero;
            public Func<Uri, string> Answer = _ => "";
            public int Asked, Open, MostOpen;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Interlocked.Increment(ref Asked);
                var open = Interlocked.Increment(ref Open);
                int most;
                while (open > (most = Volatile.Read(ref MostOpen)) && Interlocked.CompareExchange(ref MostOpen, open, most) != most) { }
                try { await Task.Delay(Delay, cancel); }
                finally { Interlocked.Decrement(ref Open); }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer(request.RequestUri!)) };
            }
        }

        [Fact]
        public async Task AHolderThatLeftAndMoved_AndLeads_AsksItselfForItsShareWhereItIsNow()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var request = await Mine(Request(vault.Uid, 0.001M));
            var pin = Assert.Single(Row(request, vault.Uid).Pins);
            var gone = Signers[3];
            var askedAt = new List<Dictionary<string, string>>();
            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced, BtcWithdrawalSigner.Reachable, BtcWithdrawalSigner.SignedCopyOnBitcoin, BtcWithdrawalSigner.SignAndBroadcast);
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                askedAt.Add(signers.ToDictionary(v => v.ValidatorAddress, v => v.IPAddress));
                return Task.FromResult((false, "", "", "not signed", (FrostCeremonyOutcome?)null));
            };
            FrostHolderIdentity.ForgetForTests(onDisk: true);
            FrostHolderEndpoints.ForgetFoundForTests();
            try
            {
                // It exits and runs on, as the holder, on a node of its own: where it validated is all that node has for it.
                await ToNextEpoch(Signers.Take(3), leaving: new[] { gone });
                VBTCValidatorRegistry.InvalidateCache();
                AccountData.GetAccounts().InsertSafe(new Account { Address = gone.Address, PublicKey = gone.Pub, PrivateKey = gone.Key.secret.ToString("x") });
                Globals.ValidatorAddress = "";
                Globals.NetworkValidators[gone.Address] = new NetworkValidator { Address = gone.Address, IPAddress = "10.0.0.1" };
                Assert.Equal(gone.Address, FrostHolderIdentity.Current);
                async Task Lead() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(gone.Address, Math.Max(Tip, pin.PinnedAtVfxHeight + 10 * BtcWithdrawalSigner.TurnBlocks)); }
                await Lead();
                Assert.Equal("10.0.0.1", askedAt[^1][gone.Address]);

                // The validators, on their own machines, keep what it says; so does its own node.
                FrostPeerHttp.ShortHandlerForTests = new Answering { Answer = JsonConvert.SerializeObject(new { Success = true, Message = "", SeenAt = MovedTo }) };
                await KeepFoundWithShare(vault.Uid, gone, gone.Address);

                // Leading, it asks itself for its share where it is now, as it asks every other holder.
                await Lead();
                Assert.Equal(MovedTo, askedAt[^1][gone.Address]);

                // A word no validator kept is not kept here either.
                DbContext.DB_vBTC.DropCollection(FrostHolderEndpoints.Collection);
                Globals.NetworkValidators.TryRemove(gone.Address, out _);
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostPeerHttp.ShortHandlerForTests = new Answering { Answer = JsonConvert.SerializeObject(new { Success = false, Message = "Not kept.", SeenAt = MovedTo }) };
                await KeepFoundWithShare(vault.Uid, gone, gone.Address);
                Assert.Null(KeptFor(gone));

                // A validator whose answer is far longer than a peer's reply may be: read only up to that bound, never whole,
                // and nothing is kept from it.
                FrostHolderEndpoints.ForgetFoundForTests();
                var long_ = new AnsweringAtLength(4 * 1024 * 1024);
                FrostPeerHttp.ShortHandlerForTests = long_;
                await KeepFoundWithShare(vault.Uid, gone, gone.Address);
                Assert.True(long_.Asked > 0);
                Assert.True(long_.MostRead <= 2 * NodeHttp.MaxPeerReplyBytes, $"{long_.MostRead} bytes of a peer's answer read");
                Assert.Null(KeptFor(gone));
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, BtcWithdrawalSigner.Reachable, BtcWithdrawalSigner.SignedCopyOnBitcoin, BtcWithdrawalSigner.SignAndBroadcast) = prior;
                BtcWithdrawalSigner.CeremonyForTests = null;
                BtcWithdrawalSigner.ForgetAttempts();
                BtcWithdrawalSigner.ForgetWithheld();
                FrostPeerHttp.ShortHandlerForTests = null;
                Globals.NetworkValidators.TryRemove(gone.Address, out _);
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }

        [Fact]
        public async Task ValidatorsSlowToAnswer_DoNotHoldUpTheSignerLoop_AndTheHoldersAreStillFound()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var left = Signers.Skip(2).ToList();
            var me = Signers[0].Address;
            await ToNextEpoch(Signers.Take(2), leaving: left);
            VBTCValidatorRegistry.InvalidateCache();
            foreach (var holder in left) Globals.NetworkValidators.TryRemove(holder.Address, out _);
            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced);
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            FrostHolderIdentity.ForgetForTests();
            FrostHolderEndpoints.ForgetFoundForTests();
            DbContext.DB_vBTC.DropCollection(FrostHolderEndpoints.Collection);
            var now = TimeUtil.GetTime();
            var validators = new Slow
            {
                Delay = TimeSpan.FromSeconds(2),
                Answer = uri =>
                {
                    var holder = left.Single(h => uri.AbsolutePath.EndsWith("/" + h.Address, StringComparison.Ordinal));
                    return JsonConvert.SerializeObject(new { Success = true, Address = holder.Address, IPAddress = MovedTo, Timestamp = now, Signature = Word(holder, MovedTo, now) });
                },
            };
            NodeHttp.PeerHandlerForTests = validators;
            try
            {
                // The signer loop's call comes back at once; the asking goes on apart from it.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                FrostHolderEndpoints.KeepFound(me);
                Assert.True(clock.ElapsedMilliseconds < 1_000, $"the call took {clock.ElapsedMilliseconds} ms");
                var pass = FrostHolderEndpoints.KeepingFound;
                Assert.False(pass.IsCompleted);
                Assert.All(left, h => Assert.Null(KeptFor(h)));

                // While a pass runs the loop's next calls start no other, due or not.
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderEndpoints.KeepFound(me);
                Assert.Same(pass, FrostHolderEndpoints.KeepingFound);

                // The pass ends in its own time, with every holder found, both asked for side by side.
                await pass;
                Assert.All(left, h => Assert.Equal(MovedTo, KeptFor(h)));
                var asked = VBTCValidatorRegistry.GetActiveValidators().Count(v => v.ValidatorAddress != me);   // each is asked for each holder
                Assert.Equal(left.Count * asked, validators.Asked);
                Assert.Equal(left.Count * asked, validators.MostOpen);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2 * left.Count), $"the pass took {clock.Elapsed}");

                // Once it has ended, a pass that is due starts again.
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderEndpoints.KeepFound(me);
                Assert.NotSame(pass, FrostHolderEndpoints.KeepingFound);
                await FrostHolderEndpoints.KeepingFound;
            }
            finally
            {
                try { await FrostHolderEndpoints.KeepingFound; } catch { }
                (Globals.ValidatorAddress, Globals.IsChainSynced) = prior;
                NodeHttp.PeerHandlerForTests = null;
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderIdentity.ForgetForTests();
            }
        }

        [Fact]
        public async Task ManyHoldersAreAskedFor_AFewAtOnce_NotOneAfterAnother()
        {
            await Start();
            var prior = Globals.IsChainSynced;
            FrostHolderEndpoints.ForgetFoundForTests();
            var validators = new Slow { Delay = TimeSpan.FromMilliseconds(300), Answer = _ => "{\"Success\":false}" };
            NodeHttp.PeerHandlerForTests = validators;
            try
            {
                var holders = Enumerable.Range(0, 3 * FrostHolderEndpoints.LookUpsAtOnce).Select(_ => NewKey().Address).ToList();
                var peers = new List<VBTCValidator> { new() { ValidatorAddress = Signers[0].Address, IPAddress = "52.0.0.1" } };
                await FrostHolderEndpoints.LookUpAsync(holders, peers);
                Assert.Equal(holders.Count, validators.Asked);
                Assert.Equal(FrostHolderEndpoints.LookUpsAtOnce, validators.MostOpen);
            }
            finally
            {
                Globals.IsChainSynced = prior;
                NodeHttp.PeerHandlerForTests = null;
                FrostHolderEndpoints.ForgetFoundForTests();
            }
        }

        [Fact]
        public async Task ANodeWithNoWordOfAHolderThatLeft_AsksTheValidators_AndKeepsOnlyWhatTheHolderSigned()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);   // coins under the key: its holders are the ones looked for
            var gone = Signers[3];
            var me = Signers[0].Address;
            await ToNextEpoch(Signers.Take(3), leaving: new[] { gone });
            VBTCValidatorRegistry.InvalidateCache();
            Globals.NetworkValidators.TryRemove(gone.Address, out _);
            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced);
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            FrostHolderIdentity.ForgetForTests();
            FrostHolderEndpoints.ForgetFoundForTests();
            DbContext.DB_vBTC.DropCollection(FrostHolderEndpoints.Collection);   // this node never saw the holder
            var validators = new Answering();
            NodeHttp.PeerHandlerForTests = validators;
            try
            {
                var now = TimeUtil.GetTime();
                string Held(string ip, long at, V signedBy) => JsonConvert.SerializeObject(new { Success = true, Address = gone.Address, IPAddress = ip, Timestamp = at, Signature = Word(gone, ip, at, signedBy) });

                // A validator's answer that the holder did not sign is not believed.
                validators.Answer = Held("52.6.6.6", now, signedBy: Signers[1]);
                await FrostHolderEndpoints.KeepFoundAsync(me);
                Assert.True(validators.Asked > 0);
                Assert.Null(KeptFor(gone));

                // Nor one that moves the holder's signed word to another address.
                FrostHolderEndpoints.ForgetFoundForTests();
                validators.Answer = Held(MovedTo, now, signedBy: gone).Replace(MovedTo, "52.6.6.6");
                await FrostHolderEndpoints.KeepFoundAsync(me);
                Assert.Null(KeptFor(gone));

                // The holder's own word, handed on, is kept: this node asks it there. Signed a while ago is no bar.
                FrostHolderEndpoints.ForgetFoundForTests();
                validators.Answer = Held(MovedTo, now - 3_600, signedBy: gone);
                await FrostHolderEndpoints.KeepFoundAsync(me);
                Assert.Equal(MovedTo, KeptFor(gone));

                // With a word that recent, nobody is asked again.
                FrostHolderEndpoints.ForgetFoundForTests();
                var asked = validators.Asked;
                await FrostHolderEndpoints.KeepFoundAsync(me);
                Assert.Equal(asked, validators.Asked);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced) = prior;
                NodeHttp.PeerHandlerForTests = null;
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderIdentity.ForgetForTests();
            }
        }

        [Fact]
        public async Task AHolderThatStoppedValidating_KeepsItsWalletPassword_WhileItHoldsAShareToSignWith()
        {
            const string password = "correct horse 12";
            const string share = "{\"header\":{\"version\":0},\"identifier\":\"04\",\"signing_share\":\"5ecre7\"}";
            var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
            var gone = Signers[3];
            var prior = (Globals.ValidatorAddress, Globals.IsWalletEncrypted, Globals.EncryptPassword, Globals.AdjudicateAccount, Globals.NFTsDownloading);
            SecureString Typed() { var typed = new SecureString(); foreach (var c in password) typed.AppendChar(c); return typed; }
            try
            {
                TestWalletKeystore.Ensure(password);
                Globals.IsWalletEncrypted = true;
                Globals.EncryptPassword = Typed();
                Globals.AdjudicateAccount = null!;
                Globals.NFTsDownloading = false;
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
                {
                    SmartContractUID = vault, ValidatorAddress = gone.Address, KeyPackage = share, PubkeyPackage = "pkp|" + vault,
                    GroupPublicKey = old.GroupKeyHex, CreatedTimestamp = TimeUtil.GetTime(),
                }));

                // It has stopped validating; the old key it holds a share of still has coins to sweep.
                Globals.ValidatorAddress = "";
                FrostHolderIdentity.ForgetForTests(onDisk: true);
                Assert.Equal(gone.Address, FrostHolderIdentity.Current);

                // The password stays when the clearing timer fires, so its share still opens to sign with.
                ClientCallService.ClearPasswordIfDue();
                Assert.True(Globals.EncryptPassword.Length > 0);
                Assert.Equal(share, FrostValidatorKeyStore.GetKeyPackage(vault, gone.Address)!.KeyPackage);

                // Locked (a restart), it stays locked until its operator unlocks it, and then stays unlocked.
                Globals.EncryptPassword = new SecureString();
                ClientCallService.ClearPasswordIfDue();
                Assert.True(KeystoreCrypto.IsSealed(FrostValidatorKeyStore.GetKeyPackage(vault, gone.Address)!.KeyPackage));
                Globals.EncryptPassword = Typed();
                ClientCallService.ClearPasswordIfDue();
                Assert.Equal(share, FrostValidatorKeyStore.GetKeyPackage(vault, gone.Address)!.KeyPackage);

                // A node with no share to sign with is locked again by the timer, as before.
                FrostValidatorKeyStore.DeleteKeyPackages(vault);
                FrostHolderIdentity.ForgetForTests(onDisk: true);
                ClientCallService.ClearPasswordIfDue();
                Assert.Equal(0, Globals.EncryptPassword.Length);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsWalletEncrypted, Globals.EncryptPassword, Globals.AdjudicateAccount, Globals.NFTsDownloading) = prior;
                WalletEncryptionService.ResetPasswordChecks();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }

        [Fact]
        public async Task AHolderThatStoppedValidating_KeepsItsPassword_AfterItsKeyIsEmptied_SoCoinsPaidThereLaterCanBeSigned()
        {
            const string password = "correct horse 12";
            const string share = "{\"header\":{\"version\":0},\"identifier\":\"04\",\"signing_share\":\"5ecre7\"}";
            var (vault, old, _) = await ReKeyedWithCoinsUnderTheOldKey();
            var gone = Signers[3];
            var prior = (Globals.ValidatorAddress, Globals.IsWalletEncrypted, Globals.EncryptPassword, Globals.AdjudicateAccount, Globals.NFTsDownloading, Globals.PasswordClearTime);
            SecureString Typed() { var typed = new SecureString(); foreach (var c in password) typed.AppendChar(c); return typed; }
            try
            {
                TestWalletKeystore.Ensure(password);
                Globals.IsWalletEncrypted = true;
                Globals.EncryptPassword = Typed();
                Globals.AdjudicateAccount = null!;
                Globals.NFTsDownloading = false;
                Globals.PasswordClearTime = 10;
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
                {
                    SmartContractUID = vault, ValidatorAddress = gone.Address, KeyPackage = share, PubkeyPackage = "pkp|" + vault,
                    GroupPublicKey = old.GroupKeyHex, CreatedTimestamp = TimeUtil.GetTime(),
                }));
                Globals.ValidatorAddress = "";
                FrostHolderIdentity.ForgetForTests(onDisk: true);

                // Its old key still has coins to sweep: the password stays, and its operator is told so.
                ClientCallService.ClearPasswordIfDue();
                Assert.True(Globals.EncryptPassword.Length > 0);
                Assert.Equal("while this node holds a share of a vault key", ClientCallService.PasswordKeptFor());

                // The sweep confirms. It is a recorded holder still, with its share, of a key that holds nothing now. Bitcoin
                // can still be paid to that key's address, and only its holders can move it: the timer keeps the password.
                await ConfirmEverySweep(vault);
                Assert.Equal(0, BtcVaultKeys.HeldUnder(BtcAttestStore.ScriptRow(old.ScriptHex)!));
                FrostHolderIdentity.ForgetForTests();
                Assert.Contains(gone.Address, FrostHolderIdentity.RecordedHolders());
                Assert.False(FrostHolderIdentity.HoldsLiveKey(gone.Address));
                Assert.Equal(gone.Address, FrostHolderIdentity.Current);
                Assert.Equal("while this node holds a share of a vault key", ClientCallService.PasswordKeptFor());
                ClientCallService.ClearPasswordIfDue();
                Assert.True(Globals.EncryptPassword.Length > 0);
                Assert.Equal(share, FrostValidatorKeyStore.GetKeyPackage(vault, gone.Address)!.KeyPackage);

                // Coins paid to that key later are signed for with no unlock by its operator: the share still opens.
                await Deposit(ScriptOf(old), 100_000);
                ClientCallService.ClearPasswordIfDue();
                Assert.True(Globals.EncryptPassword.Length > 0);
                Assert.Equal(share, FrostValidatorKeyStore.GetKeyPackage(vault, gone.Address)!.KeyPackage);

                // With no share of any recorded key left, the timer locks its wallet as it locks any other.
                FrostValidatorKeyStore.DeleteKeyPackages(vault);
                FrostHolderIdentity.ForgetForTests();
                Assert.Equal("for about 10 minutes", ClientCallService.PasswordKeptFor());
                ClientCallService.ClearPasswordIfDue();
                Assert.Equal(0, Globals.EncryptPassword.Length);

                // A validator is told what holds for it.
                Globals.ValidatorAddress = Signers[0].Address;
                Assert.Equal("while this node validates", ClientCallService.PasswordKeptFor());
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsWalletEncrypted, Globals.EncryptPassword, Globals.AdjudicateAccount, Globals.NFTsDownloading, Globals.PasswordClearTime) = prior;
                WalletEncryptionService.ResetPasswordChecks();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
            }
        }

        [Fact]
        public async Task TheSignaturesOneSourceHasCheckedAMinute_AreBounded_AndAnotherSourceIsNotHeldUp()
        {
            await Start();
            await CreateVault(H1 + 1, keyHolders: Signers);
            var holder = Signers[3];
            const string busy = "52.1.1.1";
            var at = TimeUtil.GetTime();
            var now = 1_000_000L;
            var priorNow = BtcReportSignatureBudget.NowMs;
            var priorChecksNow = FrostSignatureChecks.NowMs;
            BtcReportSignatureBudget.Clear();
            FrostSignatureChecks.Clear();
            BtcReportSignatureBudget.NowMs = () => now;
            FrostSignatureChecks.NowMs = () => now;
            FrostHolderIdentity.ForgetForTests();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            try
            {
                // A request that is refused before its signature is read takes nothing from its source's minute.
                for (var i = 0; i < 2 * FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(HttpStatusCode.Forbidden, (await Announce(server, AnnounceQuery(holder, busy, at - 2 * FrostHolderEndpoints.FreshSeconds), busy)).Code);

                // One source has a minute's signatures that do not verify checked (its network's count): none is the holder's.
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                {
                    var forged = await Announce(server, AnnounceQuery(holder, Spread(busy, i), at, signedBy: Signers[0]), Spread(busy, i));
                    Assert.Equal(HttpStatusCode.Forbidden, forged.Code);
                    Assert.Contains("signature is not the holder's", forged.Body["Message"]!.ToString());
                }

                // Its next is refused unchecked: even the holder's own word is not kept.
                var refused = await Announce(server, AnnounceQuery(holder, busy, at), busy);
                Assert.Equal(HttpStatusCode.TooManyRequests, refused.Code);
                Assert.False((bool)refused.Body["Success"]!);
                Assert.Contains("too many signatures", refused.Body["Message"]!.ToString());
                Assert.Null(KeptFor(holder));

                // The holder, at its own address, is kept as ever.
                var kept = await Announce(server, AnnounceQuery(holder, MovedTo, at), MovedTo);
                Assert.True(kept.Code == HttpStatusCode.OK && (bool)kept.Body["Success"]!, kept.Body.ToString());
                Assert.Equal(MovedTo, KeptFor(holder));

                // A minute on, the first source's are checked again.
                now += 60_000;
                Assert.Equal(HttpStatusCode.OK, (await Announce(server, AnnounceQuery(holder, busy, at + 1), busy)).Code);
                Assert.Equal(busy, KeptFor(holder));
            }
            finally
            {
                BtcReportSignatureBudget.NowMs = priorNow;
                FrostSignatureChecks.NowMs = priorChecksNow;
                FrostSignatureChecks.Clear();
                BtcReportSignatureBudget.Clear();
                FrostHolderIdentity.ForgetForTests();
            }
        }
    }
}
