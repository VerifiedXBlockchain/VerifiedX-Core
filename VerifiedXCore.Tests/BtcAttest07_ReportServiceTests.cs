using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using BtcBlock = NBitcoin.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Bitcoin facts in consensus, part 7: validators sign a report and bring their signatures together (plan 3.4).
    /// Nobody is chosen: each validator works out the report, signs its hash, exchanges signatures with the others,
    /// and whoever holds two thirds submits. The mempool keeps one copy and a block carries it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcAttest07_ReportServiceTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly string? _priorValidator = Globals.ValidatorAddress;

        public BtcAttest07_ReportServiceTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            BtcReportSignatures.Clear();
            BtcReportSignatureBudget.Clear();
            BtcReportService.SubmitWaitOverride = TimeSpan.Zero;
            // Each validator's key is in its own wallet; here they share one process, so one wallet holds them all.
            foreach (var v in Signers.Append(Unfunded))
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
        }

        public override void Dispose()
        {
            BtcReportSignatures.Clear();
            BtcReportSignatureBudget.Clear();
            BtcReportSignatureBudget.NowMs = () => Environment.TickCount64;
            BtcReportSignatureBudget.RegisteredIpForTests = null;
            BtcReportService.SubmitWaitOverride = null;
            Globals.ValidatorAddress = _priorValidator;
            base.Dispose();
        }

        private sealed class View : IBtcChainView
        {
            private readonly Btc _chain;
            public View(Btc chain) { _chain = chain; }
            public long TipHeight => _chain.Tip;
            public BtcHeader? HeaderAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Header(height) : null;
            public BtcBlock? BlockAt(long height) => height >= Checkpoint - 11 && height <= TipHeight ? _chain.Block(height) : null;
        }

        private static long Tip => Globals.LastBlock.Height;
        private static readonly Func<BtcReport, string, BtcReportSignature?, CancellationToken, Task> NoNetwork = (_, _, _, _) => Task.CompletedTask;

        /// <summary>One validator's round. They share this process's signature store, which stands in for the exchange between them.</summary>
        private Task StepAs(V validator, IBtcChainView view)
        {
            Globals.ValidatorAddress = validator.Address;
            return BtcReportService.StepAsync(view, NoNetwork, CancellationToken.None);
        }

        private static List<VerifiedXCore.Models.Transaction> ReportsInMempool() =>
            TransactionData.GetPool().Find(x => x.TransactionType == TransactionType.VBTC_V2_BTC_REPORT).ToList();

        [Fact]
        public async Task Validators_EachSignTheSameReport_AndTheOneThatReachesTwoThirdsSubmitsIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var deposit = Pay(vault.Script, 150_000);
            var at = _btc.Mine(deposit);
            _btc.MineEmpty(BtcAttestRules.Depth);
            var view = new View(_btc);

            await StepAs(Signers[0], view);
            await StepAs(Signers[1], view);
            Assert.Empty(ReportsInMempool()); // two of four: not two thirds

            // A validator that is registered but does not hold the validator balance signs nothing that counts.
            await StepAs(Unfunded, view);
            Assert.Empty(ReportsInMempool());

            await StepAs(Signers[2], view);
            var tx = Assert.Single(ReportsInMempool());
            Assert.Equal(TransactionRating.A, tx.TransactionRating);
            Assert.True(BtcReport.TryParse(tx.Data, out var report, out _));
            Assert.Equal(at, report!.BlockHeight);
            // Exactly the signatures required, in address order.
            Assert.Equal(3, report.Signatures!.Count);
            Assert.Equal(Signers.Take(3).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), report.Signatures.Select(s => s.ValidatorAddress));

            // The fourth validator arrives late: the report is already in the mempool, and it adds nothing.
            await StepAs(Signers[3], view);
            Assert.Single(ReportsInMempool());

            // The block builder takes it, the block is applied, and the deposit is in state.
            var chosen = await TransactionData.ProcessTxPool();
            Assert.Equal(tx.Hash, Assert.Single(chosen).Hash);
            await Apply(Tip + 1, chosen.ToArray());
            Assert.Equal(150_000, BtcAttestStore.Total(vault.Uid).HeldSats);

            // Nothing is left to sign, for any of them.
            foreach (var v in Signers) await StepAs(v, view);
            Assert.Empty(await TransactionData.ProcessTxPool());
            Assert.Empty(BtcReportService.Status.Offered);
        }

        /// <summary>
        /// #655: from SignerEndorsementHeight a signer's heartbeat carries its signature over the report it signed last, an
        /// endorsement the chain takes from it; before the height the heartbeat is as it always was.
        /// </summary>
        [Fact]
        public async Task ASignersHeartbeat_EndorsesTheReportItSignedLast_FromTheHeight()
        {
            var prior = Globals.SignerEndorsementHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                _btc.Mine(Pay(vault.Script, 150_000));
                _btc.MineEmpty(BtcAttestRules.Depth);
                BtcReportService.ForgetEndorsementForTests();
                BtcReportService.SubmitWaitOverride = TimeSpan.FromHours(1);
                await StepAs(Signers[1], new View(_btc));
                var signed = BtcReportService.LatestEndorsement!;
                Assert.Equal(BtcReportSignatures.For(signed.ReportHash, signed.Epoch).Single(s => s.ValidatorAddress == Signers[1].Address).Signature, signed.Signature);

                Globals.SignerEndorsementHeight = long.MaxValue;
                Assert.DoesNotContain(BtcSignerAttendance.HeartbeatField, VBTCValidatorHeartbeatService.HeartbeatData(new { ValidatorAddress = Signers[1].Address }, Tip + 1));
                Globals.SignerEndorsementHeight = 1;
                var data = VBTCValidatorHeartbeatService.HeartbeatData(new { ValidatorAddress = Signers[1].Address }, Tip + 1);
                Assert.True(BtcSignerAttendance.TryRead(data, Tip + 1, out var carried));
                Assert.Equal(signed.ReportHash, carried.ReportHash);
                Assert.Null(BtcSignerAttendance.Refusal(Signers[1].Address, carried, Tip + 1));
            }
            finally { Globals.SignerEndorsementHeight = prior; }
        }

        /// <summary>
        /// #655: a report carries only the quorum's signatures (a mempool rule keeps copies from being padded), so the chain
        /// does not show which other members signed. Each validator receives every signature that is exchanged, and its
        /// report status now names, for each report it offers, the members it has no signature from: a seat that never
        /// signs shows there report after report.
        /// </summary>
        [Fact]
        public async Task TheReportStatus_NamesTheMembersThatHaveNotSigned()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            _btc.Mine(Pay(vault.Script, 150_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var view = new View(_btc);

            BtcReportService.SubmitWaitOverride = TimeSpan.FromHours(1);
            await StepAs(Signers[0], view);
            await StepAs(Signers[2], view);
            var offered = JObject.FromObject(Assert.Single(BtcReportService.Status.Offered));
            Assert.Equal(new[] { Signers[1].Address, Signers[3].Address }.OrderBy(a => a, StringComparer.Ordinal), offered["NotSignedBy"]!.ToObject<List<string>>());
            Assert.Equal(2, (int)offered["Signatures"]!);
        }

        /// <summary>
        /// #655: a signer whose Bitcoin view has stopped gives nothing to the two thirds its seat counts toward, and
        /// nothing said so. Its operator is now told in the report status (and the error log); a validator not in the
        /// set, or one whose view is level with the chain's, is not.
        /// </summary>
        [Fact]
        public async Task ASignerWhoseBitcoinViewIsBehindTheChains_IsToldSo()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Pay(vault.Script, 150_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Apply(Tip + 1, Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, _btc.Tip), BtcAttestRules.EpochOf(Tip + 1)))));
            var attested = BtcAttestStore.GetMeta()!.TipHeight;
            var behind = new View(_btc.ForkAfter(attested - 2));

            await StepAs(Signers[1], behind);
            Assert.Contains("is behind the chain's", BtcReportService.Status.SignerWarning);
            await StepAs(Unfunded, behind);                                                // registered, but not a signer
            Assert.Null(BtcReportService.Status.SignerWarning);
            await StepAs(Signers[1], new View(_btc));
            Assert.Null(BtcReportService.Status.SignerWarning);
        }

        /// <summary>
        /// Only signatures for reports this node has planned are checked and kept. A signature for any other hash is of
        /// no use to it and costs a check, and old signatures (public once mined, valid for ever for their hash) used to
        /// take the place of the ones for the report in hand. A report planned after its signature arrived takes it when
        /// it comes again (every signer asks the signers it lacks).
        /// </summary>
        [Fact]
        public async Task ASignatureForAReportThisNodeHasNotPlanned_IsRefusedUnchecked()
        {
            await Start();
            string Sig(V v, string h) => SignatureService.CreateSignature(BtcReport.SigningMessage(h), v.Key, v.Pub);
            string Hash(int i) => i.ToString("x").PadLeft(64, 'c');
            var planned = new string('a', 64);
            var notPlanned = new string('b', 64);
            BtcReportSignatures.NotePlanned(planned);
            Assert.True(BtcReportSignatures.Accept(planned, 0, Signers[0].Address, Sig(Signers[0], planned), Tip).Ok);

            var checks = 0;
            bool Count() { checks++; return true; }
            var (ok, why) = BtcReportSignatures.Accept(notPlanned, 0, Signers[0].Address, Sig(Signers[0], notPlanned), Tip, mayCheck: Count);
            Assert.False(ok);
            Assert.Equal(BtcReportSignatures.NotPlannedReason, why);
            for (var i = 0; i < 40; i++)
                Assert.False(BtcReportSignatures.Accept(Hash(i), 0, Signers[0].Address, Sig(Signers[0], Hash(i)), Tip, mayCheck: Count).Ok);
            Assert.Equal(0, checks);
            Assert.Single(BtcReportSignatures.For(planned, 0));
            Assert.Empty(BtcReportSignatures.For(notPlanned, 0));

            var early = new string('d', 64);
            Assert.False(BtcReportSignatures.Accept(early, 0, Signers[1].Address, Sig(Signers[1], early), Tip).Ok);
            BtcReportSignatures.NotePlanned(early);
            Assert.True(BtcReportSignatures.Accept(early, 0, Signers[1].Address, Sig(Signers[1], early), Tip).Ok);
            Assert.Single(BtcReportSignatures.For(early, 0));
        }

        /// <summary>An invalid signature sent again is refused without a second check; the member's real one is still taken.</summary>
        [Fact]
        public async Task AnInvalidSignatureSentAgain_IsNotCheckedAgain_AndDoesNotShutOutTheRealOne()
        {
            await Start();
            var hash = new string('a', 64);
            BtcReportSignatures.NotePlanned(hash);
            var junk = SignatureService.CreateSignature(BtcReport.SigningMessage(new string('b', 64)), Signers[0].Key, Signers[0].Pub);
            var checks = 0;
            bool Count() { checks++; return true; }
            for (var i = 0; i < 10; i++)
                Assert.Equal(BtcReportSignatures.NotValidReason, BtcReportSignatures.Accept(hash, 0, Signers[0].Address, junk, Tip, mayCheck: Count).Why);
            Assert.Equal(1, checks);

            var real = SignatureService.CreateSignature(BtcReport.SigningMessage(hash), Signers[0].Key, Signers[0].Pub);
            Assert.True(BtcReportSignatures.Accept(hash, 0, Signers[0].Address, real, Tip, mayCheck: Count).Ok);
            Assert.Equal(2, checks);
        }

        /// <summary>
        /// The signature route needs no authentication, so each source may have only so many signatures checked a minute;
        /// past that its signatures are refused unchecked until the minute is over.
        /// </summary>
        [Fact]
        public async Task TheSignatureRoute_ChecksOnlySoManySignaturesASourceSendsAMinute()
        {
            await Start();
            var now = 1_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            var hash = new string('d', 64);
            BtcReportSignatures.NotePlanned(hash);
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<JObject> Post(V v, string signedHash)
            {
                var body = JsonConvert.SerializeObject(new BtcReportSignatureMessage
                {
                    ReportHash = hash, SignerEpoch = 0, ValidatorAddress = v.Address,
                    Signature = SignatureService.CreateSignature(BtcReport.SigningMessage(signedHash), v.Key, v.Pub),
                });
                var r = await client.PostAsync("/frost/btcreport/signature", new StringContent(body, Encoding.UTF8, "application/json"));
                return JObject.Parse(await r.Content.ReadAsStringAsync());
            }

            for (var i = 0; i < BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                Assert.Equal(BtcReportSignatures.NotValidReason, (await Post(Signers[0], i.ToString("x").PadLeft(64, 'e'))).Value<string>("Message"));
            var refused = await Post(Signers[1], hash); // valid, but past the budget: not checked
            Assert.False(refused.Value<bool>("Success"));
            Assert.Equal(BtcReportSignatures.NoBudgetReason, refused.Value<string>("Message"));
            Assert.Empty(BtcReportSignatures.For(hash, 0));

            now += 60_000;
            Assert.True((await Post(Signers[1], hash)).Value<bool>("Success"));
            Assert.Single(BtcReportSignatures.For(hash, 0));
        }

        private static JObject Handle(string hash, V signer, string signedHash, string caller) =>
            JObject.FromObject(BtcReportService.HandleSignature(new BtcReportSignatureMessage
            {
                ReportHash = hash, SignerEpoch = 0, ValidatorAddress = signer.Address,
                Signature = SignatureService.CreateSignature(BtcReport.SigningMessage(signedHash), signer.Key, signer.Pub),
            }, IPAddress.Parse(caller)));

        /// <summary>
        /// A budget per source is no bound for a party with many addresses
        /// (one IPv6 /48 holds 65,536 /64s). Callers that are not the named member at its registered address share one
        /// budget, so new addresses buy no more checks; a member posting from its own address keeps its budget.
        /// </summary>
        [Fact]
        public async Task TheSignatureRoute_CallersFromManyAddresses_ShareOneBudget_AndAMemberAtItsAddressKeepsItsOwn()
        {
            await Start();
            var now = 7_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            var hash = new string('d', 64);
            BtcReportSignatures.NotePlanned(hash);

            // Every post from a fresh /64 of one /48, each well inside its own source budget.
            for (var i = 0; i < BtcReportSignatureBudget.ChecksAMinuteFromOthers; i++)
                Assert.Equal(BtcReportSignatures.NotValidReason, Handle(hash, Signers[0], i.ToString("x").PadLeft(64, 'e'), $"2001:db8:aaaa:{i:x}::1").Value<string>("Message"));
            var fresh = Handle(hash, Signers[0], "abcd".PadLeft(64, 'e'), "2001:db8:aaaa:ffff::1");
            Assert.Equal(BtcReportSignatures.NoBudgetReason, fresh.Value<string>("Message"));
            // A valid signature from an address no member is registered at waits for the next minute too.
            Assert.Equal(BtcReportSignatures.NoBudgetReason, Handle(hash, Signers[1], hash, "198.51.100.7").Value<string>("Message"));

            // The named member at the address it is registered at (10.0.0.1 in the registry) is still checked.
            var member = Handle(hash, Signers[1], hash, "10.0.0.1");
            Assert.True(member.Value<bool>("Success"), member.Value<string>("Message"));
            Assert.Single(BtcReportSignatures.For(hash, 0));

            now += 60_000;
            Assert.True(Handle(hash, Signers[2], hash, "198.51.100.7").Value<bool>("Success"));
        }

        /// <summary>The members' registered addresses are read from the registry once per tip, however many posts ask.</summary>
        [Fact]
        public async Task TheSignatureRoute_ReadsTheMembersAddressesOncePerTip()
        {
            await Start();
            var now = 11_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            var hash = new string('d', 64);
            BtcReportSignatures.NotePlanned(hash);
            var before = BtcReportSignatureBudget.RegistryReadsForTests;
            for (var i = 0; i < 200; i++)                                          // past every budget: refused, still asking
                Handle(hash, Signers[0], i.ToString("x").PadLeft(64, 'e'), $"2001:db8:bbbb:{i:x}::1");
            Assert.True(Handle(hash, Signers[1], hash, "10.0.0.1").Value<bool>("Success"));
            Assert.Equal(1, BtcReportSignatureBudget.RegistryReadsForTests - before);
        }

        /// <summary>
        /// An epoch's signer set is read from the database once per tip, however many signatures are posted to the route,
        /// refused ones included: the stored record also holds the members' endorsements, and reading it for every post
        /// cost far more than refusing the post.
        /// </summary>
        [Fact]
        public async Task TheSignatureRoute_ReadsAnEpochsSignerSetOncePerTip()
        {
            await Start();
            var priorLibrary = Globals.FrostFFIAvailable;
            Globals.FrostFFIAvailable = true;
            try
            {
                var hash = new string('d', 64);
                BtcReportSignatures.NotePlanned(hash);
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var client = server.CreateClient();
                async Task<JObject> Post(V signer, string reportHash)
                {
                    var body = JsonConvert.SerializeObject(new BtcReportSignatureMessage
                    {
                        ReportHash = reportHash, SignerEpoch = 0, ValidatorAddress = signer.Address,
                        Signature = SignatureService.CreateSignature(BtcReport.SigningMessage(reportHash), signer.Key, signer.Pub),
                    });
                    var answer = await client.PostAsync("/frost/btcreport/signature", new StringContent(body, Encoding.UTF8, "application/json"));
                    Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                    return JObject.Parse(await answer.Content.ReadAsStringAsync());
                }

                var stranger = NewKey();
                var before = BtcReportSignatures.SignerSetReadsForTests;
                for (var i = 0; i < 100; i++)
                {
                    // Well-formed signatures of an address outside the set, for the planned report and for others.
                    var refused = await Post(stranger, i % 2 == 0 ? hash : i.ToString("x").PadLeft(64, 'e'));
                    Assert.False(refused.Value<bool>("Success"));
                    Assert.Contains("is not a signer", refused.Value<string>("Message"));
                }
                var member = await Post(Signers[1], hash);
                Assert.True(member.Value<bool>("Success"), member.Value<string>("Message"));
                Assert.Equal(1, BtcReportSignatures.SignerSetReadsForTests - before);

                // The next block is another tip: the set is read for it once more, and no more than that.
                await Apply(Tip + 1);
                Assert.True((await Post(Signers[2], hash)).Value<bool>("Success"));
                Assert.False((await Post(stranger, hash)).Value<bool>("Success"));
                Assert.Equal(2, BtcReportSignatures.SignerSetReadsForTests - before);
            }
            finally { Globals.FrostFFIAvailable = priorLibrary; }
        }

        /// <summary>Signatures handed in at the same moment for one epoch at one tip wait for one read of its signer set.</summary>
        [Fact]
        public async Task SignaturesHandedInAtOnce_ReadTheSignerSetOnce()
        {
            await Start();
            // A set whose record is long to read, as one with its members' endorsements is.
            var row = BtcAttestStore.SignerSet(0)!;
            row.Endorsements = Enumerable.Range(0, 400).ToDictionary(i => "xEndorser" + i, _ => Enumerable.Range(0, 4)
                .Select(j => new ReportEndorsementEntry { ReportHash = new string((char)('a' + j), 64), Signature = new string('s', 140), AtVfxHeight = Tip }).ToList());
            BtcAttestStore.SaveSignerSet(row);
            var stranger = NewKey();
            var hash = new string('d', 64);
            BtcReportSignatures.NotePlanned(hash);
            var signature = SignatureService.CreateSignature(BtcReport.SigningMessage(hash), stranger.Key, stranger.Pub);
            var tip = Tip;

            const int rounds = 20, callers = 16;
            var before = BtcReportSignatures.SignerSetReadsForTests;
            var refused = 0;
            for (var round = 0; round < rounds; round++)
            {
                BtcReportSignatures.ForgetSignerSets();
                using var together = new Barrier(callers);
                var threads = Enumerable.Range(0, callers).Select(_ => new Thread(() =>
                {
                    together.SignalAndWait();
                    if (BtcReportSignatures.Accept(hash, 0, stranger.Address, signature, tip).Why.Contains("is not a signer")) Interlocked.Increment(ref refused);
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());
            }
            Assert.Equal(rounds * callers, refused);
            Assert.Equal(rounds, BtcReportSignatures.SignerSetReadsForTests - before);
        }

        /// <summary>
        /// The signer set kept for a tip is the stored one: when the record is written, removed, taken back with a block's
        /// writes or copied back from a snapshot, the next signature is judged by the record as it then is.
        /// </summary>
        [Fact]
        public async Task ASignerSetThatChanges_IsReadAgain_HoweverItChanged()
        {
            await Start();
            var joins = NewKey();
            string Sig(V v, string h) => SignatureService.CreateSignature(BtcReport.SigningMessage(h), v.Key, v.Pub);
            var n = 0;
            (bool Ok, string Why) Hand(V signer)
            {
                var hash = (n++).ToString("x").PadLeft(64, 'a');
                BtcReportSignatures.NotePlanned(hash);
                return BtcReportSignatures.Accept(hash, 0, signer.Address, Sig(signer, hash), Tip);
            }
            AttestationSignerSetRow With(bool joined)
            {
                var row = BtcAttestStore.SignerSet(0)!;
                row.Addresses = Signers.Select(s => s.Address).Concat(joined ? new[] { joins.Address } : Array.Empty<string>()).ToList();
                return row;
            }

            Assert.True(Hand(Signers[0]).Ok);
            Assert.Contains("is not a signer", Hand(joins).Why);

            // Written: the set now holds the address.
            BtcAttestStore.SaveSignerSet(With(joined: true));
            Assert.True(Hand(joins).Ok);

            // Written in a block's writes that are then taken back.
            BtcAttestStore.SaveSignerSet(With(joined: false));
            Assert.Contains("is not a signer", Hand(joins).Why);
            BtcAttestStore.Db.BeginTrans();
            BtcAttestStore.SaveSignerSet(With(joined: true));
            Assert.True(Hand(joins).Ok);
            DbContext.Rollback("test", "a block's writes taken back");
            Assert.Contains("is not a signer", Hand(joins).Why);

            // Removed with the rest of the layer's tables: nobody is a signer while no set is stored.
            BtcAttestStore.SaveSignerSet(With(joined: true));
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().First(x => x.Height == Tip);
            Assert.True(Hand(Signers[1]).Ok);
            VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
            Assert.Contains("is not a signer", Hand(Signers[1]).Why);
            Assert.Contains("is not a signer", Hand(joins).Why);

            // Copied back from a snapshot: the set is the snapshot's.
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Assert.True(Hand(Signers[1]).Ok);
            Assert.True(Hand(joins).Ok);
        }

        /// <summary>A member's own budget is its alone: another member's address posting under its name takes the shared one.</summary>
        [Fact]
        public async Task TheSignatureRoute_AMembersBudget_IsTakenOnlyFromTheAddressItIsRegisteredAt()
        {
            await Start();
            var now = 9_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            BtcReportSignatureBudget.RegisteredIpForTests = (member, _) => member == Signers[0].Address ? "10.0.0.1" : member == Signers[1].Address ? "10.0.0.2" : null;
            try
            {
                var hash = new string('d', 64);
                BtcReportSignatures.NotePlanned(hash);
                // Junk under Signers[0]'s name from its own address spends its own budget only.
                for (var i = 0; i < BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                    Assert.Equal(BtcReportSignatures.NotValidReason, Handle(hash, Signers[0], i.ToString("x").PadLeft(64, 'e'), "10.0.0.1").Value<string>("Message"));
                Assert.Equal(BtcReportSignatures.NoBudgetReason, Handle(hash, Signers[0], hash, "10.0.0.1").Value<string>("Message"));
                // Signers[1] at its own address is untouched by that.
                Assert.True(Handle(hash, Signers[1], hash, "10.0.0.2").Value<bool>("Success"));
                // Signers[0]'s real signature posted from Signers[1]'s address is budgeted as any other caller's, and taken.
                Assert.True(Handle(hash, Signers[0], hash, "10.0.0.2").Value<bool>("Success"));
                Assert.Equal(2, BtcReportSignatures.For(hash, 0).Count);
            }
            finally { BtcReportSignatureBudget.RegisteredIpForTests = null; }
        }

        /// <summary>
        /// When the budget tracks as many sources as it holds, only sources whose minute is over make room: a new source
        /// never resets a source still inside its minute, and is refused until room is made.
        /// </summary>
        [Fact]
        public void TheSignatureBudget_AtCapacity_NeverResetsASourceInsideItsMinute()
        {
            var priorMax = BtcReportSignatureBudget.MaxSources;
            var now = 5_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            BtcReportSignatureBudget.MaxSources = 3;
            try
            {
                for (var i = 0; i < BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                    Assert.True(BtcReportSignatureBudget.TryTake("spent"));
                Assert.False(BtcReportSignatureBudget.TryTake("spent"));
                Assert.True(BtcReportSignatureBudget.TryTake("b"));
                now += 30_000;
                Assert.True(BtcReportSignatureBudget.TryTake("c"));

                Assert.False(BtcReportSignatureBudget.TryTake("new"));   // full, and every minute still running
                Assert.False(BtcReportSignatureBudget.TryTake("spent")); // not reset by the attempt

                now += 30_000; // "spent" and "b" have had their minute; "c" has not
                Assert.True(BtcReportSignatureBudget.TryTake("new"));
                Assert.True(BtcReportSignatureBudget.TryTake("spent"));  // a new minute of its own
                Assert.True(BtcReportSignatureBudget.TryTake("c"));
            }
            finally { BtcReportSignatureBudget.MaxSources = priorMax; }
        }

        /// <summary>
        /// Members' budgets are kept apart from the sources' table: with every source slot taken by callers still inside
        /// their minute, a member at its registered address is still checked, and a new source is still refused.
        /// </summary>
        [Fact]
        public async Task TheSignatureRoute_SourcesFillingTheirTable_NeverRefuseAMemberAtItsAddress()
        {
            await Start();
            var priorMax = BtcReportSignatureBudget.MaxSources;
            var now = 13_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            BtcReportSignatureBudget.RegisteredIpForTests = (member, _) => member == Signers[1].Address ? "10.0.0.2" : null;
            BtcReportSignatureBudget.MaxSources = 4;
            try
            {
                var hash = new string('d', 64);
                BtcReportSignatures.NotePlanned(hash);
                // Junk from three fresh /64s: three sources and the shared budget fill the table.
                for (var i = 0; i < 3; i++)
                    Assert.Equal(BtcReportSignatures.NotValidReason, Handle(hash, Signers[0], i.ToString("x").PadLeft(64, 'e'), $"2001:db8:cccc:{i:x}::1").Value<string>("Message"));
                Assert.Equal(BtcReportSignatures.NoBudgetReason, Handle(hash, Signers[0], "abcd".PadLeft(64, 'e'), "2001:db8:cccc:ff::1").Value<string>("Message"));

                var member = Handle(hash, Signers[1], hash, "10.0.0.2");
                Assert.True(member.Value<bool>("Success"), member.Value<string>("Message"));
                Assert.Single(BtcReportSignatures.For(hash, 0));
            }
            finally
            {
                BtcReportSignatureBudget.MaxSources = priorMax;
                BtcReportSignatureBudget.RegisteredIpForTests = null;
            }
        }

        /// <summary>A member's own budget still ends at its per-minute count and starts again the next minute.</summary>
        [Fact]
        public void TheSignatureBudget_AMembersOwnBudget_IsBoundedAMinute()
        {
            var now = 15_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            BtcReportSignatureBudget.RegisteredIpForTests = (member, _) => member == Signers[1].Address ? "10.0.0.2" : null;
            try
            {
                var at = IPAddress.Parse("10.0.0.2");
                for (var i = 0; i < BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                    Assert.True(BtcReportSignatureBudget.TryTakeFor(Signers[1].Address, at, 1));
                Assert.False(BtcReportSignatureBudget.TryTakeFor(Signers[1].Address, at, 1));
                now += 60_000;
                Assert.True(BtcReportSignatureBudget.TryTakeFor(Signers[1].Address, at, 1));
            }
            finally { BtcReportSignatureBudget.RegisteredIpForTests = null; }
        }

        /// <summary>
        /// A member's answer is read up to its first invalid signature, and a member whose answers carry invalid ones
        /// is no longer read that epoch: every honest signer asks a member that never signs, in every round.
        /// </summary>
        [Fact]
        public async Task AMemberAnsweringWithInvalidSignatures_IsNoLongerRead()
        {
            await Start();
            var hash = new string('a', 64);
            BtcReportSignatures.NotePlanned(hash);
            string Sig(V v, string h) => SignatureService.CreateSignature(BtcReport.SigningMessage(h), v.Key, v.Pub);
            BtcReportSignature Entry(V v, string h) => new() { ValidatorAddress = v.Address, Signature = Sig(v, h) };
            var members = new HashSet<string>(Signers.Select(v => v.Address), StringComparer.Ordinal);
            var other = new string('b', 64);
            var junkAnswerer = Signers[3].Address;

            // Junk first: the rest of the answer is not read.
            Assert.Equal(0, BtcReportService.TakeAnswer(hash, 0, junkAnswerer, new List<BtcReportSignature> { Entry(Signers[0], other), Entry(Signers[1], hash) }, members, Tip));
            Assert.Empty(BtcReportSignatures.For(hash, 0));
            for (var i = 1; i < BtcReportSignatures.MaxJunkAnswersPerMemberAnEpoch; i++)
                BtcReportService.TakeAnswer(hash, 0, junkAnswerer, new List<BtcReportSignature> { Entry(Signers[i % 3], i.ToString("x").PadLeft(64, 'c')) }, members, Tip);
            Assert.False(BtcReportSignatures.ReadsAnswersFrom(0, junkAnswerer));
            // Not read again this epoch, even with good signatures.
            Assert.Equal(0, BtcReportService.TakeAnswer(hash, 0, junkAnswerer, new List<BtcReportSignature> { Entry(Signers[1], hash) }, members, Tip));
            Assert.Empty(BtcReportSignatures.For(hash, 0));
            Assert.True(BtcReportSignatures.ReadsAnswersFrom(1, junkAnswerer));

            // An honest member's answer is read whole.
            Assert.Equal(2, BtcReportService.TakeAnswer(hash, 0, Signers[2].Address, new List<BtcReportSignature> { Entry(Signers[1], hash), Entry(Signers[2], hash) }, members, Tip));
            Assert.Equal(2, BtcReportSignatures.For(hash, 0).Count);
        }

        /// <summary>A report with an empty signature entry is refused by the parser, not thrown from its canonical form's sort.</summary>
        [Fact]
        public void AReportWithAnEmptyEntry_IsRefused_NotThrown()
        {
            var json = new BtcReport { Scope = BtcReport.ScopeAll, Signatures = new List<BtcReportSignature>() }.ToCanonicalJson();
            Assert.Contains("\"Signatures\":[]", json);
            Assert.False(BtcReport.TryParse(json.Replace("\"Signatures\":[]", "\"Signatures\":[null]"), out var report, out var why));
            Assert.Null(report);
            Assert.Contains("empty entry", why);
        }

        /// <summary>
        /// A signer could answer a signature request with thousands of entries naming signers this node already holds,
        /// each checked again at the cost of a signature verification (and with gigabytes, read whole). A held signer's
        /// copy is not checked again, and an answer is read only as far as one holding every member goes (fourth
        /// review, round 2).
        /// </summary>
        [Fact]
        public async Task ASignatureAlreadyHeld_IsNotCheckedAgain()
        {
            await Start();
            var hash = new string('e', 64);
            BtcReportSignatures.NotePlanned(hash);
            var good = SignatureService.CreateSignature(BtcReport.SigningMessage(hash), Signers[0].Key, Signers[0].Pub);
            Assert.True(BtcReportSignatures.Accept(hash, 0, Signers[0].Address, good, Tip).Ok);
            var otherHash = SignatureService.CreateSignature(BtcReport.SigningMessage(new string('f', 64)), Signers[0].Key, Signers[0].Pub);
            var (ok, why) = BtcReportSignatures.Accept(hash, 0, Signers[0].Address, otherHash, Tip);
            Assert.True(ok);
            Assert.Equal("held", why);
            Assert.Equal(good, Assert.Single(BtcReportSignatures.For(hash, 0)).Signature);
            // Another signer's bad signature is still checked and refused.
            Assert.False(BtcReportSignatures.Accept(hash, 0, Signers[1].Address, "not a signature at all", Tip).Ok);
            Assert.Equal(4096 + 200 * 1024, BtcReportService.MaxAnswerBytes(200));
        }

        [Fact]
        public async Task ASignature_IsKeptOnlyWhenValid_AndFromASignerOfItsEpoch()
        {
            await Start();
            var hash = new string('a', 64);
            BtcReportSignatures.NotePlanned(hash);
            string Sig(V v, string h) => SignatureService.CreateSignature(BtcReport.SigningMessage(h), v.Key, v.Pub);

            Assert.True(BtcReportSignatures.Accept(hash, 0, Signers[1].Address, Sig(Signers[1], hash), Tip).Ok);
            Assert.True(BtcReportSignatures.Accept(hash, 0, Signers[0].Address, Sig(Signers[0], hash), Tip).Ok);
            Assert.True(BtcReportSignatures.Accept(hash, 0, Signers[0].Address, Sig(Signers[0], hash), Tip).Ok); // again: no harm
            var held = BtcReportSignatures.For(hash, 0);
            Assert.Equal(new[] { Signers[0].Address, Signers[1].Address }.OrderBy(a => a, StringComparer.Ordinal), held.Select(s => s.ValidatorAddress));

            var stranger = NewKey();
            Assert.Contains("is not a signer", BtcReportSignatures.Accept(hash, 0, stranger.Address, Sig(stranger, hash), Tip).Why);
            Assert.Contains("is not a signer", BtcReportSignatures.Accept(hash, 0, Unfunded.Address, Sig(Unfunded, hash), Tip).Why);
            Assert.Contains("not valid", BtcReportSignatures.Accept(hash, 0, Signers[2].Address, Sig(Signers[3], hash), Tip).Why);
            Assert.Contains("not valid", BtcReportSignatures.Accept(hash, 0, Signers[2].Address, Sig(Signers[2], new string('b', 64)), Tip).Why);
            Assert.Contains("not a report hash", BtcReportSignatures.Accept("xyz", 0, Signers[2].Address, Sig(Signers[2], hash), Tip).Why);
            Assert.Contains("not a report hash", BtcReportSignatures.Accept(hash.ToUpperInvariant(), 0, Signers[2].Address, Sig(Signers[2], hash), Tip).Why);
            Assert.Contains("is not the current epoch", BtcReportSignatures.Accept(hash, 3, Signers[2].Address, Sig(Signers[2], hash), Tip).Why);
            Assert.Equal(2, BtcReportSignatures.For(hash, 0).Count);
        }

        [Fact]
        public async Task TheSignatureRoute_SentSignaturesThatCannotBeRead_AddsOnlySoManyLinesToTheErrorLog()
        {
            await Start();
            var clock = VerifiedXCore.Utilities.LogFile.Clock;
            VerifiedXCore.Utilities.LogFile.Clock = () => 30 * 60_000; // one minute, however long the test takes
            try
            {
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                var client = server.CreateClient();
                var hash = new string('e', 64);
                BtcReportSignatures.NotePlanned(hash);
                // A listed signer's address with a signature whose key half is not Base58: the verifier would throw and log,
                // but it is not in the one spelling a signer writes, so it is refused before the verifier.
                var body = JsonConvert.SerializeObject(new BtcReportSignatureMessage
                {
                    ReportHash = hash, SignerEpoch = 0, ValidatorAddress = Signers[0].Address, Signature = "AAAA.0OIl",
                });
                var sent = 3 * VerifiedXCore.Utilities.LogFile.MaxLinesPerSourceAMinute;
                for (var i = 0; i < sent; i++)
                {
                    var r = await client.PostAsync("/frost/btcreport/signature", new StringContent(body, Encoding.UTF8, "application/json"));
                    Assert.Equal(HttpStatusCode.OK, r.StatusCode);
                }
                // The log is written behind the request: give a line that should not be there a moment to appear.
                await Task.Delay(500);
                var lines = Directory.EnumerateFiles(Globals.CustomPath!, "errorlog.txt", SearchOption.AllDirectories)
                    .SelectMany(f => { using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var t = new StreamReader(s); return t.ReadToEnd().Split('\n'); })
                    .Where(l => l.Contains("[SignatureService.VerifySignature]")).ToArray();

                Assert.DoesNotContain(lines, l => l.Contains("Error with sig verify"));
            }
            finally { VerifiedXCore.Utilities.LogFile.Clock = clock; }
        }

        [Fact]
        public async Task TheSignatureRoute_KeepsAValidSignature_AndAnswersWithTheOnesHeld()
        {
            await Start();
            var hash = new string('d', 64);
            BtcReportSignatures.NotePlanned(hash);
            BtcReportSignatureMessage From(V v, string h) => new()
            {
                ReportHash = h, SignerEpoch = 0, ValidatorAddress = v.Address,
                Signature = SignatureService.CreateSignature(BtcReport.SigningMessage(h), v.Key, v.Pub),
            };
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<(HttpStatusCode Code, JObject? Body)> Post(string body)
            {
                var r = await client.PostAsync("/frost/btcreport/signature", new StringContent(body, Encoding.UTF8, "application/json"));
                var text = await r.Content.ReadAsStringAsync();
                return (r.StatusCode, string.IsNullOrEmpty(text) ? null : JObject.Parse(text));
            }

            var first = await Post(JsonConvert.SerializeObject(From(Signers[0], hash)));
            Assert.Equal(HttpStatusCode.OK, first.Code);
            Assert.True(first.Body!.Value<bool>("Success"));
            Assert.Single(first.Body["Signatures"]!);

            // The second signer gets the first one's signature back with its own.
            var second = await Post(JsonConvert.SerializeObject(From(Signers[1], hash)));
            Assert.Equal(2, second.Body!["Signatures"]!.Count());

            // A stranger learns nothing and leaves nothing.
            var stranger = await Post(JsonConvert.SerializeObject(From(NewKey(), hash)));
            Assert.False(stranger.Body!.Value<bool>("Success"));
            Assert.Empty(stranger.Body["Signatures"]!);
            Assert.Equal(2, BtcReportSignatures.For(hash, 0).Count);

            Assert.Equal(HttpStatusCode.BadRequest, (await Post("not json")).Code);
            // Longer than the route takes: JSON, so it reaches the route; not JSON, it is refused before it.
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post("{\"a\":\"" + new string('x', 5000) + "\"}")).Code);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(new string('x', 5000))).Code);

            // The status route is for the operator at the machine.
            var status = await client.GetAsync("/frost/btcreport/status");
            Assert.True(status.StatusCode == HttpStatusCode.OK || status.StatusCode == HttpStatusCode.Forbidden);
        }

        [Fact]
        public async Task BeforeTheRecordingHeight_AValidatorFollowsBitcoin_AndSignsNothing()
        {
            _btc.MineEmpty(5);
            Globals.ValidatorAddress = Signers[0].Address;
            await BtcReportService.StepAsync(new View(_btc), NoNetwork, CancellationToken.None);
            var status = BtcReportService.Status;
            Assert.True(status.Running);
            Assert.Equal(_btc.Tip, status.BitcoinTipHeight);
            Assert.Equal(_btc.Header(_btc.Tip).Hash, status.BitcoinTipHash);
            Assert.Contains("starts at the recording height", status.Idle);
            Assert.Empty(status.Offered);
            Assert.Empty(ReportsInMempool());
        }
    }
}
