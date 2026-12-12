using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Membership sync applies a finalized record as its peers applied it, unless the responders to one pull hold
    /// different records at a seq above our head: then nothing at or above that seq is adopted from the pull, and the
    /// fork is raised to the operator. The next pull asks again.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipSyncContestTests : IDisposable
    {
        private const long HeadSeq = 3;
        private const long Effective = 500;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly List<(PrivateKey Key, string Pub, string Address)> _members = new();
        private readonly CasterMembershipRecord _head;

        public MembershipSyncContestTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"membership_contest_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            CasterMembershipStore.InvalidateCache();
            for (var i = 0; i < 3; i++)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                _members.Add((key, pub, AccountData.GetHumanAddress(pub)));
            }
            _head = new CasterMembershipRecord
            {
                RecordSeq = HeadSeq, EffectiveFromHeight = 400, PrevRecordHash = "prev", ChangeType = "Promotion",
                Casters = _members.Select(m => new CasterInfo { Address = m.Address, PeerIP = "10.0.0.1", PublicKey = m.Pub }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            _head.RecordHash = CasterMembershipStore.ComputeRecordHash(_head);
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Insert(HeadSeq, _head);
            CasterMembershipStore.InvalidateCache();
        }

        public void Dispose()
        {
            Globals.LastBlock = _priorLastBlock;
            CasterMembershipStore.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void TipAt(long height) => Globals.LastBlock = new Block { Height = height, Timestamp = TimeUtil.GetTime() };

        /// <summary>A demotion of member <paramref name="demoted"/> at seq 4, signed by the other two (a majority of three).</summary>
        private CasterMembershipRecord Successor(long effective, int demoted = 2)
        {
            var candidate = new CasterMembershipRecord
            {
                RecordSeq = HeadSeq + 1, EffectiveFromHeight = effective, PrevRecordHash = _head.RecordHash, ChangeType = "Demotion",
                ChangedAddress = _head.Casters[demoted].Address, Casters = _head.Casters.Where((_, i) => i != demoted).ToList(),
            };
            candidate.RecordHash = CasterMembershipStore.ComputeRecordHash(candidate);
            var payload = CasterMembershipStore.CanonicalPayload(candidate);
            foreach (var m in _members.Where(m => candidate.Casters.Any(c => c.Address == m.Address)))
                candidate.Signatures.Add(new RecordSignature { SignerAddress = m.Address, Signature = SignatureService.CreateSignature(payload, m.Key, m.Pub) });
            return candidate;
        }

        private static (string Ip, long HeadSeq, List<CasterMembershipRecord> Records) From(string ip, params CasterMembershipRecord[] records) =>
            (ip, records.Length == 0 ? HeadSeq : records.Max(r => r.RecordSeq), records.ToList());

        [Fact]
        public void TwoRespondersWithDifferentRecordsAtOneSeq_AdoptNeither()
        {
            TipAt(Effective + 50);
            var a = Successor(Effective, demoted: 2);
            var b = Successor(Effective, demoted: 1);
            Assert.NotEqual(a.RecordHash, b.RecordHash);
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", a), From("10.0.0.3", b) };

            Assert.Equal(HeadSeq + 1, CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            Assert.Equal(0, CasterDiscoveryService.AdoptResponses(HeadSeq, responses));
            Assert.Equal(HeadSeq, CasterMembershipStore.GetCurrent()!.RecordSeq);
        }

        [Fact]
        public void OneRespondersRecord_IsAdopted()
        {
            TipAt(Effective + 50);
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", Successor(Effective)), From("10.0.0.3") };

            Assert.Null(CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            Assert.Equal(1, CasterDiscoveryService.AdoptResponses(HeadSeq, responses));
            Assert.Equal(HeadSeq + 1, CasterMembershipStore.GetCurrent()!.RecordSeq);
        }

        [Fact]
        public void RespondersThatAgree_AreAdopted()
        {
            TipAt(Effective + 50);
            var record = Successor(Effective);
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", record), From("10.0.0.3", record) };

            Assert.Null(CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            Assert.Equal(1, CasterDiscoveryService.AdoptResponses(HeadSeq, responses));
            Assert.Equal(record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>
        /// A record with an empty entry among its signatures is that peer's bad record and nothing more: it is refused,
        /// and the record the other peers hold is adopted. Reading the empty entry's signer was an error that ended the
        /// whole pull, so nothing was adopted from anyone.
        /// </summary>
        [Fact]
        public void ARecordWithAnEmptySignatureEntryFromOnePeer_IsRefused_AndTheOthersRecordIsAdopted()
        {
            TipAt(Effective + 50);
            var record = Successor(Effective);
            // The real next record with an empty entry added, as its JSON reads with a null in the list.
            var withNull = Newtonsoft.Json.JsonConvert.DeserializeObject<CasterMembershipRecord>(
                Newtonsoft.Json.JsonConvert.SerializeObject(record).Replace("\"Signatures\":[", "\"Signatures\":[null,"))!;
            Assert.Contains(null, withNull.Signatures);

            Assert.False(CasterMembershipStore.ValidateSuccessor(_head, withNull, out var reason));
            Assert.Equal("a signature entry is empty", reason);
            Assert.True(CasterMembershipStore.ValidateSuccessor(_head, record, out _));

            foreach (var responses in new[]
            {
                new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", withNull), From("10.0.0.3", record) },
                new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", record), From("10.0.0.3", withNull) },
            })
                Assert.Null(CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            Assert.Equal(1, CasterDiscoveryService.AdoptResponses(HeadSeq, new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", withNull), From("10.0.0.3", record) }));
            Assert.Equal(record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>Alone, such a record adopts nothing and ends nothing.</summary>
        [Fact]
        public void ARecordWithAnEmptySignatureEntry_Alone_AdoptsNothing()
        {
            TipAt(Effective + 50);
            var withNull = Successor(Effective);
            withNull.Signatures.Insert(0, null!);

            Assert.Equal(0, CasterDiscoveryService.AdoptResponses(HeadSeq, new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", withNull) }));
            Assert.Equal(HeadSeq, CasterMembershipStore.GetCurrent()!.RecordSeq);
        }

        [Fact]
        public void AMadeUpRecordFromOnePeer_DoesNotContestTheRecordTheOthersHold()
        {
            TipAt(Effective + 50);
            var record = Successor(Effective);
            var junk = new CasterMembershipRecord { RecordSeq = HeadSeq + 1, RecordHash = "junk", PrevRecordHash = _head.RecordHash };
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", record), From("10.0.0.3", junk) };

            Assert.Null(CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            Assert.Equal(1, CasterDiscoveryService.AdoptResponses(HeadSeq, responses));
            Assert.Equal(record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        [Fact]
        public void ARecordSignedByKeysOffTheCommittee_DoesNotContestTheRecordTheOthersHold()
        {
            TipAt(Effective + 50);
            var record = Successor(Effective);
            var forged = Successor(Effective, demoted: 1);
            forged.Signatures.Clear();
            var payload = CasterMembershipStore.CanonicalPayload(forged);
            for (var i = 0; i < 2; i++)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                forged.Signatures.Add(new RecordSignature { SignerAddress = AccountData.GetHumanAddress(pub), Signature = SignatureService.CreateSignature(payload, key, pub) });
            }
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", record), From("10.0.0.3", forged), From("10.0.0.4", record) };

            Assert.Null(CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            Assert.Equal(1, CasterDiscoveryService.AdoptResponses(HeadSeq, responses));
            Assert.Equal(record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>A record at <paramref name="seq"/> after <paramref name="prev"/>, naming <paramref name="casters"/>, signed by a majority of prev's set.</summary>
        private CasterMembershipRecord Next(CasterMembershipRecord prev, long effective, List<CasterInfo> casters, string change)
        {
            var r = new CasterMembershipRecord
            {
                RecordSeq = prev.RecordSeq + 1, EffectiveFromHeight = effective, PrevRecordHash = prev.RecordHash, ChangeType = change,
                Casters = casters.OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            var payload = CasterMembershipStore.CanonicalPayload(r);
            foreach (var m in _members.Where(m => prev.Casters.Any(c => c.Address == m.Address)).Take(prev.Casters.Count / 2 + 1))
                r.Signatures.Add(new RecordSignature { SignerAddress = m.Address, Signature = SignatureService.CreateSignature(payload, m.Key, m.Pub) });
            return r;
        }

        [Fact]
        public void TwoValidRecordsAboveAHeadAdoptedWhileThePullWaited_StillContestTheirSeq()
        {
            TipAt(Effective + 500);
            var four = Successor(Effective);
            Assert.True(CasterMembershipStore.TryAppend(four, out var why, fromSync: true), why);
            var a = Next(four, Effective + 10, four.Casters, "Promotion");
            var b = Next(four, Effective + 20, four.Casters, "Promotion");
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", four, a), From("10.0.0.3", four, b) };

            // The pull began at seq 3; seq 4 was adopted from an announcement while it waited.
            Assert.Equal(HeadSeq + 2, CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            Assert.Equal(0, CasterDiscoveryService.AdoptResponses(HeadSeq, responses));
            Assert.Equal(HeadSeq + 1, CasterMembershipStore.GetCurrent()!.RecordSeq);
        }

        [Fact]
        public void DifferentSuccessorsOfARecordThatMayReplaceOurHead_ContestTheirSeq()
        {
            TipAt(Effective + 500);
            // The head's predecessor is held, so a valid record at the head's seq may take the head's place.
            var two = new CasterMembershipRecord { RecordSeq = HeadSeq - 1, EffectiveFromHeight = 300, PrevRecordHash = "older", ChangeType = "Promotion", Casters = _head.Casters.ToList() };
            two.RecordHash = CasterMembershipStore.ComputeRecordHash(two);
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Insert(two.RecordSeq, two);
            CasterMembershipStore.InvalidateCache();

            var sibling = Next(two, 401, _head.Casters, "Rotation");
            Assert.NotEqual(_head.RecordHash, sibling.RecordHash);
            var a = Next(sibling, Effective, sibling.Casters.Take(2).ToList(), "Demotion");
            var b = Next(sibling, Effective, sibling.Casters.Skip(1).ToList(), "Demotion");
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", sibling, a), From("10.0.0.3", sibling, b) };

            Assert.Equal(HeadSeq + 1, CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            CasterDiscoveryService.AdoptResponses(HeadSeq, responses);
            Assert.Equal(HeadSeq, CasterMembershipStore.GetCurrent()!.RecordSeq);
        }

        [Fact]
        public void ASiblingThatAdoptionMayRefuse_DoesNotHideSuccessorsOfTheHeldHead()
        {
            TipAt(Effective + 500);
            var two = new CasterMembershipRecord { RecordSeq = HeadSeq - 1, EffectiveFromHeight = 300, PrevRecordHash = "older", ChangeType = "Promotion", Casters = _head.Casters.ToList() };
            two.RecordHash = CasterMembershipStore.ComputeRecordHash(two);
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Insert(two.RecordSeq, two);
            CasterMembershipStore.InvalidateCache();

            // One responder offers a valid sibling of the head and, after it, a successor of the head this node holds; the
            // other offers a different successor of the held head. Adoption may keep the held head, so the two conflict.
            var sibling = Next(two, 401, _head.Casters, "Rotation");
            var a = Successor(Effective, demoted: 2);
            var b = Successor(Effective, demoted: 1);
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", sibling, a), From("10.0.0.3", b) };

            Assert.Equal(HeadSeq + 1, CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
            CasterDiscoveryService.AdoptResponses(HeadSeq, responses);
            Assert.Equal(HeadSeq, CasterMembershipStore.GetCurrent()!.RecordSeq);
        }

        [Fact]
        public void ADisagreementAtOrBelowOurHead_IsNotAContest()
        {
            var sibling = new CasterMembershipRecord { RecordSeq = HeadSeq, RecordHash = "sibling" };
            var responses = new List<(string, long, List<CasterMembershipRecord>)> { From("10.0.0.2", _head), From("10.0.0.3", sibling) };
            Assert.Null(CasterDiscoveryService.ContestedSeq(HeadSeq, responses));
        }
    }
}
