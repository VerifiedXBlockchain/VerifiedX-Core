using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Round 37: a caster signs a successor membership record only when every continuing member keeps its entry
    /// (PeerIP and PublicKey) exactly as in the head. A rotation adds or removes one member; the proposer copies everyone
    /// else from the head, so an honest rotation is still signed. Driven through CasterMembershipService's sign-request
    /// handlers, the ones the validator API's membership sign route calls.
    /// </summary>
    [Collection("DbContextSequential")]
    public class Round37_MembershipContinuingMemberTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly string _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly Account _a, _b, _c, _d;
        private readonly CasterMembershipRecord _head;

        public Round37_MembershipContinuingMemberTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"r37mem_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            CasterMembershipStore.InvalidateCache();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();

            _a = Wallet(); _b = Wallet(); _c = Wallet(); _d = Wallet();
            Globals.ValidatorAddress = _a.Address;
            var a = AccountData.GetAccounts().FindOne(x => x.Address == _a.Address);
            a.IsValidating = true;
            AccountData.GetAccounts().Update(a);

            _head = Record(5, 1000, "prev", "Promotion", _c.Address, Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            DbContext.DB_Config.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Insert(_head.RecordSeq, _head);
            CasterMembershipStore.InvalidateCache();
            // The successors below take effect at 1,100: a proposer at this tip builds that height.
            Globals.LastBlock = new Block { Height = 1_095 };

            // D is a validator this node knows and would promote: at 10.0.0.4, holding the caster balance, long seen.
            Globals.NetworkValidators.Clear();
            Globals.NetworkValidators[_d.Address] = new NetworkValidator { Address = _d.Address, IPAddress = "10.0.0.4", PublicKey = _d.PublicKey, FirstSeenAtHeight = 0, FirstSeenAt = 1 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _d.Address, Balance = CasterDiscoveryService.MinCasterBalance, Nonce = 0 });
        }

        public void Dispose()
        {
            Globals.NetworkValidators.TryRemove(_d.Address, out _);
            Globals.NetworkValidators.Clear();
            Globals.LastBlock = _priorLastBlock;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            Globals.ValidatorAddress = _priorValidatorAddress;
            CasterMembershipStore.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            CasterMembershipStore.InvalidateCache();
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Account Wallet()
        {
            var acct = AccountData.CreateNewAccount(skipSave: true)!;
            acct.IsValidating = false;
            AccountData.GetAccounts().Insert(acct);
            return acct;
        }

        private static CasterInfo Member(Account a, string ip) => new() { Address = a.Address, PeerIP = ip, PublicKey = a.PublicKey };

        private static CasterMembershipRecord Record(long seq, long effective, string prev, string change, string changed, params CasterInfo[] casters)
        {
            var r = new CasterMembershipRecord
            {
                RecordSeq = seq, EffectiveFromHeight = effective, PrevRecordHash = prev, ChangeType = change, ChangedAddress = changed,
                Casters = casters.OrderBy(c => c.Address, StringComparer.Ordinal).ToList(), Signatures = new List<RecordSignature>(),
            };
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            return r;
        }

        /// <summary>The successor that promotes D, with the continuing members as given.</summary>
        private CasterMembershipRecord PromoteD(params CasterInfo[] continuing) =>
            Record(_head.RecordSeq + 1, _head.EffectiveFromHeight + 100, _head.RecordHash, "Promotion", _d.Address,
                continuing.Append(Member(_d, "10.0.0.4")).ToArray());

        /// <summary>Asks this node (A) to sign, as a proposer does: member B has signed the candidate first.</summary>
        private Task<RecordSignature?> Sign(CasterMembershipRecord candidate)
        {
            if (candidate.Signatures.Count == 0)
                candidate.Signatures.Add(SignatureOf(_b, candidate));
            return SignAsIs(candidate);
        }

        private static Task<RecordSignature?> SignAsIs(CasterMembershipRecord candidate) =>
            CasterMembershipService.HandleSignRequestAsync(new MembershipSignRequest { Candidate = candidate, ProposerAddress = "xProposer" });

        private static RecordSignature SignatureOf(Account signer, CasterMembershipRecord candidate) => new()
        {
            SignerAddress = signer.Address,
            Signature = SignatureService.CreateSignature(CasterMembershipStore.CanonicalPayload(candidate), signer.GetPrivKey, signer.PublicKey),
        };

        /// <summary>
        /// A sign request is unauthenticated. A promotion is signed only when a member of the committee proposed it, that
        /// is, the record already carries a member's signature, as every proposer signs its record first: an outside
        /// validator asking for its own promotion took the seat ahead of the seat proposer's own candidate.
        /// </summary>
        [Fact]
        public async Task APromotionNoMemberProposed_IsNotSigned()
        {
            SeeD("10.0.0.4");
            var continuing = new[] { Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3") };
            // Asked for by the candidate itself: no signature, or only its own.
            Assert.Null(await SignAsIs(PromoteD(continuing)));
            var selfSigned = PromoteD(continuing);
            selfSigned.Signatures.Add(SignatureOf(_d, selfSigned));
            Assert.Null(await SignAsIs(selfSigned));
            // A member's signature that is not over this record does not count.
            var copied = PromoteD(continuing);
            copied.Signatures.Add(new RecordSignature { SignerAddress = _b.Address, Signature = SignatureOf(_b, _head).Signature });
            Assert.Null(await SignAsIs(copied));
            // Proposed by member B, who signed it first: signed.
            Assert.NotNull(await Sign(PromoteD(continuing)));
        }

        /// <summary>
        /// Anyone can post a record, or serve one in catch-up, and its signatures are checked under the lock every read of
        /// the committee waits for: a record listing one member thousands of times, each entry a junk signature, cost a
        /// verify per entry. A record listing a signer more than twice is refused before any is verified, so a record costs
        /// at most two verifies per signer. A signer still counts when one of its entries is valid.
        /// </summary>
        [Fact]
        public void ARecordListingASignerMoreThanTwice_IsRefusedUnread_AndOneValidEntryStillCounts()
        {
            var flood = PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            var junk = SignatureOf(_a, _head).Signature;                                      // a real signature, over another record
            flood.Signatures.AddRange(Enumerable.Range(0, 20_000).Select(_ => new RecordSignature { SignerAddress = _a.Address, Signature = junk }));
            flood.Signatures.Add(SignatureOf(_a, flood));
            flood.Signatures.Add(SignatureOf(_b, flood));

            var timer = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(CasterMembershipStore.TryAppend(flood, out var why));
            timer.Stop();
            Assert.Contains("more than 2 times", why);
            Assert.True(timer.ElapsedMilliseconds < 1_000, $"refusing it took {timer.ElapsedMilliseconds} ms");

            // A signer's bad entry ahead of its valid one: it counts, as it always did.
            var mixed = PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            mixed.Signatures.Add(new RecordSignature { SignerAddress = _a.Address, Signature = junk });
            mixed.Signatures.Add(SignatureOf(_a, mixed));
            mixed.Signatures.Add(SignatureOf(_b, mixed));
            Assert.True(CasterMembershipStore.ValidateSuccessor(_head, mixed, out why), why);
        }

        /// <summary>
        /// The same holds for a record a peer serves in catch-up, with many different signatures naming one member: it is
        /// refused before any is verified, and reads of the committee are not held up meanwhile.
        /// </summary>
        [Fact]
        public async Task ARecordServedInCatchUp_ListingASignerManyTimes_DoesNotHoldUpTheCommittee()
        {
            var served = PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            served.Signatures.AddRange(Enumerable.Range(0, 3_000).Select(i => new RecordSignature
            {
                SignerAddress = _a.Address, Signature = SignatureService.CreateSignature($"not this record {i}", _a.GetPrivKey, _a.PublicKey),
            }));
            served.Signatures.Add(SignatureOf(_a, served));
            served.Signatures.Add(SignatureOf(_b, served));
            SeeD("10.0.0.4");

            var judging = Task.Run(() => CasterMembershipStore.TryAppendChain(new List<CasterMembershipRecord> { served }, out var refusal) == 0 ? refusal : null);
            await Task.Delay(20);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            CasterMembershipStore.InvalidateCache();
            Assert.NotNull(CasterMembershipStore.GetCurrent());                            // a read of the committee
            timer.Stop();
            Assert.True(timer.ElapsedMilliseconds < 500, $"reading the committee waited {timer.ElapsedMilliseconds} ms");
            Assert.Contains("more than 2 times", await judging);
            CasterMembershipStore.InvalidateCache();
            Assert.Equal(_head.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>
        /// C-012 (encoding): the signed payload joins fields with '|'. A record that folds the first member's fields into
        /// its ChangedAddress and lists one member fewer has the same bytes, so the signatures on the honest record were
        /// valid on it too, and it could install a committee nobody signed. A field holding '|' is refused at validation
        /// (every append and catch-up), and an honest record is unchanged.
        /// </summary>
        [Fact]
        public void ARecordWithTheSameBytesButOtherFields_IsRefused()
        {
            var honest = PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            var payload = CasterMembershipStore.CanonicalPayload(honest);
            foreach (var signer in new[] { _a, _b })
                honest.Signatures.Add(new RecordSignature { SignerAddress = signer.Address, Signature = SignatureService.CreateSignature(payload, signer.GetPrivKey, signer.PublicKey) });
            Assert.True(CasterMembershipStore.ValidateSuccessor(_head, honest, out var why), why);

            var first = honest.Casters[0];
            var forged = new CasterMembershipRecord
            {
                RecordSeq = honest.RecordSeq, EffectiveFromHeight = honest.EffectiveFromHeight, PrevRecordHash = honest.PrevRecordHash,
                ChangeType = honest.ChangeType, ChangedAddress = $"{honest.ChangedAddress}|{first.Address}|{first.PeerIP}|{first.PublicKey}",
                Casters = honest.Casters.Skip(1).ToList(), Signatures = honest.Signatures,
            };
            forged.RecordHash = CasterMembershipStore.ComputeRecordHash(forged);
            Assert.Equal(payload, CasterMembershipStore.CanonicalPayload(forged));                  // the same bytes, other fields
            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, forged, out why));
            Assert.Contains("payload separator", why);
        }

        [Fact]
        public async Task ARotationThatChangesAnotherMembersPeerIp_IsNotSigned()
        {
            Assert.Null(await Sign(PromoteD(Member(_a, "10.0.0.1"), Member(_b, "203.0.113.9"), Member(_c, "10.0.0.3"))));
        }

        [Fact]
        public async Task ARotationThatChangesAnotherMembersPublicKey_IsNotSigned()
        {
            var b = Member(_b, "10.0.0.2");
            b.PublicKey = _d.PublicKey;
            Assert.Null(await Sign(PromoteD(Member(_a, "10.0.0.1"), b, Member(_c, "10.0.0.3"))));
        }

        [Fact]
        public async Task AnHonestPromotion_IsSigned()
        {
            SeeD("10.0.0.4");
            var sig = await Sign(PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3")));
            Assert.NotNull(sig);
            Assert.Equal(_a.Address, sig!.SignerAddress);
        }

        /// <summary>This node's view of D, the validator being promoted (NetworkValidators, where the proposer reads it too).</summary>
        private void SeeD(string ip, string? publicKey = null) =>
            Globals.NetworkValidators[_d.Address] = new NetworkValidator { Address = _d.Address, IPAddress = "::ffff:" + ip, PublicKey = publicKey ?? _d.PublicKey };

        /// <summary>
        /// C-012: the promoted member's PeerIP is where it is probed, and it is demoted on that address's silence. A record
        /// naming another address for it - proposed so, or as a lower-hash sibling of the honest one - was signed, as was
        /// one naming another key. A signer now signs a promotion only for the entry it sees for that validator itself.
        /// </summary>
        [Fact]
        public async Task APromotionNamingAnotherAddressOrKeyForTheNewMember_IsNotSigned()
        {
            var continuing = new[] { Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3") };
            try
            {
                Globals.NetworkValidators.TryRemove(_d.Address, out _);
                Assert.Null(await Sign(PromoteD(continuing)));                       // a validator this node does not know

                SeeD("198.51.100.7");
                Assert.Null(await Sign(PromoteD(continuing)));                       // the record says 10.0.0.4

                SeeD("10.0.0.4", publicKey: _c.PublicKey);
                Assert.Null(await Sign(PromoteD(continuing)));                       // another key

                SeeD("10.0.0.4");
                Assert.NotNull(await Sign(PromoteD(continuing)));                    // as this node sees it
            }
            finally { Globals.NetworkValidators.TryRemove(_d.Address, out _); }
        }

        [Fact]
        public async Task APromotionOfAnAddressThisNodeDoesNotKnowAsAValidator_IsNotSigned()
        {
            Globals.NetworkValidators.Clear();
            Assert.Null(await Sign(PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"))));
        }

        [Fact]
        public async Task APromotionOfAValidatorWithoutTheCasterBalance_IsNotSigned()
        {
            var state = StateData.GetAccountStateTrei().FindOne(x => x.Key == _d.Address);
            state.Balance = CasterDiscoveryService.MinCasterBalance - 1;
            StateData.GetAccountStateTrei().UpdateSafe(state);
            Assert.Null(await Sign(PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"))));
        }

        [Fact]
        public async Task APromotionOfAValidatorFirstSeenJustNow_IsNotSigned()
        {
            Globals.NetworkValidators[_d.Address].FirstSeenAtHeight = Globals.LastBlock?.Height > 0 ? Globals.LastBlock.Height : 1;
            Globals.NetworkValidators[_d.Address].FirstSeenAt = VerifiedXCore.Utilities.TimeUtil.GetTime();
            Assert.Null(await Sign(PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"))));
        }

        [Fact]
        public async Task APromotionSeatingAValidatorAtAnotherIpOrUnderAnotherKey_IsNotSigned()
        {
            var continuing = new[] { Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3") };
            var otherIp = Record(_head.RecordSeq + 1, _head.EffectiveFromHeight + 100, _head.RecordHash, "Promotion", _d.Address,
                continuing.Append(Member(_d, "203.0.113.9")).ToArray());
            Assert.Null(await Sign(otherIp));

            var otherKey = Member(_d, "10.0.0.4");
            otherKey.PublicKey = _b.PublicKey;
            var withOtherKey = Record(_head.RecordSeq + 1, _head.EffectiveFromHeight + 100, _head.RecordHash, "Promotion", _d.Address,
                continuing.Append(otherKey).ToArray());
            Assert.Null(await Sign(withOtherKey));
        }

        [Fact]
        public async Task ARotationTakingEffectFarBeyondOurTip_IsNotSigned()
        {
            // Signed, it would block every later rotation: each successor must take effect later still.
            var farOff = Record(_head.RecordSeq + 1, 999_999_999, _head.RecordHash, "Promotion", _d.Address,
                Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"), Member(_d, "10.0.0.4"));
            Assert.Null(await Sign(farOff));

            // What a proposer whose tip leads ours by the allowed margin builds is still signed.
            var leading = Record(_head.RecordSeq + 1, CasterMembershipStore.ComputeRotationEffectiveHeight(_head.EffectiveFromHeight, Globals.LastBlock.Height + CasterMembershipStore.MaxProposerTipLead),
                _head.RecordHash, "Promotion", _d.Address, Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"), Member(_d, "10.0.0.4"));
            Assert.NotNull(await Sign(leading));
        }

        /// <summary>A hold's texts are the proposer's: this node signs one as every proposer writes it, and none with a text longer than any of them.</summary>
        [Theory]
        [InlineData(0, true)]
        [InlineData(MembershipRecordForm.MaxTextChars, true)]
        [InlineData(MembershipRecordForm.MaxTextChars + 1, false)]
        public async Task AHold_IsSigned_AndNotWithATextNoProposerWrites(int chars, bool signed)
        {
            var hold = Record(_head.RecordSeq + 1, _head.EffectiveFromHeight + 100, _head.RecordHash, VreeElection.MaintenanceHoldChangeType, "",
                Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            (hold.HoldSeconds, hold.SchemeVersion, hold.EpochHash) = (600, VreeElection.SchemeVersionV1, new string('e', chars));
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            var prior = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            try { Assert.Equal(signed, await Sign(hold) != null); }
            finally { Globals.VreeActivationHeight = prior; }
        }

        /// <summary>The maintenance hold that follows the head, as a proposer builds it, without a signature.</summary>
        private CasterMembershipRecord Hold(long seconds)
        {
            var hold = Record(_head.RecordSeq + 1, _head.EffectiveFromHeight + 100, _head.RecordHash, VreeElection.MaintenanceHoldChangeType, "",
                Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            (hold.HoldSeconds, hold.SchemeVersion) = (seconds, VreeElection.SchemeVersionV1);
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            return hold;
        }

        private static CasterMembershipStore.SignedSeqMarker? MarkAt(long seq) =>
            DbContext.DB_Config.GetCollection<CasterMembershipStore.SignedSeqMarker>("rsrv_membership_signed").FindById(seq);

        /// <summary>
        /// A hold is signed only when a member of the committee proposed it, as a promotion is: the record already carries
        /// that member's signature over this record. One that is refused leaves the sequence free for a member's own proposal.
        /// </summary>
        [Fact]
        public async Task AHoldNoMemberProposed_IsNotSigned_AndLeavesTheSequenceFree()
        {
            var prior = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            // A chain that is moving: on a stalled one a mark is released for another committee.
            Globals.LastBlock = new Block { Height = Globals.LastBlock.Height, Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime() };
            try
            {
                Assert.Null(await SignAsIs(Hold(600)));
                Assert.Null(MarkAt(_head.RecordSeq + 1));

                SeeD("10.0.0.4");
                Assert.NotNull(await Sign(PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"))));
            }
            finally { Globals.VreeActivationHeight = prior; }
        }

        [Theory]
        [InlineData("a validator outside the committee")]
        [InlineData("a member, under the name of another")]
        [InlineData("a member, broken")]
        [InlineData("a member, over a hold of another length")]
        [InlineData("a member, listed more often than a record may list a signer")]
        public async Task AHoldWithoutAMembersValidSignatureOverIt_IsNotSigned(string signedBy)
        {
            var hold = Hold(600);
            var byB = SignatureOf(_b, hold);
            hold.Signatures.AddRange(signedBy switch
            {
                "a validator outside the committee" => new[] { SignatureOf(_d, hold) },
                "a member, under the name of another" => new[] { new RecordSignature { SignerAddress = _c.Address, Signature = byB.Signature } },
                "a member, broken" => new[] { new RecordSignature { SignerAddress = _b.Address, Signature = "broken" }, null! },
                "a member, over a hold of another length" => new[] { SignatureOf(_b, Hold(3_600)) },
                _ => Enumerable.Repeat(byB, CasterMembershipStore.MaxEntriesPerSigner + 1),
            });
            var prior = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            try
            {
                Assert.Null(await SignAsIs(hold));
                Assert.Null(MarkAt(hold.RecordSeq));

                // The same hold with the member's signature over it, once: signed.
                hold.Signatures = new List<RecordSignature> { byB };
                Assert.NotNull(await SignAsIs(hold));
            }
            finally { Globals.VreeActivationHeight = prior; }
        }

        /// <summary>
        /// The operator's route, from the request to the stored record. On a member (A) the record goes out with A's own
        /// signature, another member signs it, and it is appended. On a validator outside the committee (D) it goes out with none, and
        /// no member signs it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheOperatorsHold_IsSignedAndAppended_WhenAMemberIssuesIt(bool member)
        {
            var (priorActivation, priorFactory, priorCasters, priorIsCaster) =
                (Globals.VreeActivationHeight, Globals.HttpClientFactory, Globals.BlockCasters, Globals.IsBlockCaster);
            var committee = new CommitteeNodes(new Dictionary<string, Account> { ["10.0.0.1"] = _a, ["10.0.0.2"] = _b, ["10.0.0.3"] = _c });
            try
            {
                Globals.VreeActivationHeight = 1;
                Globals.HttpClientFactory = committee;
                if (!member) ActAs(_d);

                var answer = (Microsoft.AspNetCore.Mvc.OkObjectResult)(await new VerifiedXCore.Controllers.ValidatorController().VreeMaintenanceHold(600)).Result!;

                Assert.Equal(member, Newtonsoft.Json.Linq.JObject.Parse((string)answer.Value!).Value<bool>("Success"));
                Assert.NotEmpty(committee.Asked);
                Assert.All(committee.Asked, asked => Assert.Equal(member ? new[] { _a.Address } : Array.Empty<string>(), asked.Signatures.Select(s => s.SignerAddress)));
                CasterMembershipStore.InvalidateCache();
                var stored = CasterMembershipStore.GetCurrent()!;
                if (!member)
                {
                    Assert.Equal(_head.RecordHash, stored.RecordHash);
                    Assert.Null(MarkAt(_head.RecordSeq + 1));
                    return;
                }
                Assert.Equal((_head.RecordSeq + 1, VreeElection.MaintenanceHoldChangeType, 600L), (stored.RecordSeq, stored.ChangeType, stored.HoldSeconds));
                // A's own first, then that of the first other member asked, in the order of their addresses.
                Assert.Equal(new[] { _a.Address, new[] { _b.Address, _c.Address }.Min(StringComparer.Ordinal)! }, stored.Signatures.Select(s => s.SignerAddress));
                Assert.True(CasterMembershipStore.ValidateSuccessor(_head, stored, out var why), why);
            }
            finally
            {
                (Globals.VreeActivationHeight, Globals.HttpClientFactory, Globals.BlockCasters, Globals.IsBlockCaster) =
                    (priorActivation, priorFactory, priorCasters, priorIsCaster);
                Globals.SyncKnownCastersFromBlockCasters();
            }
        }

        /// <summary>Makes <paramref name="account"/> this node's validator.</summary>
        private static void ActAs(Account account)
        {
            foreach (var held in AccountData.GetAccounts().FindAll().ToList())
            {
                held.IsValidating = held.Address == account.Address;
                AccountData.GetAccounts().Update(held);
            }
            Globals.ValidatorAddress = account.Address;
        }

        /// <summary>The committee's nodes: each answers a sign request at its address as that member, through the production handler.</summary>
        private sealed class CommitteeNodes : System.Net.Http.HttpMessageHandler, System.Net.Http.IHttpClientFactory
        {
            private readonly Dictionary<string, Account> _byIp;
            public readonly List<CasterMembershipRecord> Asked = new();
            public CommitteeNodes(Dictionary<string, Account> byIp) => _byIp = byIp;
            public System.Net.Http.HttpClient CreateClient(string name) => new(this, disposeHandler: false);

            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken token)
            {
                if (!request.RequestUri!.AbsolutePath.EndsWith("/SignMembershipRecord") || !_byIp.TryGetValue(request.RequestUri.Host, out var member))
                    return new(System.Net.HttpStatusCode.OK);
                var asked = Newtonsoft.Json.JsonConvert.DeserializeObject<MembershipSignRequest>(await request.Content!.ReadAsStringAsync(token))!;
                Asked.Add(asked.Candidate!);
                var proposer = AccountData.GetLocalValidator();
                ActAs(member);
                try
                {
                    var signature = await CasterMembershipService.HandleSignRequestAsync(asked);
                    return signature == null ? new(System.Net.HttpStatusCode.Conflict)
                        : new(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(signature)) };
                }
                finally { ActAs(proposer); }
            }
        }

        [Fact]
        public void AnHonestDemotion_PassesTheSignersRecordChecks()
        {
            // The record checks alone (the demotion's evidence rule runs before them in the async route).
            var demote = Record(_head.RecordSeq + 1, _head.EffectiveFromHeight + 100, _head.RecordHash, "Demotion", _c.Address,
                Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"));
            Assert.NotNull(CasterMembershipService.HandleSignRequest(new MembershipSignRequest { Candidate = demote, ProposerAddress = "xProposer" }));
        }
        /// <summary>
        /// A demotion this node has no evidence for is refused even when the member's listed address answers as an old
        /// binary would (404 on the version route): nothing proves the member gave that answer. The node's own evidence
        /// (here, an outdated version it saw itself) still lets it sign.
        /// </summary>
        [Fact]
        public async Task ADemotion_IsNotSignedOnAnAnswerAtTheMembersAddress_OnlyOnThisNodesOwnEvidence()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var stop = new System.Threading.CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        using var client = await listener.AcceptTcpClientAsync(stop.Token);
                        var stream = client.GetStream();
                        await stream.ReadAsync(new byte[4096]);
                        var reply = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(reply);
                    }
                    catch { return; }
                }
            });
            var priorPort = Globals.ValAPIPort;
            var priorFactory = Globals.HttpClientFactory;
            Globals.ValAPIPort = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            Globals.HttpClientFactory = new PlainHttpClientFactory();
            try
            {
                // The head lists C at the address that answers 404.
                var e = Wallet();
                var head = Record(_head.RecordSeq + 1, _head.EffectiveFromHeight + 50, _head.RecordHash, "Promotion", e.Address,
                    Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"), Member(e, "127.0.0.1"));
                DbContext.DB_Config.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Insert(head.RecordSeq, head);
                CasterMembershipStore.InvalidateCache();

                var demote = Record(head.RecordSeq + 1, head.EffectiveFromHeight + 10, head.RecordHash, "Demotion", e.Address,
                    Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
                Assert.Null(await Sign(demote));

                CasterSeatService.NoteOutdated(e.Address);
                Assert.NotNull(await Sign(demote));
            }
            finally
            {
                stop.Cancel();
                listener.Stop();
                Globals.ValAPIPort = priorPort;
                Globals.HttpClientFactory = priorFactory;
            }
        }

        private sealed class PlainHttpClientFactory : System.Net.Http.IHttpClientFactory
        {
            public System.Net.Http.HttpClient CreateClient(string name) => new();
        }

        [Fact]
        public async Task MembershipWaitsForItsMarkBeforeSigning()
        {
            var next = PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            Assert.NotNull(await NodeShutdownTests.WaitForCommit(DbContext.DB_Config, () => Sign(next)));
            Assert.NotNull(await Sign(next));
        }

        [Fact]
        public async Task AFailedMembershipInsertReportsStorageAndReturnsNoSignature()
        {
            var next = PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            var attempts = 0;
            DbContext.DB_Config = WatchedStore.InPlaceOf(DbContext.DB_Config, DbContext.RSRV_DB_CONFIG, (method, collection) =>
            {
                if (method == "Insert" && collection == "rsrv_membership_signed" && ++attempts == 1)
                    throw new IOException("The marker insert did not reach the file.");
            });
            var enabled = Globals.CasterLogEnabled;
            var path = typeof(VerifiedXCore.Utilities.CasterLogUtility).GetField("_cachedPath",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var priorPath = path.GetValue(null);
            var log = Path.Combine(_tempRoot, "insert.log");
            try
            {
                path.SetValue(null, log);
                Globals.CasterLogEnabled = true;
                Assert.Null(await Sign(next));
                Assert.Equal(1, attempts);
                VerifiedXCore.Utilities.CasterLogUtility.Flush();
                var message = File.ReadAllText(log);
                Assert.DoesNotContain("already signed", message);
                Assert.Contains("could not persist the signing record", message);
            }
            finally
            {
                Globals.CasterLogEnabled = enabled;
                path.SetValue(null, priorPath);
            }
            Assert.NotNull(await Sign(next));
            Assert.Equal(2, attempts);
        }

        [Fact]
        public void DifferentGenesisBoundariesConflictEvenWithTheSameCasters()
        {
            var casters = _head.Casters.ToArray();
            var first = Record(0, 2_000, "", "Genesis", "", casters);
            var later = Record(0, 2_100, "", "Genesis", "", casters);
            Assert.NotEqual(first.RecordHash, later.RecordHash);
            string? Refusal(CasterMembershipRecord r) =>
                CasterMembershipStore.SigningRefusal(0, r.RecordHash, r.RecordHash, r.EffectiveFromHeight);
            Assert.Null(Refusal(first));
            Assert.Equal("already signed a different genesis record", Refusal(later));
            Assert.Null(Refusal(first));
        }

        [Fact]
        public async Task AGenesisRequestWithAnotherBoundaryReportsTheRecordConflict()
        {
            Assert.True(DbContext.DB_Config.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Delete(_head.RecordSeq));
            CasterMembershipStore.InvalidateCache();
            Assert.Null(CasterMembershipStore.GetCurrent());
            Globals.LastBlock = new Block { Height = 1_900, Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime() };

            var bootstrap = typeof(BootstrapCoordinationService);
            var state = bootstrap.GetField("_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var agreed = bootstrap.GetProperty(nameof(BootstrapCoordinationService.AgreedHeight))!;
            var priorState = BootstrapCoordinationService.State;
            var priorHeight = BootstrapCoordinationService.AgreedHeight;
            var enabled = Globals.CasterLogEnabled;
            var path = typeof(VerifiedXCore.Utilities.CasterLogUtility).GetField("_cachedPath",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var priorPath = path.GetValue(null);
            var log = Path.Combine(_tempRoot, "genesis.log");

            // Each request matches its own agreement. Neither boundary has passed the tip.
            async Task<RecordSignature?> AtAgreement(long height)
            {
                agreed.SetValue(null, height);
                var record = CasterMembershipStore.BuildGenesisRecord(height + CasterMembershipStore.GenesisBoundaryMargin);
                return await SignAsIs(record);
            }

            var added = Globals.BootstrapCasterAddresses.Add(_a.Address);
            try
            {
                state.SetValue(null, BootstrapCoordinationService.BootstrapState.Agreed);
                path.SetValue(null, log);
                Globals.CasterLogEnabled = true;
                Assert.NotNull(await AtAgreement(1_900));
                Assert.Null(await AtAgreement(1_901));
                VerifiedXCore.Utilities.CasterLogUtility.Flush();
                var message = File.ReadAllText(log);
                Assert.Contains("refused genesis at seq 0 — already signed a different genesis record", message);
                Assert.DoesNotContain("different caster set", message);
                Assert.NotNull(await AtAgreement(1_900));
            }
            finally
            {
                Globals.CasterLogEnabled = enabled;
                path.SetValue(null, priorPath);
                if (added) Globals.BootstrapCasterAddresses.Remove(_a.Address);
                agreed.SetValue(null, priorHeight);
                state.SetValue(null, priorState);
            }
        }

        [Fact]
        public async Task MembershipRetriesRequireADurableMarkEvenIfTheRowAlreadyExists()
        {
            var next = PromoteD(Member(_a, "10.0.0.1"), Member(_b, "10.0.0.2"), Member(_c, "10.0.0.3"));
            Assert.NotNull(await Sign(next));
            var previous = SigningRecord.DurableForTests;
            var enabled = Globals.CasterLogEnabled;
            var path = typeof(VerifiedXCore.Utilities.CasterLogUtility).GetField("_cachedPath",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var priorPath = path.GetValue(null);
            var log = Path.Combine(_tempRoot, "repeat.log");
            try
            {
                path.SetValue(null, log);
                Globals.CasterLogEnabled = true;
                SigningRecord.DurableForTests = () => false;
                Assert.Null(await Sign(next));
                VerifiedXCore.Utilities.CasterLogUtility.Flush();
                var message = File.ReadAllText(log);
                Assert.DoesNotContain("double-sign", message);
                Assert.Contains("could not persist the signing record", message);
            }
            finally
            {
                SigningRecord.DurableForTests = previous;
                Globals.CasterLogEnabled = enabled;
                path.SetValue(null, priorPath);
            }
            Assert.NotNull(await Sign(next));
        }
    }
}
