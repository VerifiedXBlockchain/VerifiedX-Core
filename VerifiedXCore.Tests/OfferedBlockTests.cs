using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using Answer = VerifiedXCore.Services.HeldClaimResolver.Answer;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A caster that signed a block offers it to the others, who may have been given a copy they refuse. Its producer wrote
    /// the block at will, so a caster takes only one that the others can read when it is written again, and keeps it exactly.
    /// </summary>
    [Collection("DbContextSequential")]
    public class OfferedBlockTests : ClusterGround
    {
        /// <summary>As long as a reader takes, and three times as long when it is written again.</summary>
        private static readonly string Grows = "x" + new string('\u0085', 32_700) + "x";
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;

        public override void Dispose()
        {
            Globals.HttpClientFactory = _priorFactory;
            base.Dispose();
        }

        private async Task<ClusterSetup> Stand(bool namesTheChain = false, bool asWritten = false)
        {
            var setup = await NewSetup(producers: 1, namesTheChain, asWritten: asWritten);
            var self = Casters[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = self.Address, PublicKey = self.Pub, PrivateKey = Secret(self), IsValidating = true });
            Globals.ValidatorAddress = self.Address;
            return setup;
        }

        /// <summary>A node that serves this text as its block, asked by the fetch from a producer or the one from a caster.</summary>
        private sealed class Serves : HttpMessageHandler, IHttpClientFactory
        {
            private readonly string _block;
            public Serves(string block) => _block = block;
            public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath.Contains("GetWalletVersion") ? "999.0.0" : _block, Encoding.UTF8) });
        }

        /// <summary>The block as this node takes it from the producer, and from another caster; null where it does not.</summary>
        private async Task<List<VfxBlock?>> Taken(string served, bool read = true)
        {
            Assert.Equal(read, ProofUtility.ServedBlockRefusal(served) == null);   // a caster reads the text as it is served
            Globals.HttpClientFactory = new Serves(served);
            return new()
            {
                (await ProofUtility.VerifyValAvailability(ClusterSetup.ProducerIp(0), Producers[0].Address, Tip + 1)).Item2,
                await CasterBlockFetch.TryFetchBlockAsync(new Peers { PeerIP = ClusterSetup.CasterIp(1), ValidatorAddress = Casters[1].Address }, Tip + 1, Producers[0].Address),
            };
        }

        /// <summary>This caster signs the block, restarts, and gives it to a caster that asks.</summary>
        private static VfxBlock? OfferedAgain(VfxBlock block, string what)
        {
            DbContext.DB_Config.DropCollection("rsrv_attestation_signed");   // nothing signed at the height yet
            AttestationGuard.UseDatabaseStoreForTests();
            Assert.True(ConsensusMessageFormatter.NamesTheChainAt(block.Height) ? AttestationGuard.SignFor(block, out _) != null : AttestationGuard.TryClaim(block), what);
            AttestationGuard.ForgetMemoryForTests();
            var text = Encoding.UTF8.GetString(HeldClaimResolver.OwnText(Tip + 1));
            Assert.True(BoundedJson.Refusal(text, BoundedJson.ValidatorApi, typeof(Answer)) is null, what);
            Assert.True(Encoding.UTF8.GetByteCount(text) <= NodeHttp.MaxBlockAnswerBytes, what);
            return JsonConvert.DeserializeObject<Answer>(text)!.Block;
        }

        private static void IsTheSame(VfxBlock block, VfxBlock? offered, string what)
        {
            Assert.True(HeldClaimResolver.Extends(offered, block.Hash, Tip + 1, Globals.LastBlock), what);
            Assert.True(ProofUtility.CopyFingerprint(block) == ProofUtility.CopyFingerprint(offered!), what);
        }

        /// <summary>The block signed by its producer as it now stands, and its text with the long characters as they are.</summary>
        private string Served(VfxBlock block)
        {
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producers[0].Key, Producers[0].Pub);
            return JsonConvert.SerializeObject(block).Replace("\\u0085", "\u0085");
        }

        /// <summary>The next block, of the reward alone (its hash is the merkle root), with something in every place that can hold a text.</summary>
        private VfxBlock Full(ClusterSetup setup, int number = 0)
        {
            var record = JsonConvert.DeserializeObject<CasterMembershipRecord>(setup.Record)!;
            var block = BlockBy(Producers[0], setup.StartedAt + 2 + number, new List<CasterMembershipRecord> { Next(record, Casters.Take(4), "Demotion", Casters[4].Address, Tip + 1) });
            block.MembershipRecord = record;
            block.ConsensusCertificate = new ConsensusCertificate { Attestations = { new CasterAttestation { Proof = new() { new AttestationWitness() } } } };
            return block;
        }

        /// <summary>Every text in what <paramref name="holder"/> gives of a block, by its place in it.</summary>
        private static IEnumerable<(string Name, Func<object, object?> Holder, System.Reflection.PropertyInfo Text)> TextsOf(string name, object holder, Func<object, object?> from)
        {
            foreach (var p in holder.GetType().GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
            {
                if (p.PropertyType == typeof(string)) yield return (name + p.Name, from, p);
                else if (p.GetValue(holder) is { } value && (p.PropertyType.Assembly == typeof(VfxBlock).Assembly && !p.PropertyType.IsEnum || value is IList { Count: > 0 } list && list[0] is not string))
                    foreach (var text in value is IList items ? TextsOf(name + p.Name + ".", items[0]!, b => (p.GetValue(from(b)) as IList)![0]) : TextsOf(name + p.Name + ".", value, b => p.GetValue(from(b))))
                        yield return text;
            }
        }

        /// <summary>
        /// Every text of a block, its transactions, its records and its certificate is made as long as it may be served. The
        /// block is then either not taken at all, or signed and read again by the caster it is offered to.
        /// </summary>
        [Fact]
        public async Task WhateverTextIsLong_ABlockThatIsTaken_CanBeReadWhenItIsOffered()
        {
            var setup = await Stand();
            var (number, notTaken) = (0, new List<string>());
            foreach (var (name, holder, text) in TextsOf("", Full(setup), b => b).ToList())
            {
                number++;   // each its own block: an answer is given again as long as it is for the same one
                string With(string value)
                {
                    var block = Full(setup, number);
                    text.SetValue(holder(block), value);
                    return Served(block);
                }
                var served = With(Grows);
                if (ProofUtility.ServedBlockRefusal(served) != null) continue;   // nobody reads it as it is served
                var taken = await Taken(served);
                foreach (var block in taken.Where(b => b != null))
                    IsTheSame(block!, OfferedAgain(block!, name), name);
                // With a short text there the block is taken: it is the length that is refused.
                if (taken.All(b => b == null) && (await Taken(With("x"))).All(b => b != null)) notTaken.Add(name);
            }
            foreach (var name in new[] { "StateRoot", "AdjudicatorSignature", "ValidatorAnswer", "ConsensusCertificate.BlockHash", "Transactions.Hash", "Transactions.Signature", "MembershipRun.EpochHash" })
                Assert.Contains(name, notTaken);
        }

        /// <summary>
        /// A caster that asks for a block reads no more of an answer than a block and its certificate can be, and takes none it could not
        /// offer to the others; what a certificate holds is not measured there, as the casters make it again. An answer too long for either,
        /// by a text outside the block's hash, is no answer of that node: nothing is kept of it, and the block is taken from the next one
        /// that serves it.
        /// </summary>
        [Fact]
        public async Task AnAnswerTooLongForABlock_SaysNothingOfTheBlock_WhichTheNextNodeServes()
        {
            var setup = await Stand();
            var largest = Globals.MaxBlockSizeBytes;
            try
            {
                var number = 0;
                foreach (var (ofTheCertificate, set) in new (bool, Action<VfxBlock, string>)[]
                {
                    (false, (b, text) => b.Transactions[0].Signature = text), (false, (b, text) => b.StateRoot = text), (false, (b, text) => b.AdjudicatorSignature = text),
                    (false, (b, text) => b.VrfProof = text), (false, (b, text) => b.VrfMix = text),
                    (true, (b, text) => b.ConsensusCertificate!.BlockHash = text), (true, (b, text) => b.ConsensusCertificate!.WinnerAddress = text), (true, (b, text) => b.ConsensusCertificate!.PrevHash = text),
                    (true, (b, text) => b.ConsensusCertificate!.Attestations.Add(new CasterAttestation { CasterAddress = "x", Signature = text })),
                })
                    foreach (var length in new[] { 60_000, 70_000, 400_000 }) // read, and longer than a block; longer than one text may be; not read to its end
                    {
                        var block = BlockBy(Producers[0], setup.StartedAt + 2 + ++number, null);
                        block.ConsensusCertificate = new ConsensusCertificate();
                        var served = Served(block);
                        Globals.MaxBlockSizeBytes = served.Length + 1_000;
                        Assert.InRange(NodeHttp.MaxBlockAnswerBytes, 200_000, 400_000);
                        set(block, new string('t', length));
                        Assert.Equal(block.Hash, block.GetBlockHash());
                        var copies = await Taken(JsonConvert.SerializeObject(block), read: length == 60_000);
                        Assert.All(copies, b => Assert.Equal(ofTheCertificate && length == 60_000, b != null));
                        Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));

                        Assert.All(await Taken(served), b => Assert.Equal(block.Hash, b?.Hash));
                    }
            }
            finally { Globals.MaxBlockSizeBytes = largest; }
        }

        /// <summary>A block just within what is read as it is served, and past it when it is written again.</summary>
        [Theory]
        [InlineData('\u0085', false)]
        [InlineData('y', true)]
        public async Task ManyTextsThatAreTooLongTogether_AreNotTaken(char of, bool taken)
        {
            await Stand();
            var payment = Payment(Casters[1].Address);
            payment.Data = "x" + new string(of, 4_800) + "x";
            var served = Served(BlockBy(Producers[0], TimeUtil.GetTime(), null, Enumerable.Repeat(payment, 380).ToArray()));
            Assert.True(Encoding.UTF8.GetByteCount(served) < Globals.MaxBlockSizeBytes);
            Assert.All(await Taken(served), b => Assert.Equal(taken, b != null));
            if (taken) return;
            // Three times what was served is not first written out to see that.
            var block = JsonConvert.DeserializeObject<VfxBlock>(served)!;
            var before = GC.GetAllocatedBytesForCurrentThread();
            Assert.False(HeldClaimResolver.CanBeOffered(block));
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        }

        /// <summary>
        /// The largest block that is taken is still taken from a caster that checked it, filled in its transactions' heights and
        /// put an election's record on it, and still read when that caster offers it.
        /// </summary>
        [Theory]
        [InlineData(0, true)]
        [InlineData(1, false)]
        public async Task TheLargestBlock_IsTakenFromItsProducer_AndFromACasterThatSignedIt(int over, bool taken)
        {
            var setup = await Stand(namesTheChain: true);
            var block = LargestBlock(over);
            block.ConsensusCertificate = new ConsensusCertificate { BlockHash = new string('b', 10_000) };
            var copies = await Taken(JsonConvert.SerializeObject(block));
            Assert.All(copies, copy => Assert.Equal(taken, copy != null));
            if (!taken) return;
            var copy = copies[0]!;
            Assert.True(await BlockValidatorService.ValidateBlock(copy, false, false, validateOnly: true));
            Assert.All(copy.Transactions, tx => Assert.Equal(Tip + 1, tx.Height));
            copy.MembershipRecord = JsonConvert.DeserializeObject<CasterMembershipRecord>(setup.Record);

            var offered = OfferedAgain(copy, "largest");

            IsTheSame(copy, offered, "largest");
            Assert.True(HeldClaimResolver.CanBeOffered(offered!), "the next caster does not take it");
        }

        /// <summary>
        /// A block is stored with its own state root, which its producer may have left out. A caster that is behind takes the copy
        /// that was committed when the others took the one its producer served, at the size limit too.
        /// </summary>
        [Theory]
        [InlineData(0, false, false)]
        [InlineData(-61, false, false)]
        [InlineData(-62, true, false)]
        [InlineData(0, false, true)]
        [InlineData(-61, false, true)]
        [InlineData(-62, true, true)]
        public async Task ABlockWithoutItsStateRoot_IsTakenBeforeAndAfterItIsCommitted_OrByNobody(int over, bool taken, bool asWritten)
        {
            await Stand(asWritten: asWritten);
            var block = LargestBlock(over);
            block.Transactions.Last().Data += new string('y', block.StateRoot.Length - 2);   // what the state root made up; without one the block says "null"
            block.StateRoot = null!;
            for (var length = block.ValidatorSignature.Length; asWritten && (!block.HasItsRoot() || block.ValidatorSignature.Length != length);)
            {   // it is the block of that payment, and as long as it was
                block.Timestamp++;
                block.MerkleRoot = block.MerkleRootOf();
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, Producers[0].Key, Producers[0].Pub);
            }
            var served = JsonConvert.SerializeObject(block);
            block.SetTextsOutsideTheHash();   // as it is before a block is stored
            var committed = JsonConvert.SerializeObject(block);
            Assert.Equal(62, committed.Length - served.Length);

            Assert.All(await Taken(served), copy => Assert.Equal(taken, copy != null));
            Assert.All(await Taken(committed), copy => Assert.Equal(taken, copy != null));
        }

        /// <summary>A certificate its producer put on a block is measured with nobody's copy, so no caster offers the block with it.</summary>
        [Fact]
        public async Task ACertificateItsProducerPutOnABlock_IsNotOfferedWithTheBlock()
        {
            await Stand();
            var block = BlockBy(Producers[0], TimeUtil.GetTime());
            block.ConsensusCertificate = new ConsensusCertificate { BlockHash = new string('b', 60_000) };
            var copy = (await Taken(JsonConvert.SerializeObject(block)))[0]!;
            var offered = OfferedAgain(copy, "certificate");
            IsTheSame(copy, offered, "certificate");
            Assert.Null(offered!.ConsensusCertificate);
        }

        /// <summary>A transaction's hash covers how its amount is spelled, and a whole number is written with a decimal place.</summary>
        [Theory]
        [InlineData("2", false)]
        [InlineData("2.0", true)]
        [InlineData("2.50", true)]
        public async Task AnAmountThatIsWrittenAnotherWay_IsNotTaken(string amount, bool taken)
        {
            await Stand();
            var payment = Payment(Casters[1].Address, decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture));
            var served = Served(BlockBy(Producers[0], TimeUtil.GetTime(), null, payment));
            if (!amount.Contains('.')) served = served.Replace("\"Amount\":2.0,", "\"Amount\":2,");
            Assert.Contains($"\"Amount\":{amount},", served);
            foreach (var block in await Taken(served))
            {
                Assert.Equal(taken, block != null);
                if (block != null) IsTheSame(block, OfferedAgain(block, amount), amount);
            }
        }

        /// <summary>A space at the end of a text is part of the block, and of its hash: it is kept with the block that was signed.</summary>
        [Fact]
        public async Task ASignedBlock_IsKeptAsItWasSigned_WithTheSpacesInItsTexts()
        {
            await Stand();
            var reward = BlockBy(Producers[0], TimeUtil.GetTime());   // the reward alone: its hash is the merkle root
            reward.Transactions[0].Hash += " ";
            reward.ValidatorAnswer += "\t";
            var payment = Payment(Casters[1].Address);
            payment.Data = " text\n";
            foreach (var block in new[] { reward, BlockBy(Producers[0], TimeUtil.GetTime(), null, payment) })
                foreach (var copy in await Taken(Served(block)))
                {
                    var offered = OfferedAgain(copy!, "spaces");
                    IsTheSame(copy!, offered, "spaces");
                    Assert.Equal(JsonConvert.SerializeObject(block), JsonConvert.SerializeObject(offered));
                }
        }
    }
}
