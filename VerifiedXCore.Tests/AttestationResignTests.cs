using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A second block at a V2 height (rule D spec 1.6). The claim row keeps every block signed at the height with the text
    /// signed; a caster signs another block there only when its last claim was released, the new block is later, has the
    /// same parent and is judged by the same committee record, and at most four blocks were given up. The new text names
    /// every block given up, at its time, and carries the witnesses kept with them. A block given up is never signed again,
    /// and the fifth block at a height is the last. The committee is the chain's own record, as block validation reads it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class AttestationResignTests : MembershipChainTestBase
    {
        private readonly long _priorV2 = Globals.SlashableMessageV2Height;
        private readonly long _priorReleaseProof = Globals.ReleaseProofHeight;
        private CasterMembershipRecord _anchor = null!;

        public override void Dispose()
        {
            Globals.SlashableMessageV2Height = _priorV2;
            Globals.ReleaseProofHeight = _priorReleaseProof;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            AttestationGuard.ResetForTests();
            SigningRecord.ResetForTests();
            base.Dispose();
        }

        private V Self => Casters[0];

        /// <summary>The membership chain started, this node a member of its committee, and the V2 text from the next height.</summary>
        private async Task<VfxBlock> Ready()
        {
            await Start();
            var committee = Casters.Take(4).ToList();
            _anchor = Record(3, 50, "prev", committee, "Promotion", committee.Last().Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { _anchor })), false));

            AccountData.GetAccounts().InsertSafe(new Account { Address = Self.Address, PublicKey = Self.Pub, PrivateKey = Self.Key.secret.ToString("x"), IsValidating = true });
            Globals.ValidatorAddress = Self.Address;
            SigningRecord.ResetForTests();
            AttestationGuard.UseDatabaseStoreForTests();
            ConsensusMessageFormatter.UseGenesisForTests(new string('0', 64));
            Globals.SlashableMessageV2Height = Tip + 1;
            Globals.ReleaseProofHeight = long.MaxValue;
            return NextBlock(null, null);
        }

        /// <summary>Another block at the same height: made at <paramref name="time"/>, on <paramref name="prev"/> when given.</summary>
        private static VfxBlock Other(VfxBlock b, long time, string? prev = null, string answer = "")
        {
            var c = Relayed(b);
            c.Timestamp = time;
            if (prev != null) c.PrevHash = prev;
            c.ValidatorAnswer += answer;
            c.Hash = c.GetBlockHash();
            return c;
        }

        private AttestationGuard.SignedAttestation Signs(VfxBlock b)
        {
            var signed = AttestationGuard.SignFor(b, out var why);
            Assert.True(signed != null, why);
            Assert.True(SignatureService.VerifySignature(Self.Address, signed!.Text, signed.Signature));
            return signed;
        }

        private static string Refused(VfxBlock b)
        {
            Assert.Null(AttestationGuard.SignFor(b, out var why));
            return why;
        }

        private static AttestationV2Fields Fields(string text)
        {
            Assert.True(AttestationV2.TryParse(text, out var f));
            return f!;
        }

        /// <summary>
        /// The witnesses a claim's text carries are fixed when it is signed: releasing that claim later keeps its own
        /// witnesses beside it, for the next text, and never changes what is served with it.
        /// </summary>
        [Fact]
        public async Task AClaimsCarriedProof_IsFixedWhenSigned_AndItsReleaseWitnessesAreKeptApart()
        {
            var x = await Ready();
            var t = x.Timestamp;
            var first = Signs(x);
            Assert.Null(first.Proof);
            var againstX = new AttestationWitness { CasterAddress = Casters[1].Address, Text = "against x", Signature = "s1" };
            Assert.True(AttestationGuard.Release(x.Height, x.Hash, new[] { againstX }));
            Assert.Null(Signs(x).Proof);                       // X's own text still carries nothing: its release changes what it serves not at all

            var y = Other(x, t + 10);
            var second = Signs(y);
            Assert.Equal("against x", Assert.Single(second.Proof!).Text);
            var againstY = new AttestationWitness { CasterAddress = Casters[2].Address, Text = "against y", Signature = "s2" };
            Assert.True(AttestationGuard.Release(y.Height, y.Hash, new[] { againstY }));
            // Y's own text still carries what it was signed with.
            AttestationGuard.ForgetMemoryForTests();
            var z = Other(x, t + 20);
            var third = Signs(z);
            Assert.Equal(new[] { "against x", "against y" }, third.Proof!.Select(w => w.Text).OrderBy(s => s));
        }

        /// <summary>A claim released before its witnesses were in hand gets them when they come, so the next text can carry them.</summary>
        [Fact]
        public async Task AReleaseWithoutWitnesses_TakesThemLater()
        {
            var x = await Ready();
            Signs(x);
            Assert.True(AttestationGuard.Release(x.Height, x.Hash));
            var witness = new AttestationWitness { CasterAddress = Casters[1].Address, Text = "late", Signature = "s" };
            Assert.True(AttestationGuard.Release(x.Height, x.Hash, new[] { witness }));
            var second = Signs(Other(x, x.Timestamp + 10));
            Assert.Equal("late", Assert.Single(second.Proof!).Text);
        }

        /// <summary>
        /// After the chain epoch is raised at a height (a rollback that kept the signing record), the claims there were made
        /// under the old epoch: they do not hold the height, and the block is signed afresh naming the new epoch.
        /// </summary>
        [Fact]
        public async Task ClaimsFromAnEarlierChainEpoch_DoNotHoldTheHeight()
        {
            var prior = Globals.ChainEpochList;
            try
            {
                var x = await Ready();
                var first = Signs(x);
                Assert.EndsWith(":0", Fields(first.Text).Chain);
                Globals.ChainEpochList = ChainEpochs.Parse($"{x.Height}:1");

                var y = Other(x, x.Timestamp + 10);
                var fresh = Signs(y);
                Assert.EndsWith(":1", Fields(fresh.Text).Chain);
                Assert.Empty(Fields(fresh.Text).GaveUp);
                Assert.Equal(y.Hash, AttestationGuard.SignedAt(x.Height));
                AttestationGuard.ForgetMemoryForTests();
                Assert.Equal(fresh.Text, Signs(y).Text);
            }
            finally { Globals.ChainEpochList = prior; }
        }

        [Fact]
        public async Task ASecondBlock_IsSignedOnlyAfterTheFirstIsReleased_LaterOnTheSameParentAndCommittee_AndNamesIt()
        {
            var x = await Ready();
            var t = x.Timestamp;
            var first = Signs(x);
            Assert.Equal(_anchor.RecordHash.ToLowerInvariant(), Fields(first.Text).Committee);
            Assert.Empty(Fields(first.Text).GaveUp);
            Assert.Null(first.Proof);

            var y = Other(x, t + 10);
            Assert.Contains("already signed", Refused(y));                                          // not released

            // The witnesses that proved X can never be certified are kept with its claim (checking them is not the guard's).
            var witness = new AttestationWitness { CasterAddress = Casters[1].Address, Text = "a member's signed text", Signature = "its signature" };
            Assert.True(AttestationGuard.Release(x.Height, x.Hash, new[] { witness }));

            Assert.Contains("not later", Refused(Other(x, t, answer: "b")));                       // made at X's time
            Assert.Contains("not later", Refused(Other(x, t - 5)));                                 // made before it
            // Another parent: not on this node's tip, so refused before the re-sign rules (its committee depends on a parent
            // this node does not hold).
            Assert.Contains("nor on it", Refused(Other(x, t + 10, prev: new string('9', 64))));

            var second = Signs(y);
            var fields = Fields(second.Text);
            Assert.Equal((y.Hash, t + 10, Fields(first.Text).Committee), (fields.Block, fields.Time, fields.Committee));
            Assert.Equal(new[] { new GaveUpEntry(x.Hash, t) }, fields.GaveUp);
            var carried = Assert.Single(second.Proof!);
            Assert.Equal((witness.CasterAddress, witness.Text, witness.Signature), (carried.CasterAddress, carried.Text, carried.Signature));

            Assert.Contains("given up", Refused(x));                                               // never signed again
            Assert.Equal(y.Hash, AttestationGuard.SignedAt(x.Height));
            Assert.False(AttestationGuard.ReleasedAt(x.Height));

            // After a restart, both blocks are what the row says: the same bytes for Y, and X still given up.
            AttestationGuard.ForgetMemoryForTests();
            var again = Signs(y);
            Assert.Equal((second.Text, second.Signature), (again.Text, again.Signature));
            Assert.Contains("given up", Refused(x));
        }

        [Fact]
        public async Task TheFifthBlockAtAHeight_IsTheLast_AndIsNeverGivenUp()
        {
            var b0 = await Ready();
            var blocks = Enumerable.Range(0, 6).Select(i => i == 0 ? b0 : Other(b0, b0.Timestamp + i)).ToList();
            AttestationGuard.SignedAttestation? fifth = null;
            for (var i = 0; i < 5; i++)
            {
                fifth = Signs(blocks[i]);
                Assert.Equal(i, Fields(fifth.Text).GaveUp.Count);
                if (i < 4) Assert.True(AttestationGuard.Release(b0.Height, blocks[i].Hash));
            }
            var named = Fields(fifth!.Text).GaveUp;
            Assert.Equal(blocks.Take(4).Select(b => new GaveUpEntry(b.Hash, b.Timestamp)).OrderBy(e => e.Hash, StringComparer.Ordinal), named);

            Assert.False(AttestationGuard.Release(b0.Height, blocks[4].Hash));
            Assert.False(AttestationGuard.ReleasedAt(b0.Height));
            Assert.Contains("already signed", Refused(blocks[5]));
            var row = DbContext.DB_Config!.GetCollection<AttestationGuard.SignedHeight>("rsrv_attestation_signed").FindById(b0.Height);
            Assert.Equal(blocks.Take(5).Select(b => b.Hash), row.Claims!.Select(c => c.Hash));
            Assert.All(row.Claims!, c => Assert.False(string.IsNullOrEmpty(c.Signature)));
        }

        /// <summary>From the release-proof height a re-sign is made only with a proof its certificate would count (ReleaseProofTests): none, without one.</summary>
        [Fact]
        public async Task FromTheReleaseProofHeight_NoSecondBlockIsSignedWithoutAProof()
        {
            var x = await Ready();
            Globals.ReleaseProofHeight = x.Height;
            Signs(x);
            Assert.True(AttestationGuard.Release(x.Height, x.Hash));
            var y = Other(x, x.Timestamp + 10);
            Assert.Contains("release proof", Refused(y));

            Globals.ReleaseProofHeight = x.Height + 1;                                               // below it, allowed
            Assert.Single(Fields(Signs(y).Text).GaveUp);
        }
    }
}
