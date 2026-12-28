using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// H2, the own-key alarm: a valid text signed by this node's key that its signing record lacks, inside the record's range
    /// and not of a past chain epoch, silences the node through its height + 13 (an election's, through the last tip its
    /// epoch and rung can be signed at, + 13) and raises an alarm the operator acknowledges on this machine; acknowledging
    /// never shortens the silence. A text the record holds, an old text replayed and a past epoch's text do nothing, and the
    /// watcher never keeps or sends evidence against this node's own key.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        /// <summary>This node signs with <paramref name="key"/>, its record on the config database as production keeps it, empty.</summary>
        private static void SignOwnKeyAs(V key)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = key.Address, PublicKey = key.Pub, PrivateKey = key.Key.secret.ToString("x"), IsValidating = true });
            Globals.ValidatorAddress = key.Address;
            AttestationGuard.UseDatabaseStoreForTests();
            SigningRecord.ResetForTests();
            OwnKeyAlarm.ForgetForTests();
            EvidenceWatcher.ForgetForTests();
        }

        private static void ForgetOwnKey()
        {
            SigningRecord.ResetForTests();
            OwnKeyAlarm.ForgetForTests();
            EvidenceWatcher.ForgetForTests();
        }

        private static JObject Alarm() => JObject.FromObject(OwnKeyAlarm.Snapshot());

        private static long Raised => (long)Alarm()["Raised"]!;

        /// <summary>
        /// Through the attestation store's add path and each block's certificate: this node's text the record holds does
        /// nothing; one it lacks silences through its height + 13 and alarms, once while that alarm waits (later texts only
        /// extend the silence, and one the silence covers writes nothing); below the V2 height nothing. Two
        /// own texts at one height are never kept or sent as evidence, while another member's two are.
        /// </summary>
        [Fact]
        public async Task AnOwnKeyAttestation_TheRecordHoldsDoesNothing_OneItLacksSilencesToItsHeightPlus13AndAlarms_AndIsNeverEvidence()
        {
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var (own, other) = (_members[0], _members[1]);
                SignOwnKeyAs(own);

                // The record holds it: the node signs the next block, the store keeps its text, the block's certificate carries it.
                var block = Next();
                var h = block.Height;
                var mine = AttestationGuard.SignFor(block, out var why);
                Assert.True(mine != null, why);
                Assert.Equal(mine!.Text, block.ConsensusCertificate!.Attestations.Single(a => a.CasterAddress == own.Address).Text);
                Assert.True(ConsensusAttestationStore.TryAdd(h, own.Address, block.Hash, new CasterAttestation { CasterAddress = own.Address, Text = mine.Text, Signature = mine.Signature, Timestamp = TimeUtil.GetTime() }, out _));
                Assert.True(await Take(block));
                Assert.Equal(0, SigningRecord.SilencedThrough());
                Assert.Equal(0, Raised);

                // Below the V2 height there is no text to read: nothing.
                var h2 = Tip + 1;
                var v2 = Globals.SlashableMessageV2Height;
                Globals.SlashableMessageV2Height = long.MaxValue;
                Assert.True(ConsensusAttestationStore.TryAdd(h2, own.Address, Hash(6), Att(own, Text(h2, 6, 1_000)), out _));
                Globals.SlashableMessageV2Height = v2;
                Assert.Equal(0, SigningRecord.SilencedThrough());
                Assert.Equal(0, Raised);

                // One it lacks, through the store: silenced through h2 + 13 and alarmed, once for the text however often it comes.
                Assert.True(ConsensusAttestationStore.TryAdd(h2, own.Address, Hash(7), Att(own, Text(h2, 7, 1_001)), out _));
                Assert.Equal(h2 + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
                Assert.Contains("own-key alarm", SigningRecord.Refusal(h2 + SigningRecord.RestartFloorBlocks));
                Assert.Null(SigningRecord.Refusal(h2 + SigningRecord.RestartFloorBlocks + 1));
                Assert.Equal(1, Raised);
                Assert.True((bool)Alarm()["Waiting"]!);
                Assert.False(ConsensusAttestationStore.TryAdd(h2, own.Address, Hash(7), Att(own, Text(h2, 7, 1_001)), out _));
                Assert.Equal(1, Raised);
                // The node signs nothing at the silenced heights, its own block among them.
                Assert.Null(AttestationGuard.SignFor(Next(), out why));
                Assert.Contains("own-key alarm", why);

                // Never evidence against its own key: its texts at h2 make no pair; another member's two make one, and the tick
                // sends only that one.
                Assert.Empty(EvidenceWatcher.HeldPairs());
                Assert.True(ConsensusAttestationStore.TryAdd(h2, other.Address, Hash(6), Att(other, Text(h2, 6, 1_000)), out _));
                Assert.True(ConsensusAttestationStore.TryAdd(h2, other.Address, Hash(7), Att(other, Text(h2, 7, 1_001)), out _));
                Assert.Equal(Key(other, h2), Assert.Single(EvidenceWatcher.HeldPairs()).Key);
                // A pair against this key kept before it was this node's (an older one, so first in line) is never sent.
                DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedPair>(EvidenceWatcher.Collection).Insert(new EvidenceWatcher.WatchedPair
                {
                    Key = Key(own, h2 - 1), Signer = own.Address, Kind = SlashingEvidence.AttestationKind, MessageHeight = h2 - 1, DueFromHeight = h2 - 1,
                    Evidence = Pair(own, Text(h2 - 1, 6, 1_000), Text(h2 - 1, 7, 1_001)).ToString(Newtonsoft.Json.Formatting.None), FoundUtc = DateTime.UtcNow,
                });
                var sent = await EvidenceWatcher.TickAsync(DateTime.UtcNow);
                Assert.NotNull(sent);
                Assert.Equal(other.Address, SlashingEvidence.PendingOf(TransactionData.GetPool().FindOne(x => x.Hash == sent))!.Signer);
                Assert.Equal(0, EvidenceWatcher.HeldPairs().Single(p => p.Signer == own.Address).Submissions);
                DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedPair>(EvidenceWatcher.Collection).Delete(Key(own, h2 - 1));

                // Through a block's certificate: the next block carries a text of this node's that the record lacks, inside the
                // silence already set (nothing written, no alarm); the one after reaches past it, so the silence grows, and the
                // alarm still waiting is not raised a second time.
                Assert.True(await Take(Next()));
                Assert.Equal(1, Raised);
                Assert.Equal(h2 + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
                var h3 = Tip + 1;
                Assert.True(await Take(Next()));
                Assert.Equal(1, Raised);
                Assert.Equal(h3, (long)Alarm()["LastHeight"]!);
                Assert.Equal(h3 + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
                Assert.DoesNotContain(EvidenceWatcher.HeldPairs(), p => p.Signer == own.Address);
            }
            finally { ForgetOwnKey(); }
        }

        /// <summary>
        /// Texts the record cannot judge are ignored, so a peer gains nothing by replaying them: one below the range the record
        /// keeps, one at a height of a past chain epoch, and one naming the chain epoch it was signed in before a later one took
        /// its height. A text of the epoch in force alarms as before.
        /// </summary>
        [Fact]
        public async Task AnOldOwnKeyTextReplayed_OrOneOfAPastEpoch_DoesNothing()
        {
            var realTip = Globals.LastBlock;
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                SignOwnKeyAs(own);
                realTip = Globals.LastBlock;

                // Replayed when the tip is far past it: below the record's range.
                var old = Tip;
                var oldText = Att(own, Text(old, 9, 1_000));
                Globals.LastBlock = new Block { Height = old + AttestationGuard.RetainHeights + 1, Hash = Hash(99), PrevHash = Hash(98), Timestamp = realTip.Timestamp + 1 };
                Assert.True(ConsensusAttestationStore.TryAdd(old, own.Address, Hash(9), oldText, out _));
                Globals.LastBlock = realTip;
                Assert.Equal(0, SigningRecord.SilencedThrough());
                Assert.Equal(0, Raised);

                // A new chain epoch from the next block: the tip's height is a past epoch's, and a text at the next height naming
                // the epoch before is not this chain's there.
                var next = Tip + 1;
                var chainBefore = ConsensusMessageFormatter.ChainIdAt(next);
                Globals.ChainEpochList = ChainEpochs.Parse($"{next}:1");
                Assert.NotEqual(chainBefore, ConsensusMessageFormatter.ChainIdAt(next));
                Assert.True(ConsensusAttestationStore.TryAdd(old, own.Address, Hash(10), Att(own, Text(old, 10, 1_001)), out _));
                Assert.True(ConsensusAttestationStore.TryAdd(next, own.Address, Hash(11), Att(own, Text(next, 11, 1_002, chain: chainBefore)), out _));
                Assert.Equal(0, SigningRecord.SilencedThrough());
                Assert.Equal(0, Raised);

                // The epoch in force: alarmed.
                Assert.True(ConsensusAttestationStore.TryAdd(next, own.Address, Hash(12), Att(own, Text(next, 12, 1_003)), out _));
                Assert.Equal(next + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
                Assert.Equal(1, Raised);
            }
            finally
            {
                Globals.LastBlock = realTip;
                Globals.ChainEpochList = _priorEpochs;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// Through the election judgement: a record this node's key signed and marked does nothing; another record for the
        /// same epoch and rung, which it never marked, silences it through the election's last signable tip + 13, so it marks
        /// no rung of that election, and alarms. The two texts are never kept as evidence against its own key.
        /// </summary>
        [Fact]
        public async Task AnOwnKeyElectionText_TheRecordLacks_SilencesThroughTheElectionsLastTipPlus13_AndIsNeverEvidence()
        {
            try
            {
                await StartTheChain(3);
                await Advance(12);
                var stall = Tip - 2;
                ElectionsFrom(stall);
                var effective = stall + 1;
                var own = Signers[1];
                var (epoch, prev) = Electorate(effective);
                Assert.Contains(own.Address, epoch.Electors.Keys);
                SignOwnKeyAs(own);
                var a = epoch.Build(prev, 0, effective);
                var b = epoch.Build(prev, 0, effective + 1);

                // Marked, then signed: the record holds it.
                Assert.True(CasterMembershipStore.TryMarkElectionSigned(epoch.EpochHash, 0, a.RecordHash, Tip, a.EffectiveFromHeight, stall));
                VreeElection.ContentRefusal(epoch, prev, SignedBy(a, own));
                Assert.Equal(0, SigningRecord.SilencedThrough());
                Assert.Equal(0, Raised);

                // Below the V2 height an election record carries no text to read: nothing.
                var v2 = Globals.SlashableMessageV2Height;
                Globals.SlashableMessageV2Height = b.EffectiveFromHeight + 1;
                OwnKeyAlarm.SawElectionRecord(epoch, b, SignedBy(b, own).Signatures);
                Globals.SlashableMessageV2Height = v2;
                Assert.Equal(0, SigningRecord.SilencedThrough());
                Assert.Equal(0, Raised);

                // Another text for the same rung: an emergency election is signed at its stalled tip, effective - 1.
                VreeElection.ContentRefusal(epoch, prev, SignedBy(b, own));
                Assert.Equal(b.EffectiveFromHeight + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
                Assert.Equal(1, Raised);
                Assert.Equal("election", (string)Alarm()["LastKind"]!);
                VreeElection.ContentRefusal(epoch, prev, SignedBy(b, own));
                Assert.Equal(1, Raised);
                var c = epoch.Build(prev, 1, effective + 1);
                Assert.False(CasterMembershipStore.TryMarkElectionSigned(epoch.EpochHash, 1, c.RecordHash, Tip, c.EffectiveFromHeight, stall));
                Assert.Empty(EvidenceWatcher.HeldPairs());
            }
            finally { ForgetOwnKey(); }
        }

        private static SigningRecord.SilenceRow? StoredSilence() =>
            DbContext.DB_Config.GetCollection<SigningRecord.SilenceRow>(SigningRecord.COLLECTION_NAME).FindById(1);

        /// <summary>This node's record as a wiped data folder leaves it: the missing-record wait, not yet counted.</summary>
        private static void WipedRecord()
        {
            DbContext.DB_Config.GetCollection<SigningRecord.SilenceRow>(SigningRecord.COLLECTION_NAME).Upsert(new SigningRecord.SilenceRow { PendingNoRecord = true });
            SigningRecord.ForgetReadForTests();
        }

        private static VfxBlock CertifiedBy(long height, params CasterAttestation[] entries) => new()
        {
            Height = height, ConsensusCertificate = new ConsensusCertificate { BlockHeight = height, Attestations = entries.ToList() },
        };

        /// <summary>
        /// S1: a wiped record's silence, counted in chain epoch e0, is never widened or replaced by the alarm. A genuine own text
        /// from before the wipe, replayed, falls inside it: nothing is written and nothing raised. After an epoch bump the new
        /// epoch's heights sign. A text the record lacks in the new epoch silences that epoch through its height + 13 beside the
        /// wipe's silence, which keeps its reason and its epoch; a later epoch is outside the alarm's silence too.
        /// </summary>
        [Fact]
        public async Task AnOwnKeyAlarm_NeverWidensOrReplacesTheMissingRecordSilence_AndIsLimitedToItsOwnEpoch()
        {
            var (priorWindow, priorSynced) = (Globals.SigningRecordBlocks, Globals.IsChainSynced);
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                SignOwnKeyAs(own);
                Globals.SigningRecordBlocks = 20;
                WipedRecord();
                Globals.IsChainSynced = true;
                var countTip = Tip;
                Assert.Contains("no signing record at start", SigningRecord.Refusal(countTip + 1));
                Assert.Equal(countTip + 20, SigningRecord.SilencedThrough());
                Assert.Equal(0, StoredSilence()!.CountedInEpoch);

                // A genuine own text from before the wipe, replayed: inside the silence, so nothing is written or raised.
                var h = countTip + 1;
                Assert.True(ConsensusAttestationStore.TryAdd(h, own.Address, Hash(7), Att(own, Text(h, 7, 1_000)), out _));
                Assert.Equal(0, Raised);
                var row = StoredSilence()!;
                Assert.Equal((countTip + 20, "no signing record at start", (long?)0, 0L), (row.SilencedThrough, row.Reason, row.CountedInEpoch, row.AlarmThrough));

                // The epoch bump: the new epoch's heights sign, the old epoch's stay silenced.
                var e1 = countTip + 2;
                Globals.ChainEpochList = ChainEpochs.Parse($"{e1}:1");
                Assert.Contains("no signing record at start", SigningRecord.Refusal(countTip + 1));
                Assert.Null(SigningRecord.Refusal(e1));
                Assert.Null(SigningRecord.Refusal(e1 + 5));

                // A text the record lacks in the new epoch: that epoch is silenced through its height + 13, beside the wipe's.
                EvidenceWatcher.SawPolled(e1, Att(own, Text(e1, 8, 1_001)));
                Assert.Equal(1, Raised);
                Assert.Contains("own-key alarm", SigningRecord.Refusal(e1));
                Assert.Contains("own-key alarm", SigningRecord.Refusal(e1 + SigningRecord.RestartFloorBlocks));
                Assert.Null(SigningRecord.Refusal(e1 + SigningRecord.RestartFloorBlocks + 1));
                Assert.Contains("no signing record at start", SigningRecord.Refusal(countTip + 1));
                row = StoredSilence()!;
                Assert.Equal((countTip + 20, "no signing record at start", (long?)0), (row.SilencedThrough, row.Reason, row.CountedInEpoch));
                Assert.Equal((e1 + SigningRecord.RestartFloorBlocks, 1L), (row.AlarmThrough, row.AlarmEpoch));

                // A later epoch is outside the alarm's silence as well.
                var e2 = e1 + 5;
                Globals.ChainEpochList = ChainEpochs.Parse($"{e1}:1,{e2}:2");
                Assert.Contains("own-key alarm", SigningRecord.Refusal(e2 - 1));
                Assert.Null(SigningRecord.Refusal(e2));
            }
            finally
            {
                Globals.SigningRecordBlocks = priorWindow;
                Globals.IsChainSynced = priorSynced;
                Globals.ChainEpochList = _priorEpochs;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// S2: a wiped record syncing blocks whose certificates carry its own key's texts raises no alarm and writes no silence
        /// per block: nothing while the wait is pending, then one write when it is counted, which covers every later text.
        /// </summary>
        [Fact]
        public async Task AWipedRecordSyncingBlocksWithItsOwnTexts_RaisesNoAlarm_AndWritesNoSilencePerBlock()
        {
            var (priorWindow, priorSynced) = (Globals.SigningRecordBlocks, Globals.IsChainSynced);
            var flushes = 0;
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                SignOwnKeyAs(own);
                Globals.SigningRecordBlocks = 20;
                WipedRecord();
                SigningRecord.DurableForTests = () => { flushes++; return true; };

                Globals.IsChainSynced = false;
                for (var i = 0; i < 3; i++)
                {
                    var block = Next();
                    Assert.Contains(block.ConsensusCertificate!.Attestations, a => a.CasterAddress == own.Address);
                    Assert.True(await Take(block));
                }
                Assert.Equal(0, Raised);
                Assert.Equal(0, flushes);
                Assert.True(StoredSilence()!.PendingNoRecord);

                Globals.IsChainSynced = true;
                var countedAt = Tip;
                for (var i = 0; i < 3; i++) Assert.True(await Take(Next()));
                Assert.Equal(0, Raised);
                Assert.Equal(1, flushes);   // the wait counted once, at the first text after the sync
                Assert.InRange(SigningRecord.SilencedThrough(), countedAt + 20, countedAt + 21);   // counted at the tip as the first block lands
                Assert.Equal(0, StoredSilence()!.AlarmThrough);
            }
            finally
            {
                SigningRecord.DurableForTests = null;
                Globals.SigningRecordBlocks = priorWindow;
                Globals.IsChainSynced = priorSynced;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// S3: the record keeps where it pruned, across a restart. After a rollback across that point, a genuine own text from
        /// a pruned height, replayed, raises nothing: the record cannot say it lacks it. A text at a height it still keeps and
        /// lacks alarms as before.
        /// </summary>
        [Fact]
        public async Task ARollbackAcrossAPrunePoint_ReplayingAPrunedOwnText_RaisesNoAlarm()
        {
            var realTip = Globals.LastBlock;
            var v2 = Globals.SlashableMessageV2Height;
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                SignOwnKeyAs(own);
                realTip = Globals.LastBlock;
                v2 = Globals.SlashableMessageV2Height;
                SigningRecord.DurableForTests = () => true;

                // Claims for 2 × the kept heights + 1: the last one prunes the oldest.
                var first = Tip + 1;
                var last = first + 2 * AttestationGuard.RetainHeights;
                Globals.SlashableMessageV2Height = long.MaxValue;
                for (var h = first; h <= last; h++) Assert.True(AttestationGuard.TryClaim(h, $"hash-{h}"));
                Globals.SlashableMessageV2Height = v2;
                var prunedBelow = last - AttestationGuard.RetainHeights;
                Assert.Null(AttestationGuard.SignedAt(prunedBelow - 1));
                Assert.NotNull(AttestationGuard.SignedAt(prunedBelow));
                AttestationGuard.ForgetMemoryForTests();   // a restart: the record is read afresh from disk

                // A rollback to below the claims' top, so the pruned heights are inside the range the alarm reads.
                Globals.LastBlock = new VfxBlock { Height = prunedBelow + 10, Hash = Hash(99), PrevHash = Hash(98), Timestamp = realTip.Timestamp + 1 };
                var pruned = prunedBelow - 50;
                Assert.True(pruned >= Tip + 1 - AttestationGuard.RetainHeights);
                Assert.Null(AttestationGuard.HoldsText(pruned, Text(pruned, 9, 1_000), own.Address));
                EvidenceWatcher.SawPolled(pruned, Att(own, Text(pruned, 9, 1_000)));
                Assert.Equal(0, Raised);
                Assert.Equal(0, SigningRecord.SilencedThrough());

                // A height still kept, where the record holds no such text: alarmed.
                var kept = prunedBelow + 5;
                EvidenceWatcher.SawPolled(kept, Att(own, Text(kept, 9, 1_000)));
                Assert.Equal(1, Raised);
                Assert.Equal(kept + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
            }
            finally
            {
                SigningRecord.DurableForTests = null;
                Globals.SlashableMessageV2Height = v2;
                Globals.LastBlock = realTip;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// What the alarm reads at a height and by which path: a forged certificate entry under this node's address (its
        /// signature by another key) and a block below the V2 height raise nothing; every claim at a height counts, a released
        /// earlier one of a re-sign chain too, so replaying any of them raises nothing; a claim made under another key (the
        /// operator switched keys) does not hide this key's text, and the old key's own text is not this node's. Texts the
        /// collector polled are read as the store's are; a valid certificate entry the record lacks is read too.
        /// </summary>
        [Fact]
        public async Task TheAlarmReadsEveryClaimByItsSigner_AndOnlyVerifiedTexts_ThroughEachPath()
        {
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var (own, old) = (_members[0], _members[1]);
                var store = AttestationGuard.ResetForTests();   // the record in memory, as AttestationGuard's other tests keep it
                Globals.ValidatorAddress = own.Address;
                OwnKeyAlarm.ForgetForTests();
                var (h, below) = (Tip + 1, Tip);
                var (released, resigned, underOld) = (Text(h, 1, 1_000), Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000) }), Text(below, 3, 1_002));
                store.Save(new AttestationGuard.SignedHeight
                {
                    Id = h, Hash = Hash(2), Timestamp = 1_001,
                    Claims = new()
                    {
                        new() { Hash = Hash(1), Time = 1_000, Text = released, Signature = "s1", Signer = own.Address, Released = true },
                        new() { Hash = Hash(2), Time = 1_001, Text = resigned, Signature = "s2", Signer = own.Address },
                    },
                }, replace: true);
                store.Save(new AttestationGuard.SignedHeight
                {
                    Id = below, Hash = Hash(3), Timestamp = 1_002,
                    Claims = new() { new() { Hash = Hash(3), Time = 1_002, Text = underOld, Signature = "s3", Signer = old.Address } },
                }, replace: true);
                AttestationGuard.ForgetMemoryForTests();

                // A block below the V2 height carries no text to read.
                var hb = h + 1;
                var valid = Att(own, Text(hb, 4, 1_003));
                var v2 = Globals.SlashableMessageV2Height;
                Globals.SlashableMessageV2Height = long.MaxValue;
                EvidenceWatcher.SawBlock(CertifiedBy(hb, valid));
                Globals.SlashableMessageV2Height = v2;
                // A certificate entry under this node's address, signed by another key: anyone passing the block on can add it.
                var forged = new CasterAttestation { CasterAddress = own.Address, Text = Text(hb, 5, 1_004), Signature = SignatureService.CreateSignature(Text(hb, 5, 1_004), old.Key, old.Pub), Timestamp = TimeUtil.GetTime() };
                EvidenceWatcher.SawBlock(CertifiedBy(hb, forged));
                // Each claim of a re-sign chain, the released earlier one too, replayed.
                EvidenceWatcher.SawPolled(h, Att(own, released));
                EvidenceWatcher.SawPolled(h, Att(own, resigned));
                // The old key's text is not this node's.
                EvidenceWatcher.SawPolled(below, Att(old, underOld));
                Assert.Equal(0, Raised);
                Assert.Equal(0, SigningRecord.SilencedThrough());

                // The same text signed by this node's key: the claim under the old key does not hide it.
                EvidenceWatcher.SawPolled(below, Att(own, underOld));
                Assert.Equal(1, Raised);
                Assert.Equal(below, (long)Alarm()["LastHeight"]!);
                Assert.Equal(below + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());

                // A valid certificate entry the record lacks: the silence grows to it (the alarm still waits, so not raised again).
                EvidenceWatcher.SawBlock(CertifiedBy(hb, valid));
                Assert.Equal(1, Raised);
                Assert.Equal(hb, (long)Alarm()["LastHeight"]!);
                Assert.Equal(hb + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
            }
            finally
            {
                AttestationGuard.UseDatabaseStoreForTests();
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// A silence write that fails before the record holds it: this process refuses through the same heights (and only those)
        /// while the write keeps failing, the text is not remembered, so each sighting tries again without a second alarm, and
        /// the first sighting after storage recovers writes the silence; only then is the text remembered.
        /// </summary>
        [Fact]
        public async Task AFailedOwnKeySilenceWrite_KeepsTheNodeRefusingThroughItsScope_AndTheNextSightingWritesIt()
        {
            var writes = 0;
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                SignOwnKeyAs(own);
                var h = Tip + 1;
                var text = Att(own, Text(h, 7, 1_000));

                SigningRecord.BeforeWriteForTests = _ => { writes++; throw new IOException("disk full"); };
                Assert.True(ConsensusAttestationStore.TryAdd(h, own.Address, Hash(7), text, out _));
                Assert.Equal(1, writes);
                Assert.Equal(0, StoredSilence()?.AlarmThrough ?? 0);
                Assert.Contains("own-key alarm", SigningRecord.Refusal(h));
                Assert.Contains("held in this process", SigningRecord.Refusal(h + SigningRecord.RestartFloorBlocks));
                Assert.Null(SigningRecord.Refusal(h + SigningRecord.RestartFloorBlocks + 1));
                Assert.Equal(h + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
                Assert.Null(AttestationGuard.SignFor(Next(), out var why));
                Assert.Contains("own-key alarm", why);
                Assert.Equal(1, Raised);
                Assert.Equal(-1, (long)Alarm()["LastSilencedThrough"]!);

                // Still failing: the next sighting tries the write again and raises no second alarm.
                EvidenceWatcher.SawPolled(h, text);
                Assert.Equal(2, writes);
                Assert.Equal(1, Raised);
                Assert.Contains("held in this process", SigningRecord.Refusal(h));

                // Storage recovers: the next sighting writes the silence, through the same heights, in the same epoch.
                SigningRecord.BeforeWriteForTests = _ => writes++;
                EvidenceWatcher.SawPolled(h, text);
                Assert.Equal(3, writes);
                var row = StoredSilence()!;
                Assert.Equal((h + SigningRecord.RestartFloorBlocks, ChainEpochs.EpochAt(Globals.ChainEpochList, h)), (row.AlarmThrough, row.AlarmEpoch));
                Assert.Contains("own-key alarm", SigningRecord.Refusal(h + SigningRecord.RestartFloorBlocks));
                Assert.DoesNotContain("held in this process", SigningRecord.Refusal(h + SigningRecord.RestartFloorBlocks));
                Assert.Equal(1, Raised);
                Assert.Equal(h + SigningRecord.RestartFloorBlocks, (long)Alarm()["LastSilencedThrough"]!);

                // Remembered now: a further sighting writes nothing.
                EvidenceWatcher.SawPolled(h, text);
                Assert.Equal(3, writes);
            }
            finally
            {
                SigningRecord.BeforeWriteForTests = null;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// The alarm is on disk once raised: the last flush comes after its row is written, and a reopened config database holds
        /// it. A flush that fails is reported on the snapshot (Unsaved) and the alarm is still read from this process; the next
        /// snapshot after storage recovers writes it again.
        /// </summary>
        [Fact]
        public async Task TheOwnKeyAlarmIsOnDiskWhenRaised_AndAFailedFlushIsReportedAndWrittenAgain()
        {
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                SignOwnKeyAs(own);
                OwnKeyAlarm.AlarmRow? Stored() => DbContext.DB_Config.GetCollection<OwnKeyAlarm.AlarmRow>(OwnKeyAlarm.Collection).FindById(1);

                var h = Tip + 1;
                long? raisedAtLastFlush = null;
                SigningRecord.DurableForTests = () => { raisedAtLastFlush = Stored()?.Raised; DbContext.DB_Config.Checkpoint(); return true; };
                Assert.True(ConsensusAttestationStore.TryAdd(h, own.Address, Hash(7), Att(own, Text(h, 7, 1_000)), out _));
                Assert.Equal(1, raisedAtLastFlush);
                SigningRecord.DurableForTests = null;

                var path = GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_CONFIG;
                DbContext.DB_Config.Dispose();
                DbContext.DB_Config = new LiteDB.LiteDatabase(new LiteDB.ConnectionString { Filename = path, Connection = LiteDB.ConnectionType.Direct, ReadOnly = false });
                var row = Stored()!;
                Assert.Equal((1L, "attestation", h, h + SigningRecord.RestartFloorBlocks), (row.Raised, row.LastKind, row.LastHeight, row.LastSilencedThrough));
                Assert.False((bool)Alarm()["Unsaved"]!);

                // A flush that fails after the silence is written: reported, and the alarm still reads from this process.
                var flushes = 0;
                SigningRecord.DurableForTests = () => ++flushes == 1;
                Assert.True(ConsensusAttestationStore.TryAdd(h + 1, own.Address, Hash(8), Att(own, Text(h + 1, 8, 1_001)), out _));
                Assert.Equal(2, flushes);
                Assert.Equal(h + 1 + SigningRecord.RestartFloorBlocks, StoredSilence()!.AlarmThrough);
                var alarm = Alarm();
                Assert.True((bool)alarm["Unsaved"]!);
                Assert.Equal(h + 1, (long)alarm["LastHeight"]!);

                // Storage recovers: the next snapshot writes it.
                SigningRecord.DurableForTests = null;
                alarm = Alarm();
                Assert.False((bool)alarm["Unsaved"]!);
                Assert.Equal(h + 1, Stored()!.LastHeight);
            }
            finally
            {
                SigningRecord.DurableForTests = null;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// Finality votes too are never kept as evidence against this node's own key: its double vote makes no pair, while the
        /// same two texts make one once the key is not this node's.
        /// </summary>
        [Fact]
        public async Task AnOwnKeyFinalityDoubleVote_IsNeverKeptAsEvidence()
        {
            var priorValidator = Globals.ValidatorAddress;
            try
            {
                await StartFinality(4);
                await AdvanceThrough(At(F + 4));
                FinalityVote Parsed(string text) { Assert.True(FinalityVote.TryParse(text, out var v, out var e), e); return v!; }
                string Sig(string text) => SignatureService.CreateSignature(text, _voter.Key, _voter.Pub);
                var (a, b) = (FinalityText(_voter, F, F + 4, fork: 0), FinalityText(_voter, F, F + 4, fork: 1));

                Globals.ValidatorAddress = _voter.Address;
                EvidenceWatcher.SawFinalityVote(Parsed(a), Sig(a));
                EvidenceWatcher.SawFinalityVote(Parsed(b), Sig(b));
                Assert.Empty(EvidenceWatcher.HeldPairs());

                Globals.ValidatorAddress = Signers[0].Address;
                var c = FinalityText(_voter, F, F + 4, fork: 2);
                EvidenceWatcher.SawFinalityVote(Parsed(c), Sig(c));
                Assert.Equal(DoubleKey(_voter, F + 4), Assert.Single(EvidenceWatcher.HeldPairs()).Key);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// The alarm's silence is never lowered once the tip passes it: a text at h silences through h + 13; at tip h + 14 a
        /// new text at h - 1 (silence through h + 12) keeps h + 13, so after a rollback to h + 12 height h + 13 is still
        /// refused. The same holds for a silence held in this process because its write failed.
        /// </summary>
        [Fact]
        public async Task AnOwnKeySilence_IsNeverLoweredAfterTheTipPassesIt_SoARollbackStillRefusesIt()
        {
            var realTip = Globals.LastBlock;
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                realTip = Globals.LastBlock;
                VfxBlock TipAt(long height) => new() { Height = height, Hash = Hash(90 + (int)(height % 5)), PrevHash = Hash(89), Timestamp = realTip.Timestamp + 1 };

                foreach (var failing in new[] { false, true })
                {
                    SignOwnKeyAs(own);
                    Globals.LastBlock = realTip;
                    if (failing) SigningRecord.BeforeWriteForTests = _ => throw new IOException("disk full");
                    var h = Tip + 1;
                    EvidenceWatcher.SawPolled(h, Att(own, Text(h, 7, 1_000)));
                    Assert.Equal(h + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());

                    // The tip passes the silence; a new text one height lower asks only for h + 12.
                    Globals.LastBlock = TipAt(h + SigningRecord.RestartFloorBlocks + 1);
                    EvidenceWatcher.SawPolled(h - 1, Att(own, Text(h - 1, 8, 1_001)));
                    Assert.Equal(h + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
                    if (!failing) Assert.Equal(h + SigningRecord.RestartFloorBlocks, StoredSilence()!.AlarmThrough);

                    // A rollback to h + 12: h + 13 is still refused.
                    Globals.LastBlock = TipAt(h + SigningRecord.RestartFloorBlocks - 1);
                    Assert.Contains("own-key alarm", SigningRecord.Refusal(h + SigningRecord.RestartFloorBlocks));
                    Assert.Null(SigningRecord.Refusal(h + SigningRecord.RestartFloorBlocks + 1));
                    SigningRecord.BeforeWriteForTests = null;
                }
            }
            finally
            {
                SigningRecord.BeforeWriteForTests = null;
                Globals.LastBlock = realTip;
                ForgetOwnKey();
            }
        }

        /// <summary>
        /// The missing-record silence, counted after an operator's silence was set during the wait, keeps the operator's
        /// scope (every chain epoch) as it lengthens it: counting never narrows a stored silence to one epoch.
        /// </summary>
        [Fact]
        public async Task CountingTheMissingRecordSilence_NeverNarrowsAnOperatorsSilenceToOneEpoch()
        {
            var (priorWindow, priorSynced) = (Globals.SigningRecordBlocks, Globals.IsChainSynced);
            try
            {
                await StartTheChain(3);
                await Advance(3);
                SignOwnKeyAs(_members[0]);
                Globals.SigningRecordBlocks = 20;
                WipedRecord();
                Globals.IsChainSynced = false;
                Assert.Equal(Tip + 5, SigningRecord.Silence(Tip + 5, "operator"));
                Assert.Null(StoredSilence()!.CountedInEpoch);

                Globals.IsChainSynced = true;
                var countTip = Tip;
                Assert.Contains("no signing record at start", SigningRecord.Refusal(countTip + 1));
                var row = StoredSilence()!;
                Assert.Equal((countTip + 20, (long?)null), (row.SilencedThrough, row.CountedInEpoch));
                // A later chain epoch is still inside it.
                Globals.ChainEpochList = ChainEpochs.Parse($"{countTip + 2}:1");
                Assert.NotNull(SigningRecord.Refusal(countTip + 2));
            }
            finally
            {
                Globals.SigningRecordBlocks = priorWindow;
                Globals.IsChainSynced = priorSynced;
                Globals.ChainEpochList = _priorEpochs;
                ForgetOwnKey();
            }
        }

        private static async Task<(HttpStatusCode Status, string Body)> SendOperator<TStartup>(string path, string from = "127.0.0.1", bool withToken = true) where TStartup : class
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<TStartup>());
            var context = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = path;
                c.Request.Host = new HostString("localhost:7292");
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                if (withToken) c.Request.Headers[OperatorRoutes.TokenHeader] = OperatorRoutes.Token;
            });
            return ((HttpStatusCode)context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
        }

        /// <summary>
        /// The operator acknowledges the alarm on the wallet API's operator route, on this machine with the node's token only
        /// (no peer reaches it on the validator port); the silence is the same after it, and an acknowledgement with nothing
        /// waiting says so.
        /// </summary>
        [Fact]
        public async Task TheOperatorAcknowledgesTheOwnKeyAlarm_OnItsRouteOnly_AndTheSilenceStays()
        {
            var (priorApi, priorToken) = (Startup.APIEnabled, Globals.APIToken);
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var own = _members[0];
                SignOwnKeyAs(own);
                Startup.APIEnabled = true;
                Globals.APIToken = null;
                const string route = "/api/V1/AcknowledgeOwnKeyAlarm";

                var (status, body) = await SendOperator<Startup>(route);
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.False((bool)JObject.Parse(body)["Success"]!, body);

                var h = Tip + 1;
                Assert.True(ConsensusAttestationStore.TryAdd(h, own.Address, Hash(7), Att(own, Text(h, 7, 1_000)), out _));
                var through = SigningRecord.SilencedThrough();
                Assert.Equal(h + SigningRecord.RestartFloorBlocks, through);

                Assert.Equal(HttpStatusCode.Forbidden, (await SendOperator<Startup>(route, from: "203.0.113.7")).Status);
                Assert.Equal(HttpStatusCode.Forbidden, (await SendOperator<Startup>(route, withToken: false)).Status);
                Assert.Equal(HttpStatusCode.NotFound, (await SendOperator<StartupP2PCaster>("/valapi/validator/AcknowledgeOwnKeyAlarm", from: "203.0.113.7")).Status);
                Assert.True((bool)Alarm()["Waiting"]!);

                (status, body) = await SendOperator<Startup>(route);
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.True((bool)JObject.Parse(body)["Success"]!, body);
                Assert.False((bool)Alarm()["Waiting"]!);
                Assert.Equal(through, SigningRecord.SilencedThrough());
                Assert.Contains("own-key alarm", SigningRecord.Refusal(through));
                Assert.False((bool)JObject.Parse((await SendOperator<Startup>(route)).Body)["Success"]!);

                // The next one waits again, and the silence only grows.
                Assert.True(ConsensusAttestationStore.TryAdd(h + 1, own.Address, Hash(8), Att(own, Text(h + 1, 8, 1_001)), out _));
                Assert.True((bool)Alarm()["Waiting"]!);
                Assert.Equal(h + 1 + SigningRecord.RestartFloorBlocks, SigningRecord.SilencedThrough());
            }
            finally
            {
                Startup.APIEnabled = priorApi;
                Globals.APIToken = priorToken;
                ForgetOwnKey();
            }
        }
    }
}
