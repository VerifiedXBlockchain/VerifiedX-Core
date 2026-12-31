using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The first block under an elected committee is certified by that committee: each caster puts the election it holds
    /// on the block it certifies, where the block carries none. The record is outside the block's hash, and a producer's
    /// draft carries none, so a block fetched from its producer is taken without any record it was served with: also a
    /// ratified election of another rung than the one the casters hold.
    /// Here an election two thirds of the electorate signed takes effect at the next block, this node is one of the five
    /// elected casters and the other four sign the copy they fetch as this node's own code has it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ElectedCommitteeFirstBlockTests : BtcAttestTestBase
    {
        private const string ProducerIp = "10.7.0.1";

        private readonly bool _priorSynced = Globals.IsChainSynced, _priorCaster = Globals.IsBlockCaster;
        private readonly string _priorAddress = Globals.ValidatorAddress, _priorChainRef = BlockchainData.ChainRef, _priorAnchor = Globals.MembershipAnchorRecordHash;
        private readonly long _priorCert = Globals.CertEnforceHeight, _priorChain = Globals.MembershipChainHeight, _priorVree = Globals.VreeActivationHeight;
        private readonly long _priorSeed = Globals.VrfSeedHeight, _priorV2 = Globals.SlashableMessageV2Height;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly ConcurrentDictionary<string, NetworkValidator> _priorValidators = Globals.NetworkValidators;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly Func<string, long, Task<MembershipRecordResponse?>> _priorFetch = CasterDiscoveryService.FetchMembershipResponse;
        private readonly Func<long, string?> _priorHashAt = VrfSeed.BlockHashAt;
        private readonly Func<long, List<VBTCValidator>> _priorActiveAt = VrfSeed.ActiveAt;
        private readonly Func<string, long, bool> _priorEligible = VreeElection.ElectorEligible;
        private readonly Func<long, VfxBlock?> _priorBlockAt = VreeElection.BlockAt;
        private readonly Func<long, string?> _priorStoredHashAt = VreeElection.HashAt;
        private readonly Func<long, long?> _priorTimeAt = VreeElection.TimeAt;
        private readonly List<V> _outgoing = Enumerable.Range(0, 5).Select(_ => NewKey()).ToList();
        private readonly List<V> _candidates = Enumerable.Range(0, 8).Select(_ => NewKey()).ToList();
        private CasterMembershipRecord _old = null!, _elected = null!;
        private List<V> _peers = null!;
        private V _producer = null!;

        public ElectedCommitteeFirstBlockTests() : base(realMainnetRules: false)
        {
            Globals.IsChainSynced = true;
            Globals.IsBlockCaster = true;
            Globals.NetworkValidators = new ConcurrentDictionary<string, NetworkValidator>();
            BlockchainData.ChainRef = "test-chain";
            BlockDownloadService.BlockDict.Clear();
            BlockcasterNode.ForgetUndeliveredWinners();
            ProofUtility.ForgetRefusedBlockProducersInMemory();
            CasterMembershipStore.InvalidateCache();
            MembershipChain.ResetForTests();
            ValidatorMembershipPull.ResetForTests();
            CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(null); // no peer answers a pull of the record
        }

        public override void Dispose()
        {
            VrfSeed.BlockHashAt = _priorHashAt;
            VrfSeed.ActiveAt = _priorActiveAt;
            VreeElection.ElectorEligible = _priorEligible;
            VreeElection.BlockAt = _priorBlockAt;
            VreeElection.HashAt = _priorStoredHashAt;
            VreeElection.TimeAt = _priorTimeAt;
            Globals.VrfSeedHeight = _priorSeed;
            Globals.SlashableMessageV2Height = _priorV2;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            VrfSeed.ClearCacheForTests();
            VreeElection.ClearCachesForTests();
            VreeService.ResetForTests();
            CarriedRecordCompletion.ResetForTests();
            CasterDiscoveryService.FetchMembershipResponse = _priorFetch;
            ValidatorMembershipPull.ResetForTests();
            AttestationGuard.ResetForTests();
            ConsensusAttestationStore.Prune(long.MaxValue);
            BlockDownloadService.BlockDict.Clear();
            BlockcasterNode.ForgetUndeliveredWinners();
            Globals.CasterApprovedBlockHashDict.Clear();
            Globals.CasterRoundDict.Clear();
            Globals.HttpClientFactory = _priorFactory;
            Globals.NetworkValidators = _priorValidators;
            Globals.BlockCasters = _priorCasters;
            Globals.CertEnforceHeight = _priorCert;
            Globals.MembershipChainHeight = _priorChain;
            Globals.MembershipAnchorRecordHash = _priorAnchor;
            Globals.VreeActivationHeight = _priorVree;
            Globals.ValidatorAddress = _priorAddress;
            Globals.IsBlockCaster = _priorCaster;
            Globals.IsChainSynced = _priorSynced;
            BlockchainData.ChainRef = _priorChainRef;
            ProofUtility.ClearProofGenerationCache();
            ProofUtility.ForgetRefusedBlockProducersInMemory();
            CasterMembershipStore.InvalidateCache();
            MembershipChain.ResetForTests();
            base.Dispose();
        }

        private static string Sha(string text)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        private static void Hold(CasterMembershipRecord r)
        {
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(r.RecordSeq, r);
            CasterMembershipStore.InvalidateCache();
        }

        /// <summary>
        /// A committee is leaving and a ratified election takes effect at the next block. <paramref name="chain"/>: the
        /// membership chain runs, from block 90. <paramref name="namedCommittee"/>: attestations name the committee they are
        /// made under. <paramref name="heldRung"/>: the rung of the election the casters hold.
        /// </summary>
        private async Task StartAtAnElection(bool chain, bool namedCommittee, int heldRung = 0, bool held = true)
        {
            await Start();
            var tip = Globals.LastBlock;
            tip.Hash = Sha("tip");
            VrfSeed.BlockHashAt = h => h == tip.Height ? tip.Hash : Sha($"block-{h}");
            VreeElection.BlockAt = h => h == Globals.LastBlock.Height ? Globals.LastBlock : new VfxBlock { Height = h, Hash = VrfSeed.BlockHashAt(h)!, Timestamp = tip.Timestamp - 1_000 };
            VreeElection.HashAt = h => VreeElection.BlockAt(h)?.Hash;
            VreeElection.TimeAt = h => VreeElection.BlockAt(h)?.Timestamp;
            VreeElection.ElectorEligible = (_, _) => true;
            var ip = 1;
            var active = _candidates.Select(v => (v, $"10.8.1.{ip++}")).Concat(Signers.Take(2).Select(v => (v, "")))
                .Select(x => new VBTCValidator { ValidatorAddress = x.v.Address, IPAddress = x.Item2, FrostPublicKey = x.v.Pub, RegistrationBlockHeight = -1, IsActive = true }).ToList();
            VrfSeed.ActiveAt = _ => active;
            Globals.VrfSeedHeight = tip.Height;
            Globals.VreeActivationHeight = 1;
            Globals.SlashableMessageV2Height = namedCommittee ? 1 : long.MaxValue;
            ConsensusMessageFormatter.UseGenesisForTests(Sha("genesis"));
            VrfSeed.ClearCacheForTests();
            VreeElection.ClearCachesForTests();
            VreeService.ResetForTests();
            CarriedRecordCompletion.ResetForTests();

            _old = new CasterMembershipRecord
            {
                RecordSeq = 3, EffectiveFromHeight = 50, PrevRecordHash = Sha("prev"), ChangeType = "Promotion",
                Casters = _outgoing.Select((m, i) => new CasterInfo { Address = m.Address, PeerIP = $"10.8.2.{i + 1}", PublicKey = m.Pub }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            _old.RecordHash = CasterMembershipStore.ComputeRecordHash(_old);
            Hold(_old);
            if (chain)
            {
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 90, Hash = Sha("block-90"), Transactions = new List<VfxTx>() });
                DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(
                    new MembershipChain.ChainRow { Id = 90, BlockHash = Sha("block-90"), IsRun = true, Records = new List<CasterMembershipRecord> { _old } });
                Globals.MembershipChainHeight = 90;
                Globals.MembershipAnchorRecordHash = _old.RecordHash;
            }
            MembershipChain.ResetForTests();
            Assert.Equal(chain, MembershipChain.ActiveAt(tip.Height + 1));

            _elected = Ratified(heldRung, null);
            _otherRung = Ratified(1 - heldRung, _elected.Casters[0].Address);
            // Not held: nobody has the election, and the next block is an ordinary one under the committee in force.
            if (held) Hold(_elected);
            Assert.Equal((held ? _elected : _old).RecordHash, CasterMembershipStore.GetForHeight(tip.Height + 1)!.RecordHash);

            var members = held ? _elected.Casters.Select(c => _candidates.First(v => v.Address == c.Address)).ToList()
                : _outgoing.OrderBy(o => o.Address, StringComparer.Ordinal).ToList();
            var self = members[0];
            _peers = members.Skip(1).ToList();
            AccountData.GetAccounts().InsertSafe(new Account { Address = self.Address, PublicKey = self.Pub, PrivateKey = self.Key.secret.ToString("x"), IsValidating = true });
            Globals.ValidatorAddress = self.Address;
            Globals.BlockCasters = new ConcurrentBag<Peers>(_peers.Select((c, i) => new Peers { ValidatorAddress = c.Address, PeerIP = $"10.8.0.{i + 1}" })
                .Append(new Peers { ValidatorAddress = self.Address, PeerIP = "10.8.0.9" }));
            Globals.CertEnforceHeight = 1;
            AttestationGuard.ResetForTests();
            ConsensusAttestationStore.Prune(long.MaxValue);

            var next = tip.Height + 1;
            _producer = Signers.Take(2).OrderBy(s => ProofUtility.ComputeVrf(s.Pub, next, tip.Hash).VrfNumber).First();
            Globals.NetworkValidators[_producer.Address] = new NetworkValidator { Address = _producer.Address, IPAddress = ProducerIp, PublicKey = _producer.Pub, IsFullyTrusted = true, LastSeen = TimeUtil.GetTime(), CheckFailCount = 0 };
            ProofUtility.ClearProofGenerationCache();
        }

        private CasterMembershipRecord _otherRung = null!;

        /// <summary>The election of one rung at the next block, signed by two thirds of its electorate (never by <paramref name="notBy"/>, this node, or the first seat of the rung itself).</summary>
        private CasterMembershipRecord Ratified(int rung, string? notBy)
        {
            var tip = Globals.LastBlock;
            var view = VreeElection.ViewAt(_old, tip.Height, tip.Hash, 400, CasterMembershipStore.GetBySeq, 400)!;
            var r = view.Build(rung);
            notBy ??= r.Casters[0].Address;
            var payload = CasterMembershipStore.CanonicalPayload(r);
            var electors = _candidates.Concat(Signers.Take(2)).Where(v => view.Epoch.Electors.ContainsKey(v.Address) && v.Address != notBy).Take(view.Epoch.RatifyNeeded).ToList();
            Assert.Equal(view.Epoch.RatifyNeeded, electors.Count);
            r.Signatures = electors.Select(m => new RecordSignature { SignerAddress = m.Address, Signature = SignatureService.CreateSignature(payload, m.Key, m.Pub) }).ToList();
            return r;
        }

        private VfxBlock Draft(Action<VfxBlock>? shape = null)
        {
            var height = Globals.LastBlock.Height + 1;
            var reward = new VfxTx { FromAddress = "Coinbase_BlkRwd", ToAddress = _producer.Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Amount = 0.0M };
            reward.Build();
            var block = new VfxBlock
            {
                Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = Globals.LastBlock.Hash, Validator = _producer.Address, ChainRefId = "test-chain",
                Transactions = new List<VfxTx> { reward }, Timestamp = TimeUtil.GetTime(), NumOfTx = 1, ValidatorAnswer = ProofUtility.ComputeVrf(_producer.Pub, height, Globals.LastBlock.Hash).ProofHash,
            };
            shape?.Invoke(block);
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, _producer.Key, _producer.Pub);
            return block;
        }

        /// <summary>An election that extends a record nobody holds.</summary>
        private CasterMembershipRecord ExtendsNothingHeld(long height)
        {
            var r = new CasterMembershipRecord
            {
                RecordSeq = 1_000_000, EffectiveFromHeight = height, PrevRecordHash = Sha("nobody's"), ChangeType = VreeElection.EmergencyElectionChangeType,
                SchemeVersion = 1, LapseHeight = height + VreeElection.TermBlocks, EpochHash = Globals.LastBlock.Hash,
                Casters = new List<CasterInfo> { new() { Address = _producer.Address, PeerIP = ProducerIp, PublicKey = _producer.Pub } },
            };
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            return r;
        }

        /// <summary>
        /// What the other casters sign for the block they fetched: each takes the copy as this node's fetch takes it, puts on
        /// the election it holds as a certifying caster does, and signs the text for that.
        /// </summary>
        private CasterAttestation PeerSigns(int i, string servedJson)
        {
            var copy = JsonConvert.DeserializeObject<VfxBlock>(servedJson)!;
            copy.MembershipRecord = null; // as the fetch from its producer takes it
            VreeElection.AttachRecord(copy);
            if (!ConsensusMessageFormatter.NamesTheChainAt(copy.Height))
                return new CasterAttestation { CasterAddress = _peers[i].Address, Signature = SignatureService.CreateSignature(
                    ConsensusMessageFormatter.FormatAttestationV1(copy.Height, copy.Hash, copy.Validator, copy.PrevHash), _peers[i].Key, _peers[i].Pub) };
            Assert.True(MembershipChain.TryCommitteeField(copy, out var committee));
            var text = AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(copy.Height), copy.Height, copy.Hash, copy.Validator, copy.PrevHash, copy.Timestamp,
                committee, new List<GaveUpEntry>(), AttestationV2.None));
            return new CasterAttestation { CasterAddress = _peers[i].Address, Signature = SignatureService.CreateSignature(text, _peers[i].Key, _peers[i].Pub), Text = text };
        }

        [Theory]
        [InlineData(true, true, "none")]
        [InlineData(true, true, "empty")]
        [InlineData(true, true, "extends-nothing-held")]
        [InlineData(true, true, "the-election")]
        [InlineData(true, true, "another-rung")]
        [InlineData(true, false, "none")]
        [InlineData(true, false, "empty")]
        [InlineData(true, false, "extends-nothing-held")]
        [InlineData(true, false, "the-election")]
        [InlineData(true, false, "another-rung")]
        [InlineData(false, false, "none")]
        [InlineData(false, false, "empty")]
        [InlineData(false, false, "extends-nothing-held")]
        [InlineData(false, false, "the-election")]
        [InlineData(false, false, "another-rung")]
        public async Task TheFirstBlockOfAnElectedCommittee_IsCertifiedUnderTheElectionTheCastersHold_WhateverRecordTheCopyServedCarries(bool chain, bool namedCommittee, string record)
        {
            await StartAtAnElection(chain, namedCommittee);
            await ServedWith(record);
        }

        /// <summary>The same where the casters hold the election's second rung and the copy served carries its first.</summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public async Task WhereTheCastersHoldAnotherRungThanTheCopyServedCarries_TheBlockIsCertifiedUnderTheirs(bool chain, bool namedCommittee)
        {
            await StartAtAnElection(chain, namedCommittee, heldRung: 1);
            await ServedWith("another-rung");
        }

        private async Task ServedWith(string record)
        {
            var height = Globals.LastBlock.Height + 1;
            var draft = Draft();
            draft.MembershipRecord = record switch
            {
                "none" => null,
                "empty" => new CasterMembershipRecord(),
                "extends-nothing-held" => ExtendsNothingHeld(height),
                "another-rung" => _otherRung,
                _ => _elected,
            };
            if (record == "another-rung")
            {
                Assert.NotEqual(_elected.RecordHash, _otherRung.RecordHash);
                Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(draft)); // a ratified election for this block, as the held one is
            }
            var served = JsonConvert.SerializeObject(draft);
            Globals.HttpClientFactory = new Node(served, (peer, hash) => hash == draft.Hash && peer >= 0 && peer < _peers.Count ? JsonConvert.SerializeObject(new[] { PeerSigns(peer, served) }) : "[]");

            var (taken, fetched) = await ProofUtility.VerifyValAvailability(ProducerIp, _producer.Address, height);
            Assert.True(taken);
            Assert.Null(fetched!.MembershipRecord);
            await BlockcasterNode.SettleAgreedRoundAsync(height, _producer.Address, _producer.Address, fetched, ProducerIp);

            Assert.True(Globals.LastBlock.Height == height, string.Join(" | ", BlockDiagnostics.RollbackSnapshot().OrderByDescending(r => r.TimeUtc).Take(3).Select(r => $"{r.Location} {r.Message}")));
            Assert.Equal(draft.Hash, Globals.LastBlock.Hash);
            Assert.Equal(_elected.RecordHash, Globals.LastBlock.MembershipRecord?.RecordHash);
        }

        // ── A certificate the copy served already carries ─────────────────────────────────────────────────────

        /// <summary>
        /// A certificate is outside the block's hash. A copy served with enough of the casters' attestations in one that names
        /// another block is certified from those attestations for this block, as the commit requires it, and committed. No
        /// caster answers a request for attestations here: the ones the copy carries are all there are.
        /// </summary>
        [Theory]
        [InlineData(true, true, "another-height")]
        [InlineData(true, false, "another-height")]
        [InlineData(false, true, "another-height")]
        [InlineData(false, false, "another-height")]
        [InlineData(true, true, "another-producer")]
        [InlineData(false, false, "another-parent")]
        [InlineData(true, true, "this-block")]
        [InlineData(true, false, "this-block")]
        [InlineData(false, true, "this-block")]
        [InlineData(false, false, "this-block")]
        public async Task ACopyServedWithTheCastersAttestations_IsCommitted_WhateverBlockItsCertificateNames(bool firstBlockOfTheElection, bool namedCommittee, string names)
        {
            await StartAtAnElection(chain: true, namedCommittee, held: firstBlockOfTheElection);
            var height = Globals.LastBlock.Height + 1;
            var draft = Draft();
            var asFetched = JsonConvert.SerializeObject(draft);
            draft.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = names == "another-height" ? 7 : height, BlockHash = draft.Hash,
                WinnerAddress = names == "another-producer" ? _peers[0].Address : draft.Validator,
                PrevHash = names == "another-parent" ? Sha("another") : draft.PrevHash,
                Attestations = Enumerable.Range(0, _peers.Count).Select(i => PeerSigns(i, asFetched)).ToList(),
            };
            Globals.HttpClientFactory = new Node(JsonConvert.SerializeObject(draft), (_, _) => "[]");

            var (taken, fetched) = await ProofUtility.VerifyValAvailability(ProducerIp, _producer.Address, height);
            Assert.True(taken);
            await BlockcasterNode.SettleAgreedRoundAsync(height, _producer.Address, _producer.Address, fetched, ProducerIp);

            Assert.True(Globals.LastBlock.Height == height, string.Join(" | ", BlockDiagnostics.RollbackSnapshot().OrderByDescending(r => r.TimeUtc).Take(3).Select(r => $"{r.Location} {r.Message}")));
            Assert.Equal(draft.Hash, Globals.LastBlock.Hash);
            Assert.Equal(height, Globals.LastBlock.ConsensusCertificate!.BlockHeight);
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(Globals.LastBlock));
            Assert.Equal(firstBlockOfTheElection ? _elected.RecordHash : null, Globals.LastBlock.MembershipRecord?.RecordHash);
        }

        /// <summary>A block that arrives from the network with such a certificate is completed the same way before it is validated.</summary>
        [Theory]
        [InlineData(true, "another-height")]
        [InlineData(false, "another-height")]
        [InlineData(true, "this-block")]
        public async Task ABlockReceivedWithTheCastersAttestations_IsCompletedForThisBlock(bool namedCommittee, string names)
        {
            await StartAtAnElection(chain: true, namedCommittee, held: false);
            var height = Globals.LastBlock.Height + 1;
            var block = Draft();
            var asFetched = JsonConvert.SerializeObject(block);
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = names == "another-height" ? 7 : height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = Enumerable.Range(0, _peers.Count).Select(i => PeerSigns(i, asFetched)).ToList(),
            };
            var before = block.ConsensusCertificate;
            Globals.HttpClientFactory = new Node(asFetched, (_, _) => "[]");

            await ConsensusCertificateHelper.TryCompleteCertificateAsync(block);

            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(block));
            Assert.Equal(names == "this-block", ReferenceEquals(before, block.ConsensusCertificate)); // a sound one is left as it is
        }

        // ── A block no caster signs ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// From the height attestations name their chain, a caster signs only a block whose time its hash binds, which asks for
        /// a hash on every transaction. A block whose reward transaction states none is its own hash and passes validation,
        /// and no caster signs it: it is not taken at the fetch, from its producer or from a caster. Below that height the
        /// casters sign it, and it is taken and committed.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockWithATransactionThatStatesNoHash_IsTakenOnlyWhereACasterSignsIt(bool namedCommittee)
        {
            await StartAtAnElection(chain: true, namedCommittee, held: false);
            var height = Globals.LastBlock.Height + 1;
            var draft = Draft(b => b.Transactions[0].Hash = "");
            Assert.Equal(draft.Hash, draft.GetBlockHash());
            Assert.True(await BlockValidatorService.ValidateBlock(JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(draft))!, false, validateOnly: true));
            var served = JsonConvert.SerializeObject(draft);
            Globals.HttpClientFactory = new Node(served, (peer, hash) => !namedCommittee && hash == draft.Hash && peer >= 0 && peer < _peers.Count ? JsonConvert.SerializeObject(new[] { PeerSigns(peer, served) }) : "[]");

            var (taken, fetched) = await ProofUtility.VerifyValAvailability(ProducerIp, _producer.Address, height);
            NodeHttp.PeerHandlerForTests = new CasterAnswers(served);
            VfxBlock? fromACaster;
            try { fromACaster = await CasterBlockFetch.TryFetchBlockAsync(new Peers { PeerIP = "10.8.0.1", ValidatorAddress = _peers[0].Address }, height, _producer.Address); }
            finally { NodeHttp.PeerHandlerForTests = null; }

            Assert.Equal(!namedCommittee, taken);
            Assert.Equal(!namedCommittee, fromACaster != null);
            if (namedCommittee)
            {
                Assert.Null(AttestationGuard.SignFor(draft, out _)); // as every caster's guard answers
                Assert.True(BlockcasterNode.CountsAgainstCandidate(Globals.NetworkValidators[_producer.Address], _producer.Address, height));
                await BlockcasterNode.SettleAgreedRoundAsync(height, _producer.Address, _producer.Address, fetched, ProducerIp);
                Assert.Equal(height - 1, Globals.LastBlock.Height);
                // Passed over at the height on this caster, as a winner that served no block is.
                var candidates = new List<Proof> { new Proof { Address = _producer.Address }, new Proof { Address = "the-next-producer" } };
                Assert.Equal(new[] { "the-next-producer" }, BlockcasterNode.WithoutUndeliveredWinners(candidates, height).Select(p => p.Address));
                return;
            }
            await BlockcasterNode.SettleAgreedRoundAsync(height, _producer.Address, _producer.Address, fetched, ProducerIp);
            Assert.True(Globals.LastBlock.Height == height, string.Join(" | ", BlockDiagnostics.RollbackSnapshot().OrderByDescending(r => r.TimeUtc).Take(3).Select(r => $"{r.Location} {r.Message}")));
        }

        // ── A copy of the round's block that reaches this caster another way ─────────────────────────────────

        /// <summary>
        /// A block's hash covers neither its certificate nor its transactions' signatures, so a copy with the hash the round
        /// agreed on can be one validation refuses. Such a copy is pushed to this caster through its hub's gate and staging
        /// while the round gathers the certificate (here: at the first request for attestations, so no timing decides it).
        /// The round still judges and commits the copy it agreed on, and the copy's refusal does not withdraw the round's approval.
        /// </summary>
        [Theory]
        [InlineData("staged")]
        [InlineData("staged-and-judged")]
        [InlineData("not-staged")]
        public async Task ACopyOfTheRoundsBlockPushedToThisCaster_DoesNotTakeItsPlace(string pushed)
        {
            await StartAtAnElection(chain: true, namedCommittee: false, held: false);
            var height = Globals.LastBlock.Height + 1;
            var draft = Draft();
            var served = JsonConvert.SerializeObject(draft);
            var pushes = 0;
            var admitted = false;
            void Push()
            {
                if (Interlocked.Exchange(ref pushes, 1) != 0) return;
                var copy = JsonConvert.DeserializeObject<VfxBlock>(served)!; // the same hash, and no certificate
                if (pushed == "not-staged") copy.ValidatorSignature = SignatureService.CreateSignature(copy.Hash, _peers[0].Key, _peers[0].Pub); // not its producer's: the staging checks refuse it
                admitted = BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(copy, "a peer").GetAwaiter().GetResult();
                var staged = admitted && BlockcasterNode.StageGossipOrWithdrawPin(copy, "10.9.0.1");
                Assert.Equal(pushed != "not-staged", staged);
                if (pushed == "staged-and-judged")
                    BlockValidatorService.ValidateBlocks().GetAwaiter().GetResult();
            }
            Globals.HttpClientFactory = new Node(served, (peer, hash) =>
            {
                if (hash == draft.Hash && Globals.CasterApprovedBlockHashDict.ContainsKey(height)) Push();
                return hash == draft.Hash && peer >= 0 && peer < _peers.Count ? JsonConvert.SerializeObject(new[] { PeerSigns(peer, served) }) : "[]";
            });

            var (taken, fetched) = await ProofUtility.VerifyValAvailability(ProducerIp, _producer.Address, height);
            Assert.True(taken);
            Globals.CasterRoundDict[height] = new CasterRound { BlockHeight = height, Validator = _producer.Address, Block = fetched }; // as the casting loop keeps the round's block
            if (pushed == "not-staged")
                BlockcasterNode.RegisterGossipPin(height, fetched!.Hash); // an attested copy of it came by gossip earlier
            await BlockcasterNode.SettleAgreedRoundAsync(height, _producer.Address, _producer.Address, fetched, ProducerIp);

            Assert.Equal(1, pushes);
            Assert.True(admitted, "the copy carries the agreed hash, so the gate admits it");
            Assert.True(Globals.LastBlock.Height == height, string.Join(" | ", BlockDiagnostics.RollbackSnapshot().OrderByDescending(r => r.TimeUtc).Take(3).Select(r => $"{r.Location} {r.Message}")));
            Assert.True(ReferenceEquals(fetched, Globals.LastBlock), "the copy the round agreed on is the one committed");
            Assert.False(ProofUtility.ProducedARefusedBlockAt(_producer.Address, height));
        }

        /// <summary>A certified block pushed to a caster that is running no round at the height is admitted, staged and committed.</summary>
        [Fact]
        public async Task ACertifiedBlockPushedToACasterWithNoRoundAtTheHeight_IsCommitted()
        {
            await StartAtAnElection(chain: true, namedCommittee: false, held: false);
            var height = Globals.LastBlock.Height + 1;
            var block = Draft();
            var asFetched = JsonConvert.SerializeObject(block);
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = Enumerable.Range(0, _peers.Count).Select(i => PeerSigns(i, asFetched)).ToList(),
            };
            Globals.HttpClientFactory = new Node(asFetched, (peer, hash) => hash == block.Hash && peer >= 0 && peer < _peers.Count ? JsonConvert.SerializeObject(new[] { PeerSigns(peer, asFetched) }) : "[]");

            Assert.True(await BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(block, "a peer"));
            Assert.True(BlockcasterNode.StageGossipOrWithdrawPin(block, "10.9.0.1"));
            await BlockValidatorService.ValidateBlocks();

            Assert.Equal(height, Globals.LastBlock.Height);
        }

        /// <summary>
        /// While that block is judged, another copy of it is pushed that the staging checks refuse: for its producer's signature, or for
        /// transactions that do not give its root. The approval the gate gave the block stays, and the block is committed.
        /// </summary>
        [Theory]
        [InlineData("signature")]
        [InlineData("transactions")]
        public async Task ACopyRefusedWhileItsBlockIsJudged_LeavesTheApprovalTheGateGaveTheBlock(string other)
        {
            await StartAtAnElection(chain: true, namedCommittee: false, held: false);
            var height = Globals.LastBlock.Height + 1;
            var block = Draft();
            var asFetched = JsonConvert.SerializeObject(block);
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = Enumerable.Range(0, _peers.Count).Select(i => PeerSigns(i, asFetched)).ToList(),
            };
            Globals.HttpClientFactory = new Node(asFetched, (peer, hash) => hash == block.Hash && peer >= 0 && peer < _peers.Count ? JsonConvert.SerializeObject(new[] { PeerSigns(peer, asFetched) }) : "[]");
            var pushes = 0;
            BlockValidatorService.BlockLockTakenForTests = () =>
            {
                if (Interlocked.Exchange(ref pushes, 1) != 0) return;
                var copy = JsonConvert.DeserializeObject<VfxBlock>(asFetched)!;
                if (other == "signature") copy.ValidatorSignature = SignatureService.CreateSignature(copy.Hash, _peers[0].Key, _peers[0].Pub);
                else copy.Transactions.Clear();
                Assert.Equal(block.Hash, copy.GetBlockHash());
                Assert.True(BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(copy, "a peer").GetAwaiter().GetResult());
                Assert.False(BlockcasterNode.StageGossipOrWithdrawPin(copy, "10.9.0.2"));
            };
            try
            {
                Assert.True(await BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(block, "a peer"));
                Assert.True(BlockcasterNode.StageGossipOrWithdrawPin(block, "10.9.0.1"));
                await BlockValidatorService.ValidateBlocks();
            }
            finally { BlockValidatorService.BlockLockTakenForTests = null; }
            Assert.Equal((1, height), (pushes, Globals.LastBlock.Height));
        }

        /// <summary>The refusal of a block pushed to a caster with no round at the height still withdraws the approval the gate gave it.</summary>
        [Fact]
        public async Task ARefusedBlockPushedToACasterWithNoRoundAtTheHeight_LosesTheApprovalTheGateGaveIt()
        {
            await StartAtAnElection(chain: true, namedCommittee: false, held: false);
            var height = Globals.LastBlock.Height + 1;
            var block = Draft();
            var asFetched = JsonConvert.SerializeObject(block);
            // The casters attest it, and the copy pushed carries no certificate: the gate admits it and validation refuses it.
            Globals.HttpClientFactory = new Node(asFetched, (peer, hash) => hash == block.Hash && peer >= 0 && peer < _peers.Count && !Globals.CasterApprovedBlockHashDict.ContainsKey(height)
                ? JsonConvert.SerializeObject(new[] { PeerSigns(peer, asFetched) }) : "[]");

            Assert.True(await BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(block, "a peer"));
            Assert.Equal(block.Hash, Globals.CasterApprovedBlockHashDict[height]);
            Assert.True(BlockcasterNode.StageGossipOrWithdrawPin(block, "10.9.0.1"));
            await BlockValidatorService.ValidateBlocks();

            Assert.Equal(height - 1, Globals.LastBlock.Height);
            Assert.False(Globals.CasterApprovedBlockHashDict.ContainsKey(height));
        }

        /// <summary>
        /// A node that does not hold the election yet is sent its first block while another copy of it waits: one without a certificate that holds,
        /// without the election, or with one that is not ratified. The block takes the place of that copy, and is committed.
        /// </summary>
        [Theory]
        [InlineData(true, "certificate")]
        [InlineData(true, "election")]
        [InlineData(true, "election's signatures")]
        [InlineData(true, "certificate and election")]
        [InlineData(true, "two signatures as one")]
        [InlineData(false, "certificate")]
        [InlineData(false, "election")]
        [InlineData(false, "election's signatures")]
        [InlineData(false, "certificate and election")]
        [InlineData(false, "two signatures as one")]
        public async Task TheFirstBlockOfAnElection_TakesThePlaceOfAnotherCopyOfIt_OnANodeThatDoesNotHoldTheElection(bool namedCommittee, string another)
        {
            await StartAtAnElection(chain: true, namedCommittee, held: false);
            var caster = Globals.IsBlockCaster;
            Globals.IsBlockCaster = false;
            try
            {
                var block = FirstBlockOfTheElection();
                VfxBlock Copy() => JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(block))!;
                var copy = Copy();
                if (another.StartsWith("certificate")) copy.ConsensusCertificate!.Attestations = copy.ConsensusCertificate.Attestations.Take(1).ToList();
                if (another.EndsWith("election")) copy.MembershipRecord = null;
                if (another == "election's signatures") copy.MembershipRecord!.Signatures[^1].Signature = copy.MembershipRecord.Signatures[0].Signature;
                if (another == "two signatures as one") WriteTwoSignaturesAsOne(copy.MembershipRecord!);
                Assert.Equal(block.Hash, copy.GetBlockHash());

                Assert.True(BlockStaging.TryStageGossip(copy, "10.9.0.2"));
                Assert.True(BlockcasterNode.StageGossipOrWithdrawPin(Copy(), "10.9.0.1"));
                // It stays, whatever comes after it.
                Assert.False(BlockcasterNode.StageGossipOrWithdrawPin(copy, "10.9.0.2"));
                await BlockValidatorService.ValidateBlocks();

                Assert.Equal((block.Height, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                Assert.Equal(_elected.RecordHash, Globals.LastBlock.MembershipRecord?.RecordHash);
            }
            finally { Globals.IsBlockCaster = caster; }
        }

        /// <summary>
        /// The same on a node that holds the election already, whichever copy comes first: one without the election, or with a record that extends
        /// another, is judged as validation judges it, not under the election the node holds. While the state below the block is not complete the
        /// first copy keeps its place, and the block takes it once it is.
        /// </summary>
        [Theory]
        [InlineData(true, "none", true, true)]
        [InlineData(true, "none", false, true)]
        [InlineData(false, "none", true, true)]
        [InlineData(false, "none", false, true)]
        [InlineData(false, "none", true, false)]
        [InlineData(false, "none", false, false)]
        [InlineData(true, "another", true, true)]
        [InlineData(true, "another", false, true)]
        [InlineData(false, "another", true, true)]
        [InlineData(false, "another", false, true)]
        [InlineData(false, "another", true, false)]
        [InlineData(false, "another", false, false)]
        public async Task OfTwoCopiesOfTheFirstBlockOfAnElection_TheOneWithTheElectionIsStaged_OnANodeThatHoldsIt(bool namedCommittee, string record, bool copyFirst, bool complete)
        {
            await StartAtAnElection(chain: true, namedCommittee);
            var caster = Globals.IsBlockCaster;
            Globals.IsBlockCaster = false;
            var (tip, applied) = (Globals.LastBlock.Height, StateData.StateAppliedThrough);
            try
            {
                var block = FirstBlockOfTheElection();
                var copy = JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(block))!;
                if (record == "none") copy.MembershipRecord = null;
                else
                {
                    copy.MembershipRecord!.PrevRecordHash = Sha("another");
                    copy.MembershipRecord.RecordHash = CasterMembershipStore.ComputeRecordHash(copy.MembershipRecord);
                }
                Assert.Equal(block.Hash, copy.GetBlockHash());
                StateData.NoteStateAppliedThrough(complete ? tip : tip - 1);

                Assert.True(BlockStaging.TryStageGossip(copyFirst ? copy : block, "10.9.0.2"));
                var takesThePlace = BlockStaging.TryStageGossip(copyFirst ? block : copy, "10.9.0.1");
                if (complete) Assert.Equal(copyFirst, takesThePlace);
                else
                {
                    Assert.False(takesThePlace);
                    StateData.NoteStateAppliedThrough(tip);
                    Assert.Equal(copyFirst, BlockStaging.TryStageGossip(copyFirst ? block : copy, "10.9.0.3"));
                }
                await BlockValidatorService.ValidateBlocks();

                Assert.Equal((block.Height, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                Assert.Equal(_elected.RecordHash, BlockchainData.GetBlockByHeight(block.Height)!.MembershipRecord?.RecordHash);
            }
            finally { Globals.IsBlockCaster = caster; if (Globals.LastBlock.Height == tip) StateData.NoteStateAppliedThrough(applied); }
        }

        /// <summary>
        /// The verdict on an election a block carries is remembered for that election as it is signed: a copy with two of its signatures written as
        /// one entry is refused whichever of the two was judged first, and the block is committed after it.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task TheVerdictOnACopysElection_IsNotTheOneOnItsBlocks(bool namedCommittee, bool blockFirst)
        {
            await StartAtAnElection(chain: true, namedCommittee, held: false);
            var caster = Globals.IsBlockCaster;
            Globals.IsBlockCaster = false;
            try
            {
                var block = FirstBlockOfTheElection();
                var copy = JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(block))!;
                WriteTwoSignaturesAsOne(copy.MembershipRecord!);
                VreeElection.ClearCachesForTests();
                if (blockFirst) Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(block));

                Assert.True(BlockStaging.TryStageGossip(copy, "10.9.0.2"));
                await BlockValidatorService.ValidateBlocks();
                Assert.Equal(block.Height - 1, Globals.LastBlock.Height);

                Assert.True(BlockStaging.TryStageGossip(block, "10.9.0.1"));
                await BlockValidatorService.ValidateBlocks();
                Assert.Equal((block.Height, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                Assert.Equal(_elected.Signatures.Select(s => s.Signature),
                    BlockchainData.GetBlockByHeight(block.Height)!.MembershipRecord!.Signatures.Select(s => s.Signature));
            }
            finally { Globals.IsBlockCaster = caster; }
        }

        /// <summary>
        /// The same for the members an election replaces: a copy that lists one, or an empty name, where the block's own election lists none is
        /// refused, and the block is committed after it.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task TheVerdictOnACopyThatListsReplacedMembers_IsNotTheOneOnItsBlock(bool replacesUnreachable, bool emptyName)
        {
            var priorReplace = Globals.VreeRungReplaceHeight;
            Globals.VreeRungReplaceHeight = replacesUnreachable ? 1 : long.MaxValue;
            var caster = Globals.IsBlockCaster;
            Globals.IsBlockCaster = false;
            try
            {
                await StartAtAnElection(chain: true, namedCommittee: false, held: false);
                var block = FirstBlockOfTheElection();
                Assert.Equal(replacesUnreachable ? VreeElection.SchemeVersionV2 : VreeElection.SchemeVersionV1, block.MembershipRecord!.SchemeVersion);
                var copy = JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(block))!;
                copy.MembershipRecord!.Replaced = new List<string> { emptyName ? "" : _elected.Casters[0].Address };
                VreeElection.ClearCachesForTests();

                BlockStaging.TryStageGossip(copy, "10.9.0.2");
                await BlockValidatorService.ValidateBlocks();
                Assert.Equal(block.Height - 1, Globals.LastBlock.Height);

                Assert.True(BlockStaging.TryStageGossip(block, "10.9.0.1"));
                await BlockValidatorService.ValidateBlocks();
                Assert.Equal((block.Height, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            }
            finally { Globals.IsBlockCaster = caster; Globals.VreeRungReplaceHeight = priorReplace; }
        }

        /// <summary>
        /// Two copies of a record are told apart by every field a record has, found by reflection: by a number, a text (none and empty apart), the
        /// entries of a list (their order, how many, a missing one and an empty one apart) and each field of an entry.
        /// </summary>
        [Fact]
        public void CopiesOfARecord_AreToldApartByEveryField()
        {
            static CasterMembershipRecord Copy() => new()
            {
                RecordSeq = 1, EffectiveFromHeight = 2, PrevRecordHash = "p", RecordHash = "r", ChangeType = "t", ChangedAddress = "c", EpochHash = "e", Rung = 3, SchemeVersion = 4,
                LapseHeight = 5, HoldSeconds = 6, Replaced = new() { "x", "y" },
                Signatures = new() { new() { SignerAddress = "a", Signature = "1" }, new() { SignerAddress = "b", Signature = "2" } },
                Casters = new() { new() { Address = "m", PeerIP = "i", PublicKey = "k" }, new() { Address = "n", PeerIP = "j", PublicKey = "l" } },
            };
            var seen = new Dictionary<string, string> { [CasterMembershipStore.ComputeCopyHash(Copy())] = "unchanged" };
            void Differs(string what, Action<CasterMembershipRecord> change)
            {
                var copy = Copy();
                change(copy);
                var hash = CasterMembershipStore.ComputeCopyHash(copy);
                Assert.False(seen.TryGetValue(hash, out var other), $"{what} reads as {other}");
                seen[hash] = what;
            }
            static object?[] Others(object? value) => value switch
            {
                long n => new object?[] { n + 1 },
                int n => new object?[] { n + 1 },
                string s => new object?[] { null, "", s + "|", s + ",", s + "\"", "\uD800", "\uFFFD" },
                _ => throw new InvalidOperationException($"a {value?.GetType()} is not changed here"),
            };
            foreach (var p in typeof(CasterMembershipRecord).GetProperties())
            {
                if (p.GetValue(Copy()) is not System.Collections.IList list)
                {
                    foreach (var other in Others(p.GetValue(Copy()))) Differs($"{p.Name} = {other ?? "none"}", r => p.SetValue(r, other));
                    continue;
                }
                System.Collections.IList Of(CasterMembershipRecord r) => (System.Collections.IList)p.GetValue(r)!;
                Differs($"no {p.Name}", r => p.SetValue(r, null));
                Differs($"empty {p.Name}", r => Of(r).Clear());
                Differs($"one of {p.Name} fewer", r => Of(r).RemoveAt(1));
                Differs($"one of {p.Name} missing", r => Of(r)[1] = null);
                Differs($"{p.Name} in another order", r => { var first = Of(r)[0]; Of(r).RemoveAt(0); Of(r).Add(first); });
                if (list[0] is string)
                {
                    foreach (var other in new[] { "", "y,", "y\",\"" }) Differs($"{p.Name} with {other}", r => Of(r)[1] = other);
                    Differs($"{p.Name} in one text", r => { Of(r)[0] = "x,y"; Of(r).RemoveAt(1); });
                    continue;
                }
                Differs($"one of {p.Name} empty", r => Of(r)[1] = Activator.CreateInstance(list[1]!.GetType()));
                foreach (var field in list[1]!.GetType().GetProperties())
                    foreach (var other in Others(field.GetValue(list[1]))) Differs($"{p.Name}.{field.Name} = {other ?? "none"}", r => field.SetValue(Of(r)[1], other));
            }
            Assert.Equal(CasterMembershipStore.ComputeCopyHash(Copy()), CasterMembershipStore.ComputeCopyHash(JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(Copy()))!));
        }

        /// <summary>The next block, carrying the election and certified by the committee it seats.</summary>
        private VfxBlock FirstBlockOfTheElection()
        {
            var block = Draft();
            block.MembershipRecord = _elected;
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = _elected.Casters.Select(c => ElectedSigns(_candidates.First(v => v.Address == c.Address), block)).ToList(),
            };
            return block;
        }

        private static void WriteTwoSignaturesAsOne(CasterMembershipRecord r)
        {
            var (one, two) = (r.Signatures[0], r.Signatures[1]);
            one.Signature = $"{one.Signature},{two.SignerAddress}:{two.Signature}";
            r.Signatures.RemoveAt(1);
        }

        /// <summary>What a member of the elected committee signs for the first block, which carries the election.</summary>
        private static CasterAttestation ElectedSigns(V member, VfxBlock block)
        {
            string? text = null;
            if (ConsensusMessageFormatter.NamesTheChainAt(block.Height))
            {
                Assert.True(MembershipChain.TryCommitteeField(block, out var committee));
                text = AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(block.Height), block.Height, block.Hash, block.Validator, block.PrevHash, block.Timestamp,
                    committee, new List<GaveUpEntry>(), AttestationV2.None));
            }
            var signed = text ?? ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash);
            return new CasterAttestation { CasterAddress = member.Address, Signature = SignatureService.CreateSignature(signed, member.Key, member.Pub), Text = text! };
        }

        // ── A copy got from another caster ─────────────────────────────────────────────────────────────────────

        private sealed class CasterAnswers : HttpMessageHandler
        {
            private readonly string _body;
            public CasterAnswers(string body) => _body = body;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body, Encoding.UTF8, "application/json") });
        }

        /// <summary>
        /// A caster passes on the block it holds for the round. A copy keeps the election it carries only when its certificate
        /// holds under that election, as on a block the casters committed; a copy not certified yet, or carrying another
        /// rung, is taken without the record, and this caster certifies it under the election it holds.
        /// </summary>
        [Theory]
        [InlineData(true, true, "the-election", true, true)]
        [InlineData(true, false, "the-election", true, true)]
        [InlineData(false, false, "the-election", true, true)]
        [InlineData(true, true, "the-election", false, false)]
        [InlineData(true, false, "the-election", false, false)]
        [InlineData(false, false, "the-election", false, false)]
        [InlineData(true, true, "another-rung", false, false)]
        [InlineData(true, false, "another-rung", false, false)]
        [InlineData(false, false, "another-rung", false, false)]
        [InlineData(true, true, "another-rung", true, false)] // the certificate is the held election's committee's, not the carried rung's
        [InlineData(true, false, "another-rung", true, false)]
        [InlineData(false, false, "another-rung", true, false)]
        public async Task ACopyFromACaster_KeepsTheElectionItCarries_OnlyWithACertificateThatHoldsUnderIt(bool chain, bool namedCommittee, string record, bool certified, bool kept)
        {
            await StartAtAnElection(chain, namedCommittee);
            var height = Globals.LastBlock.Height + 1;
            var copy = Draft();
            var asFetched = JsonConvert.SerializeObject(copy);
            copy.MembershipRecord = record == "another-rung" ? _otherRung : _elected;
            if (certified)
                copy.ConsensusCertificate = new ConsensusCertificate
                {
                    BlockHeight = copy.Height, BlockHash = copy.Hash, WinnerAddress = copy.Validator, PrevHash = copy.PrevHash,
                    Attestations = Enumerable.Range(0, _peers.Count).Select(i => PeerSigns(i, asFetched)).ToList(),
                };
            Assert.Equal(kept, ConsensusCertificateVerifier.HasValidCertificate(copy));
            NodeHttp.PeerHandlerForTests = new CasterAnswers(JsonConvert.SerializeObject(copy));
            try
            {
                var fetched = await CasterBlockFetch.TryFetchBlockAsync(new Peers { PeerIP = "10.8.0.1", ValidatorAddress = _peers[0].Address }, height, _producer.Address);

                Assert.Equal(copy.Hash, fetched?.Hash);
                Assert.Equal(kept ? _elected.RecordHash : null, fetched!.MembershipRecord?.RecordHash);
            }
            finally { NodeHttp.PeerHandlerForTests = null; }
        }

        /// <summary>The producer's node as the fetch reaches it, the other casters' votes for the block it serves, and their attestations.</summary>
        private sealed class Node : IHttpClientFactory
        {
            private readonly string _block, _vote;
            private readonly Func<int, string, string> _signed;
            public Node(string block, Func<int, string, string> signed)
            {
                (_block, _signed) = (block, signed);
                var b = JsonConvert.DeserializeObject<VfxBlock>(block)!;
                _vote = JsonConvert.SerializeObject(new { b.Hash, b.Validator, b.Height, Committed = false });
            }
            public HttpClient CreateClient(string name) => new HttpClient(new Handler(this));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Node _node;
                public Handler(Node node) => _node = node;
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                {
                    var (host, path) = (request.RequestUri!.Host, request.RequestUri.AbsolutePath);
                    var peer = host.StartsWith("10.8.0.") && int.TryParse(host["10.8.0.".Length..], out var n) ? n - 1 : -1;
                    var body = path.Contains("/GetWalletVersion") ? "999.0.0" : path.Contains("/ProducerReady") ? "true"
                        : path.Contains("/VerifyBlock/") ? _node._block : path.Contains("/GetBlockHash/") ? _node._vote
                        : path.Contains("/GetAttestations/") ? _node._signed(peer, Uri.UnescapeDataString(request.RequestUri.Query.Replace("?hash=", ""))) : "0";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
                }
            }
        }
    }
}
