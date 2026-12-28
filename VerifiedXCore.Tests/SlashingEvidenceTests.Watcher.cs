using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
    /// E2, the watcher and inclusion: the mempool takes evidence only in its compact form, cheap checks first, one per offence
    /// and sixteen per signer, and penalises the relayer of evidence no node takes; a block built here takes at most four,
    /// one per offence, ahead of everything else; the watcher keeps on disk each slashable pair the attestation store, a
    /// block's certificate or an election record shows it, sends it from this node's account and again after the interval
    /// until the offence is recorded or its window passes, and counts two texts for one block as an alarm. Below the
    /// evidence height it keeps and sends nothing. Blocks are judged as before.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static CasterAttestation Att(V by, string text) => new()
        {
            CasterAddress = by.Address, Text = text, Signature = SignatureService.CreateSignature(text, by.Key, by.Pub), Timestamp = TimeUtil.GetTime(),
        };

        private static Transaction WithData(V from, JObject evidence, string data)
        {
            var tx = SlashingEvidence.BuildTransaction(from.Address, evidence);
            tx.Data = data;
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        private static async Task<(bool Ok, string Why, bool ForGood)> Admission(Transaction tx)
        {
            using var verdict = EvidenceAdmission.Watch();
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            return (ok, why, verdict.RefusedForGood);
        }

        private void UseWatcherAccount(V account)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = account.Address, PublicKey = account.Pub, PrivateKey = account.Key.secret.ToString("x") });
            Globals.ValidatorAddress = account.Address;
        }

        /// <summary>
        /// Padded, spread-out or oversized evidence is refused at admission before any signature or chain read, though a block
        /// may still carry it; a relayer of evidence refused for good is banned, one of evidence refused for timing is not.
        /// </summary>
        [Fact]
        public async Task TheMempoolRefusesPaddedEvidenceFirst_AndPenalisesOnlyTheRelayerOfEvidenceNoNodeTakes()
        {
            const string badRelayer = "203.0.113.9", lateRelayer = "203.0.113.10";
            var priorBanned = Globals.BannedIPs;
            Globals.BannedIPs = new System.Collections.Concurrent.ConcurrentDictionary<string, Peers>();
            try
            {
                await StartTheChain(3);
                await Advance(3);
                var k = _members[1];
                var h = Tip - 1;
                var good = Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001));
                var chainReads = 0;
                SlashingEvidence.BeforeChainReadForTests = () => chainReads++;

                var padded = (JObject)good.DeepClone();
                padded["Pad"] = new string('x', 2_000);
                var paddedTx = Sent(Signers[0], padded);
                var refused = await Admission(paddedTx);
                Assert.False(refused.Ok);
                Assert.Contains("only the fields", refused.Why);
                Assert.True(refused.ForGood);
                // Blocks are judged as before: the same transaction is valid in a block.
                Assert.True((await Verify(paddedTx, Tip + 1)).Ok);
                chainReads = 0; // that was the block's full check; the admission refusals below read nothing

                var spread = await Admission(WithData(Signers[0], good, good.ToString(Formatting.Indented)));
                Assert.Contains("compactly", spread.Why);
                var longSignature = (JObject)good.DeepClone();
                longSignature["B"]!["Signature"] = new string('s', SlashingEvidence.MaxAttestationEvidenceChars);
                Assert.Contains($"at most {SlashingEvidence.MaxAttestationEvidenceChars}", (await Admission(Sent(Signers[0], longSignature))).Why);
                // Before the sender's own signature: padded evidence signed by nobody is refused for its form.
                var unsigned = Sent(Signers[0], padded);
                unsigned.Signature = SignatureService.CreateSignature("not the hash", Signers[0].Key, Signers[0].Pub);
                Assert.Contains("only the fields", (await Admission(unsigned)).Why);
                Assert.Equal(0, chainReads);

                // A message its signer did not sign: refused for good, and its relayer is banned.
                var forged = (JObject)good.DeepClone();
                forged["B"]!["Signature"] = SignatureService.CreateSignature("another text", k.Key, k.Pub);
                var forgedTx = Sent(Signers[0], forged);
                using (var verdict = EvidenceAdmission.Watch())
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(forgedTx);
                    Assert.False(ok);
                    Assert.Contains("not signed by", why);
                    Assert.True(EvidenceAdmission.PenaliseRelayer(badRelayer, forgedTx, verdict, "test"));
                }
                Assert.True(Globals.BannedIPs.ContainsKey(badRelayer));

                // Recorded meanwhile: an honest relayer may have admitted it a moment before, so it costs nothing.
                Assert.True(await Take(Next(Sent(Signers[2], good))));
                var late = Sent(Signers[0], Pair(k, Text(h, 3, 1_002), Text(h, 4, 1_003)));
                using (var verdict = EvidenceAdmission.Watch())
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(late);
                    Assert.False(ok);
                    Assert.Contains("already recorded", why);
                    Assert.False(EvidenceAdmission.PenaliseRelayer(lateRelayer, late, verdict, "test"));
                }
                Assert.False(Globals.BannedIPs.ContainsKey(lateRelayer));
            }
            finally
            {
                BanService.UnbanPeer(badRelayer);
                BanService.UnbanPeer(lateRelayer);
                Globals.BannedIPs = priorBanned;
            }
        }

        /// <summary>At most sixteen evidences against one signer wait in the mempool; another signer's are not held back by them.</summary>
        [Fact]
        public async Task TheMempoolHoldsAtMostSixteenEvidencesPerSigner()
        {
            await StartTheChain(3);
            var k = _members[1];
            var pool = TransactionData.GetPool();
            for (var i = 0; i < SlashingEvidence.MaxRowsPerSigner; i++)
                pool.InsertSafe(Sent(Signers[i % Signers.Count], Pair(k, Text(200 + i, 1, 1_000), Text(200 + i, 2, 1_001))));
            Assert.Contains($"{SlashingEvidence.MaxRowsPerSigner} pieces of evidence", MempoolEvictionUtility.EvidencePendingRefusal(
                Sent(Signers[0], Pair(k, Text(300, 1, 1_000), Text(300, 2, 1_001)))));
            Assert.Contains("already waiting", MempoolEvictionUtility.EvidencePendingRefusal(
                Sent(Signers[0], Pair(k, Text(200, 3, 1_000), Text(200, 4, 1_001)))));
            Assert.Null(MempoolEvictionUtility.EvidencePendingRefusal(Sent(Signers[0], Pair(_members[2], Text(300, 1, 1_000), Text(300, 2, 1_001)))));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EvidenceNamingAStoredBody_TakesAReaderTurnAfterTheEvidenceCut(bool countingStoredBodies)
        {
            await StartTheChain(3);
            await Advance(3);
            var prior = (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight);
            try
            {
                Globals.StoredBodyReadCountHeight = Globals.VbtcV1RetirementHeight = countingStoredBodies ? 1 : long.MaxValue;
                var pair = Pair(_members[1], Text(Tip - 1, 1, 1_000), Text(Tip - 1, 2, 1_001));
                var plain = Sent(Signers[0], pair);
                var admission = await Admission(plain);
                Assert.True(admission.Ok, admission.Why);
                plain.TransactionRating = TransactionRating.A;
                var normal = new MempoolSizeUtility.BlockCut(new List<Transaction> { plain }, Globals.LastBlock.Hash);
                Assert.Same(plain, Assert.Single(normal.Order(MempoolSizeUtility.Lane.Priority)));
                var uid = Guid.NewGuid().ToString("N") + ":1";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, MinterAddress = Signers[0].Address, OwnerAddress = Signers[0].Address,
                    ContractData = VbtcTestContracts.BuildContractData(uid, Signers[0].Address, null, name: "Plain")
                });
                // Selection also handles rows read from the pool before their full check.
                // Evidence with this extra field can be ordered, but cannot pass admission.
                pair["ContractUID"] = uid;
                var named = Sent(Signers[0], pair);
                named.TransactionRating = TransactionRating.A;
                Assert.NotNull(SlashingEvidence.PendingOf(named));
                var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { named }, Globals.LastBlock.Hash);
                Assert.Empty(cut.Order(MempoolSizeUtility.Lane.Priority));
                var turn = Assert.Single(TransactionData.RestTurns(cut.Order(MempoolSizeUtility.Lane.Rest)));
                Assert.Same(named, turn.Tx);
                Assert.True(turn.ByPrice);
                Assert.False((await Admission(named)).Ok);
            }
            finally { (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight) = prior; }
        }

        /// <summary>
        /// A block built here takes at most four evidences, oldest first, one per offence, before the rest of the pool; the
        /// fifth waits for the next block.
        /// </summary>
        [Fact]
        public async Task ABlockBuiltHereTakesAtMostFourEvidences_OnePerOffence_AheadOfTheRest()
        {
            await StartTheChain(3);
            await Advance(6);
            var k = _members[1];
            var pool = TransactionData.GetPool();
            var senders = new[] { Signers[0], Signers[2], Signers[3], Casters[3], Casters[4] };
            var sent = new List<Transaction>();
            for (var i = 0; i < senders.Length; i++)
            {
                var tx = Sent(senders[i], Pair(k, Text(Tip - 1 - i, 1, 1_000), Text(Tip - 1 - i, 2, 1_001)));
                tx.Timestamp -= senders.Length - i; // oldest first
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, senders[i].Key, senders[i].Pub);
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, why);
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var poolWhy), poolWhy);
                sent.Add(tx);
            }

            var chosen = await TransactionData.ProcessTxPool();
            Assert.Equal(sent.Take(MempoolSizeUtility.MaxEvidencePerBlock).Select(t => t.Hash).OrderBy(x => x), chosen.Select(t => t.Hash).OrderBy(x => x));
            Assert.True(await Take(Next(chosen.ToArray())));
            Assert.Equal(MempoolSizeUtility.MaxEvidencePerBlock, SlashingEvidence.RowsFor(k.Address).Count);
            Assert.Equal(new[] { sent[^1].Hash }, (await TransactionData.ProcessTxPool()).Select(t => t.Hash));

            // Sizing alone: evidence first, one per offence, then the rest by rating.
            var ordinary = new Transaction { Hash = "ordinary", FromAddress = "xOrdinary", TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A, Timestamp = 1 };
            var last = sent[^1];
            var lastHeight = SlashingEvidence.PendingOf(last)!.MessageHeight;
            var twin = Sent(Signers[1], Pair(k, Text(lastHeight, 3, 1_000), Text(lastHeight, 4, 1_001)));
            twin.TransactionRating = TransactionRating.A;
            var sized = MempoolSizeUtility.SizeMempoolDown(new List<Transaction> { ordinary, twin, last });
            Assert.Equal(new[] { last.Hash, "ordinary" }, sized.Select(t => t.Hash));
        }

        /// <summary>
        /// The same block signed twice under one chain epoch raises the same-hash alarm; signed again after a release raised the
        /// chain's epoch (an honest re-sign under the new chain id) it does not.
        /// </summary>
        [Fact]
        public async Task TheSameBlockResignedUnderARaisedEpoch_RaisesNoSameHashAlarm()
        {
            await StartTheChain(3);
            await Advance(3);
            EvidenceWatcher.ForgetForTests();
            var k = _members[1];
            var h = Tip + 1;
            var prior = Globals.ChainEpochList;
            try
            {
                var before = Text(h, 3, 1_000);
                Globals.ChainEpochList = ChainEpochs.Parse($"{h}:1");
                var after = Text(h, 3, 1_001);
                Assert.NotEqual(before, after);
                EvidenceWatcher.Compare(h, k.Address, Att(k, before), Att(k, after));
                Assert.Equal(0, EvidenceWatcher.SameHashAlarms);
                EvidenceWatcher.Compare(h, k.Address, Att(k, after), Att(k, Text(h, 3, 1_002)));     // twice under one epoch
                Assert.Equal(1, EvidenceWatcher.SameHashAlarms);
            }
            finally { Globals.ChainEpochList = prior; }
        }

        /// <summary>
        /// The attestation store shows the watcher each caster's texts at a height: two blocks not a released re-sign become a
        /// pair kept on disk, a released re-sign does not, and two texts for one block raise the alarm once. The tick sends the
        /// pair from this node's account, one at a time, again after the interval, and forgets it once recorded. Below the
        /// evidence height nothing is kept or sent.
        /// </summary>
        [Fact]
        public async Task TheWatcherKeepsTheStoresSlashablePairs_SendsThemUntilRecorded_AndRaisesTheSameBlockAlarm()
        {
            var priorWindow = Globals.SigningRecordBlocks;
            try
            {
                await StartTheChain(3);
                await Advance(3);
                EvidenceWatcher.ForgetForTests();
                UseWatcherAccount(Signers[1]);
                var (k, m) = (_members[1], _members[2]);
                var h = Tip + 1; // no block holds it yet: a certificate's texts at a held height would pair with these

                // Below the gate: the store keeps both texts, the watcher nothing.
                Globals.EvidenceRecordHeight = long.MaxValue;
                Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(1), Att(k, Text(h, 1, 1_000)), out _));
                Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(2), Att(k, Text(h, 2, 1_001)), out _));
                Assert.False(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(1), Att(k, Text(h, 1, 1_009)), out _));
                Assert.Empty(EvidenceWatcher.HeldPairs());
                Assert.Equal(0, EvidenceWatcher.SameHashAlarms);
                Assert.Null(await EvidenceWatcher.TickAsync(DateTime.UtcNow));
                Globals.EvidenceRecordHeight = H1;

                // A released re-sign is no pair; a third block that names neither makes one.
                Assert.True(ConsensusAttestationStore.TryAdd(h, m.Address, Hash(1), Att(m, Text(h, 1, 1_000)), out _));
                Assert.True(ConsensusAttestationStore.TryAdd(h, m.Address, Hash(2), Att(m, Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000) })), out _));
                Assert.Empty(EvidenceWatcher.HeldPairs());
                Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(3), Att(k, Text(h, 3, 1_002)), out _));
                var pair = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(Key(k, h), pair.Key);
                // One pair per offence: a fourth block adds nothing.
                Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(4), Att(k, Text(h, 4, 1_003)), out _));
                Assert.Single(EvidenceWatcher.HeldPairs());

                // Two texts for one block: refused by the store, counted once as an alarm, never a pair.
                Assert.False(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(3), Att(k, Text(h, 3, 1_005)), out _));
                Assert.False(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(3), Att(k, Text(h, 3, 1_006)), out _));
                Assert.Equal(1, EvidenceWatcher.SameHashAlarms);
                Assert.Single(EvidenceWatcher.HeldPairs());

                // On disk: a restart forgets what the node held in memory, and the pair is still there.
                EvidenceWatcher.ForgetForTests();
                DbContext.CloseDB();
                DbContext.Initialize();
                Assert.Equal(Key(k, h), Assert.Single(EvidenceWatcher.HeldPairs()).Key);

                // Sent from this node's account; nothing more while it waits; again after the interval and its random part
                // (at most a quarter more) if it was dropped.
                Assert.Equal(TimeSpan.FromHours(1), EvidenceWatcher.ResubmitInterval);
                var start = DateTime.UtcNow;
                var first = await EvidenceWatcher.TickAsync(start);
                Assert.NotNull(first);
                var pool = TransactionData.GetPool();
                Assert.Equal(Signers[1].Address, pool.FindOne(x => x.Hash == first).FromAddress);
                Assert.Null(await EvidenceWatcher.TickAsync(start));
                pool.DeleteManySafe(x => x.Hash == first);
                Assert.Null(await EvidenceWatcher.TickAsync(start.AddMinutes(59)));
                var second = await EvidenceWatcher.TickAsync(start.AddMinutes(76));
                Assert.NotNull(second);
                Assert.Equal(2, Assert.Single(EvidenceWatcher.HeldPairs()).Submissions);

                // Mined at h: recorded, and the watcher keeps the pair, marked and unsent, until its window passes. The block's
                // certificate carries m's text for it, which with m's earlier text at h is m's offence, sent next.
                Assert.True(await Take(Next(pool.FindOne(x => x.Hash == second))));
                Assert.NotNull(SlashingEvidence.Row(Key(k, h)));
                var third = await EvidenceWatcher.TickAsync(start.AddHours(3));
                Assert.NotNull(third);
                var held = EvidenceWatcher.HeldPairs();
                Assert.True(held.Single(p => p.Key == Key(k, h)).Recorded);
                Assert.Equal(third, held.Single(p => p.Key == Key(m, h)).LastTransactionHash);

                // A pair whose window passes is dropped unsent, the recorded one with it.
                Globals.SigningRecordBlocks = Tip - h;
                Assert.Null(await EvidenceWatcher.TickAsync(start.AddHours(4)));
                Assert.Empty(EvidenceWatcher.HeldPairs());
            }
            finally
            {
                Globals.SigningRecordBlocks = priorWindow;
                EvidenceWatcher.ForgetForTests();
            }
        }

        /// <summary>A block's certificate against what the store holds: a losing block's attestation and the certificate's text make a pair.</summary>
        [Fact]
        public async Task TheWatcherComparesEachBlocksCertificate_WithTheStoresTexts()
        {
            await StartTheChain(3);
            await Advance(2);
            EvidenceWatcher.ForgetForTests();
            var j = _members[0];

            // Below the gate the block path reads nothing: no pair, no text kept.
            Globals.EvidenceRecordHeight = long.MaxValue;
            Assert.True(ConsensusAttestationStore.TryAdd(Tip + 1, j.Address, Hash(8), Att(j, Text(Tip + 1, 8, 1_000)), out _));
            Assert.True(await Take(Next()));
            Assert.Empty(EvidenceWatcher.HeldPairs());
            Assert.Equal(0, KeptTexts(Tip));
            Globals.EvidenceRecordHeight = H1;

            var h = Tip + 1;
            Assert.True(ConsensusAttestationStore.TryAdd(h, j.Address, Hash(9), Att(j, Text(h, 9, 1_000)), out _));
            Assert.Empty(EvidenceWatcher.HeldPairs());
            Assert.True(await Take(Next()));
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal(Key(j, h), pair.Key);
            var (ok, why) = await TransactionValidatorService.VerifyTX(Sent(Signers[0], JObject.Parse(pair.Evidence)));
            Assert.True(ok, why);
        }

        private static int KeptTexts(long height, string? signer = null) =>
            DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedText>(EvidenceWatcher.TextCollection).Find(t => t.Height == height).Count(t => signer == null || t.Signer == signer);

        /// <summary>The electorate of this chain's election taking effect at <paramref name="effective"/>, and the record it extends.</summary>
        private (VreeElection.ElectionEpoch Epoch, CasterMembershipRecord Prev) Electorate(long effective)
        {
            var epoch = VreeElection.EpochOnChainUncached(Election(effective, Epoch1, 0, "xC1", "xC2", "xC3"));
            Assert.NotNull(epoch);
            return (epoch!, MembershipChain.ChainBefore(effective)!.Last());
        }

        /// <summary>The record signed by <paramref name="by"/> alone (over another text when <paramref name="over"/> is given).</summary>
        private static CasterMembershipRecord SignedBy(CasterMembershipRecord r, V by, string? over = null)
        {
            var copy = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(r))!;
            copy.Signatures = new List<RecordSignature> { new() { SignerAddress = by.Address, Signature = SignatureService.CreateSignature(over ?? CasterMembershipStore.CanonicalPayload(r), by.Key, by.Pub) } };
            return copy;
        }

        /// <summary>
        /// Election records the node judges: the elector signatures the judgement verified are remembered, and an elector's two
        /// texts for one epoch and rung become a pair the check takes; a signature that does not verify is never remembered.
        /// Below the evidence height nothing is kept.
        /// </summary>
        [Fact]
        public async Task TheWatcherKeepsAnElectorsTwoTextsForOneRung_FromTheRecordsItJudges()
        {
            await StartTheChain(3);
            await Advance(12);
            EvidenceWatcher.ForgetForTests();
            var stall = Tip - 2;
            ElectionsFrom(stall);
            var effective = stall + 1;
            var culprit = Signers[1];
            var (epoch, prev) = Electorate(effective);
            Assert.Contains(culprit.Address, epoch.Electors.Keys);
            var a = epoch.Build(prev, 0, effective);
            var b = epoch.Build(prev, 0, effective + 1); // another text for rung 0

            Globals.EvidenceRecordHeight = long.MaxValue;
            Assert.Contains("signatures 1/", VreeElection.ContentRefusal(epoch, prev, SignedBy(a, culprit)));
            VreeElection.ContentRefusal(epoch, prev, SignedBy(b, culprit));
            Globals.EvidenceRecordHeight = H1;
            Assert.Empty(EvidenceWatcher.HeldPairs());
            Assert.Equal(0, EvidenceWatcher.ElectionTextsHeldForTests());

            // A forged signature is never remembered; the elector's two texts make the pair.
            Assert.Contains("invalid signature", VreeElection.ContentRefusal(epoch, prev, SignedBy(a, culprit, over: "forged")));
            Assert.Equal(0, EvidenceWatcher.ElectionTextsHeldForTests());
            VreeElection.ContentRefusal(epoch, prev, SignedBy(a, culprit));
            Assert.Equal(1, EvidenceWatcher.ElectionTextsHeldForTests());
            Assert.Empty(EvidenceWatcher.HeldPairs());
            VreeElection.ContentRefusal(epoch, prev, SignedBy(b, culprit));
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, Epoch1, 0), pair.Key);
            var (ok, why) = await TransactionValidatorService.VerifyTX(Sent(Signers[0], JObject.Parse(pair.Evidence)));
            Assert.True(ok, why);
        }

        /// <summary>What the watcher keeps never changes a judgement: a row of it the store can no longer read keeps no block that carries an election waiting.</summary>
        [Fact]
        public async Task ADamagedTextTheWatcherKept_LeavesTheJudgementOfAnElectionAsItIs()
        {
            await StartTheChain(3);
            await Advance(12);
            EvidenceWatcher.ForgetForTests();
            var stall = Tip - 2;
            ElectionsFrom(stall);
            var (epoch, prev) = Electorate(stall + 1);
            VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 0, stall + 1), Signers[1]));
            var key = SlashingEvidence.OffenceKey(Signers[1].Address, SlashingEvidence.ElectionKind, Epoch1, 0);
            StoreBufferPoolTests.DamageOnDisk(DbContext.RSRV_DB_CONFIG, EvidenceWatcher.ElectionCollection, key);
            EvidenceWatcher.ForgetForTests();

            using var watch = NodeStateFaultException.Watching();
            Assert.Contains("signatures 1/", VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 0, stall + 2), Signers[1])));
            Assert.False(watch.StoreFailed);
            Assert.Throws<NotSupportedException>(() => DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection).FindById(key)); // any other read of it is noted
            Assert.True(watch.StoreFailed);
        }

        /// <summary>
        /// Records carrying junk signatures, through the route a probe or an announcement uses, cost the watcher no
        /// verification (each costs the judgement its one, as before) and leave nothing remembered, so an elector's first
        /// real text is never pushed out: its second still pairs.
        /// </summary>
        [Fact]
        public async Task AJunkSignatureFlood_CostsTheWatcherNoVerification_AndLeavesTheFirstRealText()
        {
            await StartTheChain(3);
            await Advance(12);
            EvidenceWatcher.ForgetForTests();
            var stall = Tip - 2;
            ElectionsFrom(stall);
            var effective = stall + 1;
            var culprit = Signers[1];
            var (epoch, prev) = Electorate(effective);
            var a = epoch.Build(prev, 0, effective);
            var b = epoch.Build(prev, 0, effective + 1);
            VreeElection.ContentRefusal(epoch, prev, SignedBy(a, culprit));
            Assert.Equal(1, EvidenceWatcher.ElectionTextsHeldForTests());

            var verifies = 0;
            SignatureService.BeforeVerifyForTests = () => verifies++;
            var electors = epoch.Electors.Keys.OrderBy(x => x, StringComparer.Ordinal).Take(epoch.RatifyNeeded).ToList();
            const int floods = 200;
            for (var i = 0; i < floods; i++)
            {
                var junk = epoch.Build(prev, 0, effective + 2 + i % 5);
                junk.Signatures = electors.Select(e => new RecordSignature { SignerAddress = e, Signature = $"junk{i}.junk" }).ToList();
                Assert.Contains("invalid signature", VreeElection.ContentRefusal(epoch, prev, junk));
                var outsider = epoch.Build(prev, 0, effective + 2);
                outsider.Signatures = new List<RecordSignature> { new() { SignerAddress = $"xNotAnElector{i}", Signature = "junk.junk" } };
                Assert.Contains("not an elector", VreeElection.ContentRefusal(epoch, prev, outsider));
            }
            // One verification per junk record, the judgement's own first one; nothing for the watcher, nothing for an outsider.
            Assert.Equal(floods, verifies);
            Assert.Equal(1, EvidenceWatcher.ElectionTextsHeldForTests());
            SignatureService.BeforeVerifyForTests = null;

            VreeElection.ContentRefusal(epoch, prev, SignedBy(b, culprit));
            Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, Epoch1, 0), Assert.Single(EvidenceWatcher.HeldPairs()).Key);
        }

        /// <summary>
        /// An election text announced ahead of its effective height (rung 0 of a rotation is, by up to the handover) pairs
        /// when it is seen, and is sent once a block can take it.
        /// </summary>
        [Fact]
        public async Task AnElectionTextAnnouncedAheadOfItsHeight_Pairs_AndIsSentOnceABlockCanTakeIt()
        {
            await StartTheChain(3);
            await Advance(12);
            EvidenceWatcher.ForgetForTests();
            UseWatcherAccount(Signers[0]);
            var stall = Tip - 2;
            ElectionsFrom(stall);
            var culprit = Signers[1];
            var (epoch, prev) = Electorate(stall + 1);
            var ahead = Tip + 1 + VreeElection.HandoverBlocks;
            VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 0, ahead - 1), culprit));
            VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 0, ahead), culprit));
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal((ahead - 1, ahead), (pair.MessageHeight, pair.DueFromHeight));
            // Beyond the handover nothing is read.
            VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 0, ahead + 1), Signers[2]));
            VreeElection.ContentRefusal(epoch, prev, SignedBy(epoch.Build(prev, 0, ahead + 2), Signers[2]));
            Assert.Single(EvidenceWatcher.HeldPairs());

            var now = DateTime.UtcNow;
            Assert.Null(await EvidenceWatcher.TickAsync(now));
            Assert.Equal(0, Assert.Single(EvidenceWatcher.HeldPairs()).Submissions);
            await Advance((int)(ahead - (Tip + 1)));
            var sent = await EvidenceWatcher.TickAsync(now.AddMinutes(1));
            Assert.True(sent != null, Assert.Single(EvidenceWatcher.HeldPairs()).LastRefusal);
        }

        /// <summary>
        /// A text kept on disk pairs with one that arrives after a restart, when the attestation store holds nothing; the disk
        /// keeps each distinct text of the signer's there, up to its cap.
        /// </summary>
        [Fact]
        public async Task ATextArrivingAfterARestart_PairsWithTheOneKeptOnDisk()
        {
            await StartTheChain(3);
            await Advance(3);
            EvidenceWatcher.ForgetForTests();
            var k = _members[1];
            var h = Tip + 1; // no block holds it yet, so no certificate text of k's is kept there
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(1), Att(k, Text(h, 1, 1_000)), out _));
            Assert.Equal(1, KeptTexts(h, k.Address));
            Assert.Empty(EvidenceWatcher.HeldPairs());

            // A restart: what the node held in memory is gone, the disk is not.
            ConsensusAttestationStore.Prune(long.MaxValue);
            EvidenceWatcher.ForgetForTests();
            DbContext.CloseDB();
            DbContext.Initialize();
            Assert.Empty(ConsensusAttestationStore.GetForCaster(h, k.Address));

            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(2), Att(k, Text(h, 2, 1_001)), out _));
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal(Key(k, h), pair.Key);
            var (ok, why) = await TransactionValidatorService.VerifyTX(Sent(Signers[0], JObject.Parse(pair.Evidence)));
            Assert.True(ok, why);
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(3), Att(k, Text(h, 3, 1_002)), out _));
            Assert.Equal(3, KeptTexts(h, k.Address));
        }

        /// <summary>
        /// A signer re-signs twice at a height (A, then B giving up A, then C giving up A and B: no pair among them), and after
        /// a restart signs D giving up only A and B, which conflicts with C alone. The disk kept C, so D pairs with it. A signer
        /// keeps at most <see cref="EvidenceWatcher.MaxTextsPerSigner"/> texts there (one more than an honest signer can sign),
        /// and a height at most <see cref="EvidenceWatcher.MaxTextsPerHeight"/>.
        /// </summary>
        [Fact]
        public async Task AConflictWithALaterReSign_IsFoundAfterARestart_AndTheTextBoundsHold()
        {
            await StartTheChain(3);
            await Advance(3);
            EvidenceWatcher.ForgetForTests();
            var k = _members[1];
            var h = Tip + 1; // no block holds it yet, so no certificate text of k's is kept there
            var c = Text(h, 3, 1_002, gaveUp: new[] { (1, 1_000), (2, 1_001) });
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(1), Att(k, Text(h, 1, 1_000)), out _));
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(2), Att(k, Text(h, 2, 1_001, gaveUp: new[] { (1, 1_000) })), out _));
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(3), Att(k, c), out _));
            Assert.Empty(EvidenceWatcher.HeldPairs());
            Assert.Equal(3, KeptTexts(h, k.Address));

            ConsensusAttestationStore.Prune(long.MaxValue);
            EvidenceWatcher.ForgetForTests();
            DbContext.CloseDB();
            DbContext.Initialize();
            Assert.Empty(ConsensusAttestationStore.GetForCaster(h, k.Address));

            var d = Text(h, 4, 1_003, gaveUp: new[] { (1, 1_000), (2, 1_001) });
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(4), Att(k, d), out _));
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.Equal(Key(k, h), pair.Key);
            var evidence = JObject.Parse(pair.Evidence);
            Assert.Equal(new[] { c, d }.OrderBy(t => t, StringComparer.Ordinal), new[] { (string)evidence["A"]!["Text"]!, (string)evidence["B"]!["Text"]! }.OrderBy(t => t, StringComparer.Ordinal));
            var (ok, why) = await TransactionValidatorService.VerifyTX(Sent(Signers[0], evidence));
            Assert.True(ok, why);

            // The signer's cap: one text more than an honest signer signs at a height, however many it sends.
            Assert.Equal(AttestationV2.MaxGaveUp + 2, EvidenceWatcher.MaxTextsPerSigner);
            for (var block = 5; block < 5 + 2 * EvidenceWatcher.MaxTextsPerSigner; block++)
                ConsensusAttestationStore.TryAdd(h, k.Address, Hash(block), Att(k, Text(h, block, 1_000 + block)), out _);
            Assert.Equal(EvidenceWatcher.MaxTextsPerSigner, KeptTexts(h, k.Address));

            // The height's cap: a height holding its most texts keeps no more, from any signer.
            Assert.Equal(EvidenceWatcher.MaxTextsPerSigner * ConsensusAttestationStore.MaxPerHeight, EvidenceWatcher.MaxTextsPerHeight);
            var full = h - 1;
            var texts = DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedText>(EvidenceWatcher.TextCollection);
            for (var i = KeptTexts(full); i < EvidenceWatcher.MaxTextsPerHeight; i++)
                texts.Insert(new EvidenceWatcher.WatchedText { Id = $"{full}|xFiller{i}|{i}", Signer = $"xFiller{i}", Height = full, Text = $"filler{i}", Signature = "" });
            var j = _members[0];
            var before = KeptTexts(full, j.Address);
            Assert.True(ConsensusAttestationStore.TryAdd(full, j.Address, Hash(40), Att(j, Text(full, 40, 1_000)), out _));
            Assert.Equal(before, KeptTexts(full, j.Address));
            Assert.Equal(EvidenceWatcher.MaxTextsPerHeight, KeptTexts(full));
        }

        /// <summary>
        /// An elector's first election text is kept on disk: after a restart, its record with another text for the same epoch
        /// and rung still makes the pair. The kept text is forgotten once its window passes.
        /// </summary>
        [Fact]
        public async Task AnElectorsConflictingRecordAfterARestart_PairsWithTheFirstKeptOnDisk()
        {
            var priorWindow = Globals.SigningRecordBlocks;
            try
            {
                await StartTheChain(3);
                await Advance(12);
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 2;
                ElectionsFrom(stall);
                var effective = stall + 1;
                var culprit = Signers[1];
                var (epoch, prev) = Electorate(effective);
                var a = epoch.Build(prev, 0, effective);
                var b = epoch.Build(prev, 0, effective + 1);
                VreeElection.ContentRefusal(epoch, prev, SignedBy(a, culprit));
                Assert.Equal(1, EvidenceWatcher.ElectionTextsHeldForTests());
                Assert.Empty(EvidenceWatcher.HeldPairs());

                // A restart: what the node held in memory is gone, the disk is not.
                EvidenceWatcher.ForgetForTests();
                DbContext.CloseDB();
                DbContext.Initialize();
                Assert.Equal(1, EvidenceWatcher.ElectionTextsHeldForTests());

                VreeElection.ContentRefusal(epoch, prev, SignedBy(b, culprit));
                var pair = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, Epoch1, 0), pair.Key);
                Assert.Equal((effective, effective + 1), (pair.MessageHeight, pair.DueFromHeight));
                var (ok, why) = await TransactionValidatorService.VerifyTX(Sent(Signers[0], JObject.Parse(pair.Evidence)));
                Assert.True(ok, why);

                // Once the window passes the first text is forgotten with the pair.
                Globals.SigningRecordBlocks = Tip - effective;
                await EvidenceWatcher.TickAsync(DateTime.UtcNow);
                Assert.Equal(0, EvidenceWatcher.ElectionTextsHeldForTests());
                Assert.Empty(EvidenceWatcher.HeldPairs());
            }
            finally
            {
                Globals.SigningRecordBlocks = priorWindow;
                EvidenceWatcher.ForgetForTests();
            }
        }

        /// <summary>
        /// The chain records the pair's offence, and a rollback undoes the block that recorded it: the watcher, which kept the
        /// pair marked as recorded, sends it again at once.
        /// </summary>
        [Fact]
        public async Task ARollbackThatUndoesTheRecordedRow_MakesThePairDueAgainAtOnce()
        {
            await StartTheChain(3);
            await Advance(3);
            EvidenceWatcher.ForgetForTests();
            UseWatcherAccount(Signers[1]);
            var k = _members[1];
            var h = Tip;
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(1), Att(k, Text(h, 1, 1_000)), out _));
            Assert.True(ConsensusAttestationStore.TryAdd(h, k.Address, Hash(2), Att(k, Text(h, 2, 1_001)), out _));
            var start = DateTime.UtcNow;
            var first = await EvidenceWatcher.TickAsync(start);
            Assert.NotNull(first);
            Assert.True(await Take(Next(TransactionData.GetPool().FindOne(x => x.Hash == first))));
            Assert.Null(await EvidenceWatcher.TickAsync(start.AddMinutes(1)));
            Assert.True(Assert.Single(EvidenceWatcher.HeldPairs()).Recorded);

            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Null(SlashingEvidence.Row(Key(k, h)));
            var again = await EvidenceWatcher.TickAsync(start.AddMinutes(2));
            Assert.NotNull(again);
            var pair = Assert.Single(EvidenceWatcher.HeldPairs());
            Assert.False(pair.Recorded);
            Assert.Equal(2, pair.Submissions);
        }

        /// <summary>
        /// Evidence whose nonce another of its sender's transactions took is stale: it holds neither its offence (another
        /// sender's evidence of it is admitted, and the stale one dropped), nor its sender's next transaction, nor the watcher.
        /// </summary>
        [Fact]
        public async Task AStaleEvidence_HoldsNeitherItsOffence_NorItsSendersNextTransaction()
        {
            await StartTheChain(3);
            await Advance(4);
            EvidenceWatcher.ForgetForTests();
            var k = _members[1];
            var sender = Signers[0];
            var h = Tip - 1;
            var pool = TransactionData.GetPool();
            var stale = Sent(sender, Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001)));
            var taken = Sent(sender, Pair(k, Text(h - 1, 1, 1_000), Text(h - 1, 2, 1_001)));
            Assert.Equal(stale.Nonce, taken.Nonce);
            Assert.True(await Take(Next(taken)));
            pool.InsertSafe(stale);

            var other = Sent(Signers[2], Pair(k, Text(h, 3, 1_002), Text(h, 4, 1_003)));
            var admitted = await Admission(other);
            Assert.True(admitted.Ok, admitted.Why);
            Assert.Null(pool.FindOne(x => x.Hash == stale.Hash));

            pool.InsertSafe(stale);
            Assert.Equal(stale.Nonce + 1, AccountStateTrei.GetNextNonce(sender.Address));
            var next = Sent(sender, Pair(k, Text(h - 2, 1, 1_000), Text(h - 2, 2, 1_001)));
            Assert.Equal(stale.Nonce + 1, next.Nonce);
            var nextAdmitted = await Admission(next);
            Assert.True(nextAdmitted.Ok, nextAdmitted.Why);

            // The watcher sending from that account is not held back by it either.
            pool.InsertSafe(stale);
            UseWatcherAccount(sender);
            Assert.True(ConsensusAttestationStore.TryAdd(Tip, k.Address, Hash(1), Att(k, Text(Tip, 1, 1_000)), out _));
            Assert.True(ConsensusAttestationStore.TryAdd(Tip, k.Address, Hash(2), Att(k, Text(Tip, 2, 1_001)), out _));
            Assert.NotNull(await EvidenceWatcher.TickAsync(DateTime.UtcNow));
            Assert.Null(pool.FindOne(x => x.Hash == stale.Hash));
        }

        /// <summary>
        /// Two nodes with different lists of chain epochs (a custom testnet's come from its configuration) read another epoch
        /// in each other's texts: that refusal costs the relayer nothing, for attestations and election records alike.
        /// Another genesis is wrong on every node, and its relayer is banned.
        /// </summary>
        [Fact]
        public async Task NodesWithAnotherEpochList_DoNotBanEachOthersRelayers()
        {
            const string epochRelayer = "203.0.113.20", electionRelayer = "203.0.113.21", genesisRelayer = "203.0.113.22";
            var priorBanned = Globals.BannedIPs;
            Globals.BannedIPs = new System.Collections.Concurrent.ConcurrentDictionary<string, Peers>();
            try
            {
                await StartTheChain(3);
                await Advance(12);
                var k = _members[1];
                var h = Tip - 1;
                async Task<bool> Penalised(string ip, Transaction tx)
                {
                    using var verdict = EvidenceAdmission.Watch();
                    var (ok, _) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.False(ok);
                    return EvidenceAdmission.PenaliseRelayer(ip, tx, verdict, "test");
                }

                var epoch1 = ConsensusMessageFormatter.ChainId + ":1";
                var anotherEpoch = Sent(Signers[0], Pair(k, Text(h, 1, 1_000, chain: epoch1), Text(h, 2, 1_001, chain: epoch1)));
                Assert.Contains("another epoch", (await Admission(anotherEpoch)).Why);
                Assert.False(await Penalised(epochRelayer, anotherEpoch));

                var stall = Tip - 2;
                ElectionsFrom(stall);
                var a = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC3");
                var b = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC4");
                Globals.ChainEpochList = ChainEpochs.Parse("1:1");
                var signedElsewhere = TwoRecords(Signers[1], a, b);
                Globals.ChainEpochList = _priorEpochs;
                var election = Sent(Signers[0], signedElsewhere);
                Assert.Contains("not signed by", (await Admission(election)).Why);
                Assert.False(await Penalised(electionRelayer, election));

                var otherGenesis = ConsensusMessageFormatter.ChainIdAt(h).Replace(ConsensusMessageFormatter.NormalizeHash(Genesis), new string('f', 64));
                var anotherChain = Sent(Signers[0], Pair(k, Text(h, 1, 1_000, chain: otherGenesis), Text(h, 2, 1_001, chain: otherGenesis)));
                Assert.True((await Admission(anotherChain)).ForGood);
                Assert.True(await Penalised(genesisRelayer, anotherChain));
                Assert.False(Globals.BannedIPs.ContainsKey(epochRelayer));
                Assert.False(Globals.BannedIPs.ContainsKey(electionRelayer));
                Assert.True(Globals.BannedIPs.ContainsKey(genesisRelayer));
            }
            finally
            {
                foreach (var ip in new[] { epochRelayer, electionRelayer, genesisRelayer }) BanService.UnbanPeer(ip);
                Globals.BannedIPs = priorBanned;
            }
        }

        /// <summary>
        /// Admission refuses, before the sender's signature and any chain read, evidence of an offence already waiting in the
        /// pool, and evidence whose seat inputs the membership chain refused a moment before; neither for good.
        /// </summary>
        [Fact]
        public async Task AdmissionRefusesAWaitingOffence_AndARememberedSeatRefusal_BeforeAnySignatureOrChainRead()
        {
            await StartTheChain(3);
            await Advance(3);
            var k = _members[1];
            var h = Tip - 1;
            var waiting = Sent(Signers[0], Pair(k, Text(h, 1, 1_000), Text(h, 2, 1_001)));
            var (ok, why) = await TransactionValidatorService.VerifyTX(waiting);
            Assert.True(ok, why);
            waiting.TransactionRating = await TransactionRatingService.GetTransactionRating(waiting);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(waiting, TransactionData.GetPool(), out var poolWhy), poolWhy);

            var (chainReads, verifies) = (0, 0);
            SlashingEvidence.BeforeChainReadForTests = () => chainReads++;
            SignatureService.BeforeVerifyForTests = () => verifies++;
            var again = await Admission(Sent(Signers[2], Pair(k, Text(h, 3, 1_002), Text(h, 4, 1_003))));
            Assert.Contains("already waiting", again.Why);
            Assert.False(again.ForGood);
            Assert.Equal((0, 0), (chainReads, verifies));

            // A bonded validator that sat on no committee: the membership chain refuses it once, then memory does.
            var outsider = Signers[3];
            var first = await Admission(Sent(Signers[2], Pair(outsider, Text(h, 1, 1_000), Text(h, 2, 1_001))));
            Assert.Contains("Neither attestation names a committee", first.Why);
            Assert.Equal(1, chainReads);
            verifies = 0;
            var second = await Admission(Sent(Signers[1], Pair(outsider, Text(h, 5, 1_004), Text(h, 6, 1_005))));
            Assert.Contains("Neither attestation names a committee", second.Why);
            Assert.False(second.ForGood);
            Assert.Equal((1, 0), (chainReads, verifies));
            // Other seat inputs (another committee named) are judged afresh.
            await Admission(Sent(Signers[1], Pair(outsider, Text(h, 5, 1_004, committee: new string('d', 64)), Text(h, 6, 1_005))));
            Assert.Equal(2, chainReads);
        }

        /// <summary>
        /// Elections stall at <paramref name="stall"/> with <paramref name="extra"/> more electors than the chain's own
        /// validators, so a rung may replace more than 256 members. Restores the scheme-2 height with the returned action.
        /// </summary>
        private Action ManyElectors(long stall, int extra)
        {
            ElectionsFrom(stall);
            var own = VrfSeed.ActiveAt;
            var others = Enumerable.Range(0, extra).Select(i => new VerifiedXCore.Bitcoin.Models.VBTCValidator { ValidatorAddress = "x" + i.ToString("d33"), IPAddress = "10.0.0.2", RegistrationBlockHeight = 1, IsActive = true }).ToList();
            VrfSeed.ActiveAt = h => own(h).Concat(others).ToList();
            var priorReplace = Globals.VreeRungReplaceHeight;
            Globals.VreeRungReplaceHeight = 1;
            VreeElection.ClearCachesForTests();
            return () => Globals.VreeRungReplaceHeight = priorReplace;
        }

        /// <summary>
        /// A rung of an election with 300 more electors replacing 270 of them: two texts an elector signed for it, each a
        /// record the election rules give. The replaced members are in the text the signature covers, and evidence naming
        /// more than 256 of them is taken by a block.
        /// </summary>
        private (VreeElection.ElectionEpoch Epoch, CasterMembershipRecord Prev, CasterMembershipRecord A, CasterMembershipRecord B) ManyReplaced(long effective, V elector)
        {
            var (epoch, prev) = Electorate(effective);
            Assert.True(epoch.Ranked.Count > 300);
            var replaced = epoch.Ranked.Where(a => a != elector.Address).Take(270).ToList();
            var a = epoch.Build(prev, 60, effective, replaced);
            var b = epoch.Build(prev, 60, effective + 1, replaced);
            Assert.Equal(VreeElection.SchemeVersionV2, a.SchemeVersion);
            Assert.Equal(270, a.Replaced.Count);
            Assert.Null(VreeElection.ReplacedRefusal(epoch.Ranked, 60, a.Replaced));
            return (epoch, prev, SignedBy(a, elector), SignedBy(b, elector));
        }

        /// <summary>
        /// Two records an elector signed for one rung that replaces 270 members, seen by the watcher as it sees any record
        /// (the election's judgement of it): it pairs them, a block and the mempool take the evidence, and the next tick
        /// sends it. Before, the watcher could not read the first record back, and admission refused the evidence for good.
        /// </summary>
        [Fact]
        public async Task TheWatcher_PairsAndSendsTwoTextsOfARungReplacingMoreThan256Members()
        {
            await StartTheChain(3);
            await Advance(12);
            EvidenceWatcher.ForgetForTests();
            UseWatcherAccount(Signers[0]);
            var stall = Tip - 2;
            var restore = ManyElectors(stall, 300);
            try
            {
                var culprit = Signers[1];
                var (epoch, prev, a, b) = ManyReplaced(stall + 1, culprit);
                VreeElection.ContentRefusal(epoch, prev, a);
                VreeElection.ContentRefusal(epoch, prev, b);
                var pair = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, Epoch1, 60), pair.Key);
                var evidence = JObject.Parse(pair.Evidence);
                Assert.Equal(270, ((JArray)evidence["A"]!["Record"]!["Replaced"]!).Count);

                var tx = Sent(Signers[2], evidence);
                Assert.True((await Verify(tx, Tip + 1)).Ok);                                   // a block takes it
                var admitted = await Admission(tx);
                Assert.True(admitted.Ok, admitted.Why);                                        // and so does the mempool

                var sent = await EvidenceWatcher.TickAsync(DateTime.UtcNow);
                Assert.NotNull(sent);
                Assert.Equal(sent, Assert.Single(EvidenceWatcher.HeldPairs()).LastTransactionHash);
                Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == sent));
            }
            finally { restore(); }
        }

        /// <summary>
        /// The operator's SubmitEvidence route, through the validator API's host and its body check: evidence naming 270
        /// replaced members is sent, as admission takes it. A replaced entry longer than an address is still refused, at
        /// admission and by blocks.
        /// </summary>
        [Fact]
        public async Task SubmitEvidence_TakesEvidenceOfARungReplacingMoreThan256Members_AsAdmissionDoes()
        {
            await StartTheChain(3);
            await Advance(12);
            var stall = Tip - 2;
            var restore = ManyElectors(stall, 300);
            try
            {
                var culprit = Signers[3];
                var (_, _, a, b) = ManyReplaced(stall + 1, culprit);
                var evidence = TwoRecords(culprit, Without(a), Without(b));
                evidence["A"]!["Signature"] = a.Signatures[0].Signature;
                evidence["B"]!["Signature"] = b.Signatures[0].Signature;
                Assert.True((await Verify(Sent(Signers[0], evidence), Tip + 1)).Ok);

                AccountData.GetAccounts().InsertSafe(new Account { Address = Signers[2].Address, PublicKey = Signers[2].Pub, PrivateKey = Signers[2].Key.secret.ToString("x") });
                var (code, answer) = await ValidatorApiHost.PostAsync("/valapi/Validator/SubmitEvidence", new JObject { ["FromAddress"] = Signers[2].Address, ["Evidence"] = evidence }, asOperator: true);
                Assert.Equal(System.Net.HttpStatusCode.OK, code);
                Assert.True(answer["Success"]!.Value<bool>(), answer.ToString());
                Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == answer["Hash"]!.Value<string>()));

                var junk = (JObject)evidence.DeepClone();
                junk["B"]!["Record"]!["Replaced"]![0] = new string('x', 65);
                var junkTx = Sent(Signers[0], junk);
                var refused = await Admission(junkTx);
                Assert.Contains("only the fields", refused.Why);
                Assert.True(refused.ForGood);
                Assert.False((await Verify(junkTx, Tip + 1)).Ok);
            }
            finally { restore(); }
        }

        /// <summary>The record with no signatures, as evidence carries it.</summary>
        private static CasterMembershipRecord Without(CasterMembershipRecord r)
        {
            var copy = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(r))!;
            copy.Signatures = new List<RecordSignature>();
            return copy;
        }

        /// <summary>
        /// Election evidence in the mempool carries records with no signatures and text fields within their bounds; a block may
        /// still carry either, as before.
        /// </summary>
        [Fact]
        public async Task ElectionEvidenceAtAdmission_CarriesNoRecordSignatures_AndBoundedFields()
        {
            await StartTheChain(3);
            await Advance(12);
            var stall = Tip - 2;
            ElectionsFrom(stall);
            var culprit = Signers[1];
            var a = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC3");
            var b = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC4");
            Assert.True((await Admission(Sent(Signers[0], TwoRecords(culprit, a, b)))).Ok);

            var signed = TwoRecords(culprit, a, b);
            signed["A"]!["Record"]!["Signatures"] = new JArray(new JObject { ["SignerAddress"] = culprit.Address, ["Signature"] = new string('s', 5_000) });
            var withSignatures = Sent(Signers[0], signed);
            var refused = await Admission(withSignatures);
            Assert.Contains("no signatures", refused.Why);
            Assert.True(refused.ForGood);
            Assert.True((await Verify(withSignatures, Tip + 1)).Ok);

            var padded = Election(stall + 1, Epoch1, 0, "xC1", "xC2", "xC4");
            padded.Casters[0].PeerIP = new string('1', 46); // outside the signed text, so the signature still holds
            var paddedTx = Sent(Signers[0], TwoRecords(culprit, a, padded));
            Assert.Contains("only the fields", (await Admission(paddedTx)).Why);
            Assert.True((await Verify(paddedTx, Tip + 1)).Ok);
            var longHash = TwoRecords(culprit, a, b);
            longHash["B"]!["Record"]!["RecordHash"] = new string('a', 65);
            Assert.Contains("only the fields", (await Admission(Sent(Signers[0], longHash))).Why);
        }
    }
}
