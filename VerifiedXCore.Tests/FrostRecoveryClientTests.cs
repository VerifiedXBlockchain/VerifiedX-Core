using System.Diagnostics;
using System.Threading;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator recovering its key shares asks every peer, several at once, each with a request signed for it alone,
    /// and reads each answer item by item: one peer that answers slowly, or with a flood of items under one id, does not
    /// hold up the rest or keep the node busy, and every honest copy is still recovered.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostRecoveryClientTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string _address;

        public FrostRecoveryClientTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"recovery_client_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            _address = AccountData.GetHumanAddress(pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _address, PublicKey = pub, PrivateKey = "0" + key.secret.ToString("x") });
        }

        public void Dispose()
        {
            FrostKeyBackupService.FetchFromPeerForTests = null;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private FrostKeyBackupService.BackupRecoveryItem Honest(string uid)
        {
            var (blob, hash) = FrostKeyBackupService.EncryptKeyPackage(_address, uid,
                new FrostValidatorKeyStore { KeyPackage = "{}", PubkeyPackage = "{}", GroupPublicKey = "02" + new string('d', 64), ParticipantOrderJson = "[]" });
            return new() { SmartContractUID = uid, EncryptedBlob = blob!, PlaintextHash = hash!, Version = 1 };
        }

        private static List<VBTCValidator> Peers(int n) =>
            Enumerable.Range(0, n).Select(i => new VBTCValidator { ValidatorAddress = "xPeer" + i, IPAddress = "203.0.113." + (i + 1) }).ToList();

        [Fact]
        public async Task A_flood_of_items_under_one_id_does_not_keep_the_node_busy_or_hide_the_honest_copy()
        {
            var honest = Honest("sc-flooded");
            var flood = Enumerable.Range(0, 50_000).Select(i => new FrostKeyBackupService.BackupRecoveryItem { SmartContractUID = "sc-flooded", EncryptedBlob = "junk" + i }).ToList();
            FrostKeyBackupService.FetchFromPeerForTests = p => Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(
                p.ValidatorAddress == "xPeer0" ? flood : new() { honest });

            var clock = Stopwatch.StartNew();
            var result = await FrostKeyBackupService.RecoverKeysFromPeers(_address, Peers(3));
            Assert.True(clock.ElapsedMilliseconds < 5_000, $"took {clock.ElapsedMilliseconds} ms");
            Assert.Contains("sc-flooded", result.RestoredContracts);
        }

        [Fact]
        public async Task A_slow_peer_does_not_hold_up_the_others()
        {
            var honest = Honest("sc-slow");
            FrostKeyBackupService.FetchFromPeerForTests = async p =>
            {
                if (p.ValidatorAddress == "xPeer0") await Task.Delay(3_000);
                return new() { honest };
            };
            var clock = Stopwatch.StartNew();
            var result = await FrostKeyBackupService.RecoverKeysFromPeers(_address, Peers(9));
            Assert.Contains("sc-slow", result.RestoredContracts);
            Assert.True(clock.ElapsedMilliseconds < 3_000 + 2_000, $"took {clock.ElapsedMilliseconds} ms"); // not nine times the slow one
            Assert.Equal(9, result.PeersAsked);
        }

        [Fact]
        public async Task An_answer_is_read_item_by_item_and_over_long_items_are_left_out()
        {
            var honest = Honest("sc-read");
            var answer = JsonConvert.SerializeObject(new
            {
                Success = true,
                Backups = new object[]
                {
                    honest,
                    new { SmartContractUID = new string('u', 5_000), EncryptedBlob = "x", PlaintextHash = "", Version = 1 },
                    Honest("sc-after"),
                },
            });
            var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(answer)), default, _ => true);
            Assert.True(read!.Complete);
            Assert.Equal(new[] { "sc-read", "sc-after" }, read.Items.Select(i => i.SmartContractUID));

            var refused = await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes("{\"Success\":false,\"Message\":\"no\"}")));
            Assert.Null(refused);
        }

        private sealed class EndlessStream : Stream
        {
            private readonly byte[] _start;
            private int _at;
            public EndlessStream(string start) => _start = Encoding.UTF8.GetBytes(start);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
            public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
            public override async Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken t)
            {
                if (_at < _start.Length) { var n = Math.Min(c, _start.Length - _at); Array.Copy(_start, _at, b, o, n); _at += n; return n; }
                await Task.Delay(Timeout.Infinite, t); // the body is held open
                return 0;
            }
        }

        [Fact]
        public async Task A_peer_that_holds_its_answer_open_is_given_up_on_at_the_deadline()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var clock = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FrostKeyBackupService.ReadRecoveryAnswerAsync(new EndlessStream("{\"Success\":true,\"Backups\":["), deadline.Token, _ => true));
            Assert.True(clock.ElapsedMilliseconds < 3_000);
        }

        /// <summary>A stream that counts what has been read from it.</summary>
        private sealed class CountingStream : MemoryStream
        {
            public long Taken;
            public CountingStream(byte[] b) : base(b) { }
            public override int Read(byte[] b, int o, int c) { var n = base.Read(b, o, c); Taken += n; return n; }
            public override async Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken t) { var n = await base.ReadAsync(b, o, c, t); Taken += n; return n; }
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken t = default) { var n = await base.ReadAsync(b, t); Taken += n; return n; }
        }

        [Theory]
        [InlineData("EncryptedBlob")]
        [InlineData("SomeFieldTheModelIgnores")]
        public async Task An_item_longer_than_any_honest_one_ends_the_answer_before_it_is_held(string field)
        {
            var huge = "{\"SmartContractUID\":\"sc-big\",\"" + field + "\":\"" + new string('b', 16 * 1024 * 1024) + "\"}";
            var answer = "{\"Success\":true,\"Backups\":[" + JsonConvert.SerializeObject(Honest("sc-first")) + "," + huge + "," + JsonConvert.SerializeObject(Honest("sc-later")) + "]}";
            var body = new CountingStream(Encoding.UTF8.GetBytes(answer));
            var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(body, default, _ => true);
            Assert.False(read!.Complete); // reported, and asked again
            Assert.Equal(new[] { "sc-first" }, read.Items.Select(i => i.SmartContractUID));
            Assert.True(body.Taken < 3 * FrostKeyBackupService.ItemWindowBytes, $"read {body.Taken} bytes");
        }

        [Theory]
        [InlineData("{{\"Success\":true,\"Backups\":\"{0}\"}}")]                    // the list given as one string
        [InlineData("{{\"Note\":\"{0}\",\"Success\":true,\"Backups\":[]}}")]       // a name the reader skips
        [InlineData("{{\"Success\":true,\"Extra\":{{\"Deep\":\"{0}\"}},\"Backups\":[]}}")] // inside a value it skips
        public async Task A_long_string_outside_the_items_ends_the_answer_before_it_is_held(string shape)
        {
            var body = new CountingStream(Encoding.UTF8.GetBytes(string.Format(shape, new string('z', 16 * 1024 * 1024))));
            var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(body, default, _ => true);
            Assert.False(read!.Complete);
            Assert.True(body.Taken < 3 * FrostKeyBackupService.ItemWindowBytes, $"read {body.Taken} bytes");
        }

        [Fact]
        public async Task A_peer_that_stops_inside_an_item_is_given_up_on_at_the_deadline()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var clock = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FrostKeyBackupService.ReadRecoveryAnswerAsync(new EndlessStream("{\"Success\":true,\"Backups\":[{\"SmartContractUID\":\"sc-"), deadline.Token, _ => true));
            Assert.True(clock.ElapsedMilliseconds < 3_000);
        }

        /// <summary>
        /// The look-up that tells whether an id names a contract takes every spelling of the id for it, so a peer that
        /// sends each spelling of a real id had every one kept. One is kept, and an id not written in plain ASCII none.
        /// </summary>
        [Fact]
        public async Task An_answer_keeps_one_item_for_a_contract_however_its_id_is_spelled()
        {
            var items = new List<object>();
            // Every upper and lower case spelling of the first ten letters, as a collation that ignores case reads them.
            for (var i = 0; i < 1_024; i++)
                items.Add(new { SmartContractUID = new string("abcdefghij".Select((c, bit) => (i >> bit & 1) == 1 ? char.ToUpperInvariant(c) : c).ToArray()) + ":1", EncryptedBlob = "junk" + i, PlaintextHash = "", Version = 1 });
            items.Add(new { SmartContractUID = "abcdefghij:1\u200b", EncryptedBlob = "x", PlaintextHash = "", Version = 1 });
            items.Add(new { SmartContractUID = "abcdefghi\u212a:1", EncryptedBlob = "x", PlaintextHash = "", Version = 1 });
            items.Add(new { SmartContractUID = "another:1", EncryptedBlob = "x", PlaintextHash = "", Version = 1 });
            var answer = JsonConvert.SerializeObject(new { Success = true, Backups = items });

            var read = (await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(answer)), default,
                uid => uid.StartsWith("abcdefghi", StringComparison.OrdinalIgnoreCase) || uid == "another:1"))!;

            Assert.True(read.Complete);
            Assert.Equal(new[] { "abcdefghij:1", "another:1" }, read.Items.Select(i => i.SmartContractUID));
        }

        /// <summary>
        /// A copy is opened as it is read from its peer, and not kept until every peer has answered: the copies of all
        /// peers together are as long as the peers make them.
        /// </summary>
        [Fact]
        public async Task A_copy_is_restored_as_its_peer_answers_and_is_not_held_until_every_peer_has()
        {
            var honest = Honest("sc-early");
            var firstAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var heldWhileOthersAnswer = false;
            FrostKeyBackupService.FetchFromPeerForTests = async p =>
            {
                if (p.ValidatorAddress == "xPeer0")
                {
                    firstAnswered.SetResult();
                    return new() { honest };
                }
                // The other peers answer only after the first has, with copies that open nothing.
                await firstAnswered.Task;
                for (var i = 0; i < 100 && !heldWhileOthersAnswer; i++)
                {
                    heldWhileOthersAnswer = FrostValidatorKeyStore.GetKeyPackage("sc-early", _address) != null;
                    if (!heldWhileOthersAnswer) await Task.Delay(20);
                }
                return new() { new() { SmartContractUID = "sc-early", EncryptedBlob = "junk-" + p.ValidatorAddress } };
            };

            var result = await FrostKeyBackupService.RecoverKeysFromPeers(_address, Peers(3));

            Assert.True(heldWhileOthersAnswer, "the first peer's copy was not restored while the other peers were still answering");
            Assert.Contains("sc-early", result.RestoredContracts);
            Assert.Equal(3, result.PeersAsked);
            Assert.Equal(0, result.PeersFailed);
        }

        /// <summary>Read for a recovery, an answer hands each kept item on once and keeps only its id.</summary>
        [Fact]
        public async Task An_answer_read_for_a_recovery_hands_each_item_on_and_keeps_no_blob()
        {
            var answer = JsonConvert.SerializeObject(new { Success = true, Backups = new[] { Honest("sc-one"), Honest("sc-two"), Honest("sc-one") } });
            var handedOn = new List<FrostKeyBackupService.BackupRecoveryItem>();

            var read = (await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(answer)), default, _ => true, taken: handedOn.Add))!;

            Assert.Equal(new[] { "sc-one", "sc-two" }, handedOn.Select(i => i.SmartContractUID));
            Assert.All(handedOn, i => Assert.NotEmpty(i.EncryptedBlob));
            Assert.Equal(new[] { "sc-one", "sc-two" }, read.Items.Select(i => i.SmartContractUID));
            Assert.All(read.Items, i => Assert.Empty(i.EncryptedBlob));
        }

        [Fact]
        public async Task An_answer_keeps_one_item_a_contract_and_few_under_ids_that_name_none()
        {
            var items = new List<object>();
            for (var i = 0; i < 1_000; i++) items.Add(new { SmartContractUID = "sc-real", EncryptedBlob = "junk" + i, PlaintextHash = "", Version = 1 });
            for (var i = 0; i < 1_000; i++) items.Add(new { SmartContractUID = "made-up-" + i, EncryptedBlob = "x", PlaintextHash = "", Version = 1 });
            var answer = JsonConvert.SerializeObject(new { Success = true, Backups = items });
            var kept = (await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(answer)), default, uid => uid == "sc-real"))!.Items;
            Assert.Single(kept, i => i.SmartContractUID == "sc-real");
            Assert.Equal(FrostKeyBackupService.MaxUnboundItemsPerAnswer, kept.Count(i => i.SmartContractUID.StartsWith("made-up-")));
        }

        [Fact]
        public async Task An_answer_carrying_every_backup_a_peer_keeps_before_their_vaults_exist_is_read_in_full()
        {
            // A peer keeps this many of an owner's backups under ids that name no contract yet; the owner gets them all back.
            var most = VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace;
            var items = Enumerable.Range(0, most).Select(i => (object)new { SmartContractUID = "ceremony-" + i, EncryptedBlob = "blob" + i, PlaintextHash = "", Version = 1 }).ToList();
            var answer = JsonConvert.SerializeObject(new { Success = true, Backups = items });

            var read = (await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(answer)), default, _ => false))!;

            Assert.True(read.Complete);
            Assert.Equal(Enumerable.Range(0, most).Select(i => "ceremony-" + i), read.Items.Select(i => i.SmartContractUID));
        }

        /// <summary>
        /// A peer keeps an owner's recent backups under ids that name no contract and, apart from them, the newest of each
        /// ceremony leader's: an answer carrying all of them is read in full. One carrying more is read up to that many
        /// and is not taken as complete.
        /// </summary>
        [Fact]
        public async Task An_answer_carrying_the_recent_backups_and_every_leaders_is_read_in_full_and_one_carrying_more_is_incomplete()
        {
            var most = VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxUnboundBackupsWithinGrace
                + VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxReservedLeaders * VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxReservedBackupsPerLeader;
            Assert.Equal(most, FrostKeyBackupService.MaxUnboundItemsPerAnswer);
            string Answer(int count) => JsonConvert.SerializeObject(new
            {
                Success = true,
                Backups = Enumerable.Range(0, count).Select(i => (object)new { SmartContractUID = "ceremony-" + i, EncryptedBlob = "blob" + i, PlaintextHash = "", Version = 1 }).ToList(),
            });

            var whole = (await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(Answer(most))), default, _ => false))!;
            Assert.True(whole.Complete);
            Assert.Equal(Enumerable.Range(0, most).Select(i => "ceremony-" + i), whole.Items.Select(i => i.SmartContractUID));

            var over = (await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(Answer(most + 1))), default, _ => false))!;
            Assert.False(over.Complete);
            Assert.Equal(most, over.Items.Count);
        }

        private static string AnswerOf(int contracts) => "{\"Success\":true,\"Backups\":[" + string.Join(",", Enumerable.Range(0, contracts).Select(i =>
            JsonConvert.SerializeObject(new { SmartContractUID = "sc-" + i, EncryptedBlob = new string('e', 16 * 1024), PlaintextHash = "", Version = 1 }))) + "]}";

        [Fact]
        public async Task An_answer_longer_than_any_honest_one_is_read_no_further_and_is_marked_incomplete()
        {
            var big = AnswerOf(300);
            var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(big)), default, _ => true, maxItems: 1_000, maxBytes: 1024 * 1024);
            Assert.False(read!.Complete);
            Assert.InRange(read.Items.Count, 1, 1024 * 1024 / (16 * 1024));
        }

        [Fact]
        public async Task An_honest_answer_for_every_contract_on_chain_is_read_in_full()
        {
            // As many full-size backups as the bounds allow for this chain: all of them are read.
            var contracts = 2_000;
            var read = await FrostKeyBackupService.ReadRecoveryAnswerAsync(new MemoryStream(Encoding.UTF8.GetBytes(AnswerOf(contracts))), default, _ => true,
                maxItems: contracts + 16, maxBytes: (long)(contracts + 16) * 20 * 1024);
            Assert.True(read!.Complete);
            Assert.Equal(contracts, read.Items.Count);
            Assert.True(FrostKeyBackupService.MaxItemsPerAnswer >= FrostKeyBackupService.MinItemsPerAnswer);
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public async Task A_recovery_with_a_peer_read_only_in_part_reports_it_and_asks_again()
        {
            var calls = 0;
            FrostKeyBackupService.FetchFromPeerForTests = _ => { Interlocked.Increment(ref calls); return Task.FromResult<List<FrostKeyBackupService.BackupRecoveryItem>?>(new()); };
            var result = await FrostKeyBackupService.RecoverKeysFromPeersWithRetry(_address, Peers(2));
            Assert.Empty(result.PeersIncomplete);
            Assert.Equal(2, calls); // complete answers: asked once
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "VerifiedXCore", "Bitcoin", "Services", "FrostKeyBackupService.cs"));
            Assert.Contains("if (first.PeersFailed == 0 && first.PeersIncomplete.Count == 0) return first;", source);
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void Every_peer_is_asked_with_a_request_signed_for_it_alone()
        {
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "VerifiedXCore", "Bitcoin", "Services", "FrostKeyBackupService.cs"));
            var loop = source.IndexOf("await Task.WhenAll(peers.Select(async validator =>", StringComparison.Ordinal);
            Assert.True(loop > 0);
            Assert.InRange(source.IndexOf("SignedRecoveryRequest(validatorAddress, validator.ValidatorAddress)", loop, StringComparison.Ordinal) - loop, 1, 400);
        }

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;
    }
}
