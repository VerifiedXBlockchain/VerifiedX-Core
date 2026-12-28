using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A producer elected at a height whose block this node refuses is not elected there again with the same block. Five
    /// casters (this node and four that hold the block it holds, so the hash agreement forms) and two eligible producers;
    /// the one with the lower VRF serves its block over the node's own fetch. A round is the election (the proofs, without
    /// the winners this caster got no block from), the fetch from the winner, and the settling of the agreed round
    /// (agreement, staging, validation, commit).
    /// A block refused for what its transactions or its own fields say is the same refusal on every node, and its producer
    /// gets no proof at the height. A block this node refuses before it reads a transaction (a count other than the
    /// transactions carried, a signature that does not hold, a predecessor other than this node's tip, a stamp ahead of
    /// this node's clock) is not taken at the fetch: this node elects the next producer, and keeps nothing against the first.
    /// </summary>
    [Collection("DbContextSequential")]
    public class RefusedBlockProducerElectionTests : BtcAttestTestBase
    {
        private const string ProducerIp = "10.7.0.1";

        private readonly bool _priorSynced = Globals.IsChainSynced, _priorCaster = Globals.IsBlockCaster;
        private readonly string _priorAddress = Globals.ValidatorAddress, _priorChainRef = BlockchainData.ChainRef;
        private readonly long _priorCert = Globals.CertEnforceHeight, _priorSpecial = Globals.SpecialBlockHeight;
        private readonly long _priorChain = Globals.MembershipChainHeight, _priorVree = Globals.VreeActivationHeight;
        private readonly string _priorAnchor = Globals.MembershipAnchorRecordHash, _priorAnchorJson = Globals.MembershipAnchorRecordJson;
        private readonly long _priorRemainderRules = Globals.ReportV3RemainderRulesHeight;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly ConcurrentDictionary<string, NetworkValidator> _priorValidators = Globals.NetworkValidators;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly V _caster = NewKey();
        private V _first = null!, _second = null!;

        public RefusedBlockProducerElectionTests() : base(realMainnetRules: false)
        {
            Globals.IsChainSynced = true;
            Globals.IsBlockCaster = true;
            Globals.ValidatorAddress = _caster.Address;
            Globals.CertEnforceHeight = long.MaxValue;
            Globals.BlockCasters = new ConcurrentBag<Peers>(Enumerable.Range(1, 4).Select(i => new Peers { ValidatorAddress = "peer-caster-" + i, PeerIP = $"10.8.0.{i}" })
                .Append(new Peers { ValidatorAddress = _caster.Address, PeerIP = "10.8.0.9" }));
            Globals.NetworkValidators = new ConcurrentDictionary<string, NetworkValidator>();
            BlockchainData.ChainRef = "test-chain";
            BlockDownloadService.BlockDict.Clear();
            BlockcasterNode.ForgetUndeliveredWinners();
            ProofUtility.ForgetRefusedBlockProducersInMemory();
            CasterMembershipStore.InvalidateCache();
        }

        public override void Dispose()
        {
            SignatureService.BeforeVerifyForTests = null;
            BlockValidatorService.BlockGuardForTests = null;
            BlockDownloadService.BlockDict.Clear();
            BlockcasterNode.ForgetUndeliveredWinners();
            Globals.CasterApprovedBlockHashDict.Clear();
            Globals.CasterRoundDict.Clear();
            Globals.HttpClientFactory = _priorFactory;
            Globals.NetworkValidators = _priorValidators;
            Globals.BlockCasters = _priorCasters;
            Globals.SpecialBlockHeight = _priorSpecial;
            Globals.MembershipChainHeight = _priorChain;
            Globals.MembershipAnchorRecordHash = _priorAnchor;
            Globals.MembershipAnchorRecordJson = _priorAnchorJson;
            Globals.ReportV3RemainderRulesHeight = _priorRemainderRules;
            Globals.VreeActivationHeight = _priorVree;
            MembershipChain.ResetForTests();
            VreeElection.ClearCachesForTests();
            Globals.CertEnforceHeight = _priorCert;
            Globals.ValidatorAddress = _priorAddress;
            Globals.IsBlockCaster = _priorCaster;
            Globals.IsChainSynced = _priorSynced;
            BlockchainData.ChainRef = _priorChainRef;
            ProofUtility.ClearProofGenerationCache();
            ProofUtility.ForgetRefusedBlockProducersInMemory();
            CasterMembershipStore.InvalidateCache();
            base.Dispose();
        }

        /// <summary>Two eligible producers at the next height: <see cref="_first"/> wins it, <see cref="_second"/> is next.</summary>
        private async Task StartElection()
        {
            await Start();
            var next = Globals.LastBlock.Height + 1;
            var two = Signers.Take(2).OrderBy(s => ProofUtility.ComputeVrf(s.Pub, next, Globals.LastBlock.Hash).VrfNumber).ToList();
            (_first, _second) = (two[0], two[1]);
            var ip = 1;
            foreach (var v in two)
                Globals.NetworkValidators[v.Address] = new NetworkValidator { Address = v.Address, IPAddress = $"10.7.0.{ip++}", PublicKey = v.Pub, IsFullyTrusted = true, LastSeen = TimeUtil.GetTime(), CheckFailCount = 0 };
            ProofUtility.ClearProofGenerationCache();
        }

        private static VfxTx Tx(V from, string to, TransactionType type, decimal amount, string? data, long nonce, bool sign = true)
        {
            var tx = new VfxTx { Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = to, Amount = amount, Fee = 0.00001M, Nonce = nonce, TransactionType = type, Data = data };
            tx.Build();
            if (sign) tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>The producer's next block; <paramref name="kind"/> names its one fault. It is its own hash and carries its merkle root's transactions.</summary>
        private VfxBlock Block(V by, string kind, Action<VfxBlock>? shape = null)
        {
            var height = Globals.LastBlock.Height + 1;
            var prev = kind == "another-predecessor" ? new string('a', 64) : kind == "no-predecessor" ? "0" : Globals.LastBlock.Hash;
            var reward = new VfxTx { FromAddress = "Coinbase_BlkRwd", ToAddress = by.Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Amount = 0.0M };
            reward.Build();
            var txs = new List<VfxTx> { reward };
            switch (kind)
            {
                case "contract-call-names-nothing": txs.Add(Tx(Minter, by.Address, TransactionType.NFT_TX, 0M, "{\"a\":1}", 0)); break;
                case "token-call-names-nothing": txs.Add(Tx(Minter, by.Address, TransactionType.FTKN_TX, 0M, "{\"a\":1}", 0)); break;
                case "unsigned-contract-call-names-nothing": txs.Add(Tx(Minter, by.Address, TransactionType.NFT_TX, 0M, "{\"a\":1}", 0, sign: false)); break;
                case "undefined-type-names-nothing": txs.Add(Tx(Minter, by.Address, (TransactionType)999, 0M, "{\"a\":1}", 0)); break;
                case "amounts-past-a-decimal":
                    txs.Add(Tx(Minter, by.Address, TransactionType.TX, decimal.MaxValue, null, 0));
                    txs.Add(Tx(Minter, by.Address, TransactionType.TX, decimal.MaxValue, null, 1));
                    break;
                case "unsigned-transfer": txs.Add(Tx(Minter, by.Address, TransactionType.TX, 1.5M, null, 0, sign: false)); break;
                case "longer-when-written-again": shape = b => b.StateRoot = new string('\u0085', 32_700); break;
                case "a-transfer": txs.Add(Tx(Minter, by.Address, TransactionType.TX, 1.5M, null, 0)); break;
            }
            var block = new VfxBlock
            {
                Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = prev, Validator = by.Address, ChainRefId = "test-chain", Transactions = txs,
                Timestamp = TimeUtil.GetTime() + (kind == "stamped-ahead" ? 86_400 : 0),
                NumOfTx = txs.Count + (kind == "another-count" ? 1 : 0),
                ValidatorAnswer = ProofUtility.ComputeVrf(by.Pub, height, prev).ProofHash,
            };
            shape?.Invoke(block);
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = kind == "no-signature" ? null! : kind == "anothers-signature"
                ? SignatureService.CreateSignature(block.Hash, _caster.Key, _caster.Pub)
                : SignatureService.CreateSignature(block.Hash, by.Key, by.Pub);
            return block;
        }

        private static async Task<string?> Elected() =>
            (await ProofUtility.SortProofs(BlockcasterNode.WithoutUndeliveredWinners(await ProofUtility.GenerateProofs(), Globals.LastBlock.Height + 1)))?.Address;

        // ── Refused for its contents: the same on every node, and its producer gets no proof at the height ─────────

        [Theory]
        [InlineData("contract-call-names-nothing")]
        [InlineData("token-call-names-nothing")]
        [InlineData("unsigned-contract-call-names-nothing")]
        [InlineData("undefined-type-names-nothing")]
        [InlineData("amounts-past-a-decimal")]
        [InlineData("not-the-special-block")]
        [InlineData("unsigned-transfer")]
        public async Task ABlockRefusedForWhatItCarries_LeavesItsProducerOutOfTheHeightsElection(string kind)
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var height = tip + 1;
            if (kind == "not-the-special-block")
                Globals.SpecialBlockHeight = height; // the block at this height pays the genesis validator; this one does not
            Globals.HttpClientFactory = new Producer(Block(_first, kind));

            Assert.Equal(_first.Address, await Elected());
            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.True(served && draft != null, "the block is one the fetch takes: its fault is in what it carries");
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);

            Assert.Equal(tip, Globals.LastBlock.Height);
            Assert.True(BlockValidatorService.WasRefusedForItsContents(height, draft!.Hash));
            Assert.True(ProofUtility.ProducedARefusedBlockAt(_first.Address, height));
            Assert.Equal(_second.Address, await Elected());

            // Kept across a restart, as the other casters keep it.
            ProofUtility.ForgetRefusedBlockProducersInMemory();
            BlockcasterNode.ForgetUndeliveredWinners();
            ProofUtility.ClearProofGenerationCache();
            Assert.Equal(_second.Address, await Elected());
        }

        /// <summary>The check a caster runs before it signs a block finds the same faults, so they are noted where certificates are required too.</summary>
        [Theory]
        [InlineData("contract-call-names-nothing")]
        [InlineData("token-call-names-nothing")]
        [InlineData("unsigned-contract-call-names-nothing")]
        [InlineData("undefined-type-names-nothing")]
        [InlineData("amounts-past-a-decimal")]
        [InlineData("not-the-special-block")]
        public async Task TheCheckBeforeSigning_NotesABlockRefusedForWhatItCarries(string kind)
        {
            await StartElection();
            if (kind == "not-the-special-block")
                Globals.SpecialBlockHeight = Globals.LastBlock.Height + 1;
            var block = Block(_first, kind);

            Assert.NotNull(await ConsensusCertificateHelper.WhyNotSign(block));
            Assert.True(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
        }

        // ── Refused before a transaction is read: not taken at the fetch, and nothing kept against the producer ───

        [Theory]
        [InlineData("another-count")]
        [InlineData("stamped-ahead")]
        [InlineData("another-predecessor")]
        [InlineData("no-predecessor")]
        [InlineData("anothers-signature")]
        [InlineData("no-signature")]
        [InlineData("longer-when-written-again")]   // the other casters could not read it from this one
        public async Task ABlockThisNodeRefusesBeforeItsTransactions_IsNotTakenAtTheFetch_AndTheNextProducerIsElected(string kind)
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var height = tip + 1;
            var block = Block(_first, kind);
            Globals.HttpClientFactory = new Producer(block);

            Assert.Equal(_first.Address, await Elected());
            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.False(served);
            Assert.Null(draft);
            Assert.False(ProofUtility.WasServedByItsProducer(block));
            // Only a refusal for this node's own tip or clock is left out of what is counted against the producer's reachability.
            Assert.Equal(kind is "stamped-ahead" or "another-predecessor", ProofUtility.NotTakenOnThisNodesAccount(_first.Address, height));
            Assert.Equal(kind is not ("stamped-ahead" or "another-predecessor"), BlockcasterNode.CountsAgainstCandidate(Globals.NetworkValidators[_first.Address], _first.Address, height));
            // Agreed on by the casters all the same, it has served this caster no block.
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);

            Assert.Equal(tip, Globals.LastBlock.Height);
            Assert.Equal(_second.Address, await Elected());

            // Nothing is kept against the producer: its tip or its clock may be right and this node's wrong. It has a
            // proof at the height on every node, and this caster passes over it only until the height ends or it restarts.
            Assert.False(BlockValidatorService.WasRefusedForItsContents(height, block.Hash));
            Assert.False(ProofUtility.ProducedARefusedBlockAt(_first.Address, height));
            Assert.Null(ProofUtility.ProducerIneligibility(_first.Address, height));
            BlockcasterNode.ForgetUndeliveredWinners();
            Assert.Equal(_first.Address, await Elected());
        }

        /// <summary>The same block validated however it arrived is still refused, and still not held against its producer.</summary>
        [Theory]
        [InlineData("another-count")]
        [InlineData("stamped-ahead")]
        [InlineData("another-predecessor")]
        [InlineData("no-predecessor")]
        [InlineData("anothers-signature")]
        [InlineData("no-signature")]
        public async Task ABlockThisNodeRefusesBeforeItsTransactions_IsNotHeldAgainstItsProducerByValidation(string kind)
        {
            await StartElection();
            var block = Block(_first, kind);

            Assert.False(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));
            Assert.False(await BlockValidatorService.ValidateBlock(block, false));

            Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            Assert.Null(ProofUtility.ProducerIneligibility(_first.Address, block.Height));
        }

        // ── What a copy carries outside its hash ───────────────────────────────────────────────────────────────

        private static CasterMembershipRecord Record(long seq, long effective, string prev, string change, params V[] members)
        {
            var r = new CasterMembershipRecord
            {
                RecordSeq = seq, EffectiveFromHeight = effective, PrevRecordHash = prev, ChangeType = change,
                Casters = members.Select((m, i) => new CasterInfo { Address = m.Address, PeerIP = $"10.8.0.{i + 1}", PublicKey = m.Pub }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            r.RecordHash = CasterMembershipStore.ComputeRecordHash(r);
            return r;
        }

        private static void Hold(CasterMembershipRecord r)
        {
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(r.RecordSeq, r);
            CasterMembershipStore.InvalidateCache();
        }

        /// <summary>
        /// Below the membership chain height a run of records is no part of a block: its hash does not cover one. A block
        /// refused for what it carries leaves its producer out whether the copy served has one or not.
        /// </summary>
        [Theory]
        [InlineData("contract-call-names-nothing", "empty")]
        [InlineData("contract-call-names-nothing", "a-record")]
        [InlineData("amounts-past-a-decimal", "empty")]
        [InlineData("unsigned-transfer", "empty")]
        [InlineData("unsigned-transfer", "a-record")]
        public async Task ABlockRefusedForWhatItCarries_ServedWithARunBelowTheChainsHeight_LeavesItsProducerOut(string kind, string run)
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var height = tip + 1;
            Assert.True(height < Globals.MembershipChainHeight);
            var block = Block(_first, kind);
            var hash = block.Hash;
            block.MembershipRun = run == "empty" ? new List<CasterMembershipRecord>() : new List<CasterMembershipRecord> { Record(3, 1, "prev", "Promotion", _caster) };
            Assert.Equal(hash, block.GetBlockHash());
            Globals.HttpClientFactory = new Producer(block);

            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.True(served && draft!.MembershipRun != null, "the copy is taken as it was served");
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);

            Assert.Equal(tip, Globals.LastBlock.Height);
            Assert.True(ProofUtility.ProducedARefusedBlockAt(_first.Address, height));
            Assert.Equal(_second.Address, await Elected());
        }

        /// <summary>A sound block served with such a run is the same block: it is taken and committed.</summary>
        [Fact]
        public async Task ASoundBlock_ServedWithARunBelowTheChainsHeight_IsCommitted()
        {
            await StartElection();
            var height = Globals.LastBlock.Height + 1;
            var block = Block(_first, "sound");
            block.MembershipRun = new List<CasterMembershipRecord>();
            Globals.HttpClientFactory = new Producer(block);

            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.True(served);
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);

            Assert.Equal(height, Globals.LastBlock.Height);
        }

        /// <summary>
        /// From the membership chain height the run is under the block's hash, so two copies that differ in it are two blocks:
        /// a copy passed on with another run is not the copy its producer served.
        /// </summary>
        [Fact]
        public async Task FromTheChainsHeight_ACopyWithAnotherRun_IsNotTheCopyItsProducerServed()
        {
            await StartElection();
            var height = Globals.LastBlock.Height + 1;
            var block = Block(_first, "sound");
            ProofUtility.NoteServedByProducer(block);
            block.MembershipRun = new List<CasterMembershipRecord> { Record(3, 1, "prev", "Promotion", _caster) };

            Assert.True(ProofUtility.WasServedByItsProducer(block)); // below the height: the same copy with the run as without
            Globals.MembershipChainHeight = height;
            Assert.False(ProofUtility.WasServedByItsProducer(block)); // from it: another copy than the one served without the run
            ProofUtility.NoteServedByProducer(block);
            Assert.True(ProofUtility.WasServedByItsProducer(block));
        }

        /// <summary>
        /// A producer's draft carries no election record: the record is outside the block's hash, and the casters put on the
        /// one they hold. A sound block served with one (here, one nobody can judge and two that are no record) is taken without it and committed.
        /// </summary>
        [Theory]
        [InlineData("extends-a-record-nobody-holds")]
        [InlineData("empty")]
        [InlineData("no-casters")]
        public async Task ASoundBlockServedWithARecord_IsTakenWithoutIt_AndCommitted(string record)
        {
            await StartElection();
            Globals.VreeActivationHeight = 1;
            var height = Globals.LastBlock.Height + 1;
            var block = Block(_first, "sound");
            var made = Record(1_000_000, height, new string('a', 64), VreeElection.EmergencyElectionChangeType, _first);
            made.EpochHash = Globals.LastBlock.Hash;
            made.RecordHash = CasterMembershipStore.ComputeRecordHash(made);
            if (record == "no-casters") made.Casters = null!;
            block.MembershipRecord = record == "empty" ? new CasterMembershipRecord() : made;
            Globals.HttpClientFactory = new Producer(block);

            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.True(served);
            Assert.Null(draft!.MembershipRecord);
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);

            Assert.True(height == Globals.LastBlock.Height, string.Join(", ", BlockDiagnostics.RollbackSnapshot().TakeLast(3).Select(r => $"{r.Location} {r.Message}")));
        }

        /// <summary>
        /// The block that starts the membership chain carries the records in force. A caster that holds an election or reset
        /// the block's run leaves out does not certify it, so it does not take it at the fetch and elects the next producer.
        /// The producer may simply not hold that record: nothing is kept or counted against it. A caster that does not hold
        /// the later record takes the block.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheBlockThatStartsTheMembershipChain_WithoutARecordThisCasterHolds_IsNotTakenAtTheFetch(bool holdsTheLaterRecord)
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var height = tip + 1;
            var anchor = Record(3, 50, "prev", "Promotion", _caster, _first, _second);
            var reset = Record(4, 60, anchor.RecordHash, CasterMembershipStore.BootstrapResetChangeType, _caster, _first, _second);
            Hold(anchor);
            if (holdsTheLaterRecord) Hold(reset);
            Globals.MembershipChainHeight = height;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            MembershipChain.ResetForTests();
            ProofUtility.ClearProofGenerationCache();
            var block = Block(_first, "sound", b => b.MembershipRun = new List<CasterMembershipRecord> { anchor });
            Assert.Equal(holdsTheLaterRecord, MembershipChain.ActivationSigningRefusal(block) != null);
            Globals.HttpClientFactory = new Producer(block);

            Assert.Equal(_first.Address, await Elected());
            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);

            Assert.Equal(!holdsTheLaterRecord, served);
            // A copy of it a caster passes on, not certified, is taken on the same terms.
            AccountData.GetAccounts().InsertSafe(new Account { Address = _caster.Address, PublicKey = _caster.Pub, PrivateKey = _caster.Key.secret.ToString("x"), IsValidating = true });
            NodeHttp.PeerHandlerForTests = new CasterAnswers(JsonConvert.SerializeObject(block));
            try
            {
                var passedOn = await CasterBlockFetch.TryFetchBlockAsync(new Peers { PeerIP = "10.8.0.1", ValidatorAddress = "peer-caster-1" }, height, _first.Address);
                Assert.Equal(!holdsTheLaterRecord, passedOn != null);
            }
            finally { NodeHttp.PeerHandlerForTests = null; }
            if (!holdsTheLaterRecord) return;
            Assert.False(BlockcasterNode.CountsAgainstCandidate(Globals.NetworkValidators[_first.Address], _first.Address, height));
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);
            Assert.Equal(tip, Globals.LastBlock.Height);
            Assert.Equal(_second.Address, await Elected());
            Assert.False(BlockValidatorService.WasRefusedForItsContents(height, block.Hash));
            Assert.Null(ProofUtility.ProducerIneligibility(_first.Address, height));
        }

        /// <summary>
        /// A copy of the block that starts the membership chain that the casters have certified is taken from a caster, also
        /// by a caster that would not have certified it: its certificate is read as validation reads it, under the committee
        /// the block itself is judged by (the anchor's), whoever the later record this caster holds seats. Without a
        /// certificate the same copy is not taken.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task ACertifiedCopyOfTheBlockThatStartsTheMembershipChain_IsTakenFromACaster(bool certified, bool laterRecordSeatsTheSameCommittee)
        {
            await StartElection();
            var height = Globals.LastBlock.Height + 1;
            var peers = Enumerable.Range(0, 4).Select(_ => NewKey()).ToList();
            AccountData.GetAccounts().InsertSafe(new Account { Address = _caster.Address, PublicKey = _caster.Pub, PrivateKey = _caster.Key.secret.ToString("x"), IsValidating = true });
            Globals.BlockCasters = new ConcurrentBag<Peers>(peers.Select((c, i) => new Peers { ValidatorAddress = c.Address, PeerIP = $"10.8.0.{i + 1}" })
                .Append(new Peers { ValidatorAddress = _caster.Address, PeerIP = "10.8.0.9" }));
            Globals.CertEnforceHeight = 1;
            var five = peers.Append(_caster).ToArray();
            var anchor = Record(3, 50, "prev", "Promotion", five);
            var later = laterRecordSeatsTheSameCommittee ? five : Enumerable.Range(0, 4).Select(_ => NewKey()).Append(_caster).ToArray();
            var reset = Record(4, 60, anchor.RecordHash, CasterMembershipStore.BootstrapResetChangeType, later);
            Hold(anchor);
            Hold(reset);
            Globals.MembershipChainHeight = height;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Globals.MembershipAnchorRecordJson = JsonConvert.SerializeObject(anchor); // the anchor as a release ships it: its committee judges the block that starts the chain
            Globals.ReportV3RemainderRulesHeight = 1;
            MembershipChain.ResetForTests();
            var block = Block(_first, "sound", b => b.MembershipRun = new List<CasterMembershipRecord> { anchor });
            Assert.NotNull(MembershipChain.ActivationSigningRefusal(block));
            if (certified)
                block.ConsensusCertificate = new ConsensusCertificate
                {
                    BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                    Attestations = peers.Select(p => new CasterAttestation { CasterAddress = p.Address, Signature = SignatureService.CreateSignature(
                        ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, block.Validator, block.PrevHash), p.Key, p.Pub) }).ToList(),
                };
            var copy = JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(block))!;
            bool validationTakesItsCertificate;
            using (MembershipChain.Judging(copy)) validationTakesItsCertificate = ConsensusCertificateVerifier.HasValidCertificate(copy);
            Assert.Equal(certified, validationTakesItsCertificate);

            NodeHttp.PeerHandlerForTests = new CasterAnswers(JsonConvert.SerializeObject(block));
            try
            {
                var taken = await CasterBlockFetch.TryFetchBlockAsync(new Peers { PeerIP = "10.8.0.1", ValidatorAddress = peers[0].Address }, height, _first.Address);
                Assert.Equal(certified, taken != null);
            }
            finally { NodeHttp.PeerHandlerForTests = null; }
        }

        // ── A block that is not the elected producer's own for the height ──────────────────────────────────────

        /// <summary>
        /// The elected producer serves a block that names another producer and carries that one's signature, with a fault in
        /// what it carries. It has served no block: the round does not go on with the other producer, nothing is held
        /// against that one, and the elected producer is passed over.
        /// </summary>
        [Theory]
        [InlineData("contract-call-names-nothing")]
        [InlineData("sound")]
        public async Task ABlockNamingAnotherProducer_IsNotTakenFromTheElectedOne_AndNothingIsHeldAgainstTheOther(string kind)
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var height = tip + 1;
            var others = Block(_second, kind);
            Globals.HttpClientFactory = new Producer(others);

            Assert.Equal(_first.Address, await Elected());
            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.False(served);
            Assert.False(ProofUtility.WasServedByItsProducer(others));
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);

            Assert.Equal(tip, Globals.LastBlock.Height);
            Assert.False(ProofUtility.ProducedARefusedBlockAt(_second.Address, height));
            Assert.Equal(_second.Address, await Elected());

            // The same block is taken from the producer it names.
            var (fromItsOwn, _) = await ProofUtility.VerifyValAvailability("10.7.0.2", _second.Address, height);
            Assert.True(fromItsOwn);
        }

        [Fact]
        public async Task ABlockOfAnotherHeight_IsNotTakenAtTheFetch()
        {
            await StartElection();
            var height = Globals.LastBlock.Height + 1;
            var block = Block(_first, "sound");
            block.Height = height + 1;
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, _first.Key, _first.Pub);
            Globals.HttpClientFactory = new Producer(block);

            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);

            Assert.False(served);
            Assert.Null(draft);
            Assert.False(ProofUtility.WasServedByItsProducer(block));
        }

        /// <summary>
        /// The agreed winner served nothing and the round went on with another producer's block, got from a caster. When that
        /// block is not committed, the winner is passed over at the height: it has still served no block of its own.
        /// </summary>
        [Fact]
        public async Task WhenAnotherProducersBlockTakenInTheWinnersPlaceIsRefused_TheWinnerIsPassedOver()
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var height = tip + 1;
            var inItsPlace = Block(_second, "contract-call-names-nothing");
            Globals.HttpClientFactory = new Producer(inItsPlace);

            Assert.Equal(_first.Address, await Elected());
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _second.Address, inItsPlace, ProducerIp);

            Assert.Equal(tip, Globals.LastBlock.Height);
            Assert.Equal(_second.Address, await Elected());
            // The copy came through a caster, so its fault is not held against the producer it names.
            Assert.False(ProofUtility.ProducedARefusedBlockAt(_second.Address, height));
        }

        [Fact]
        public async Task WhenAnotherProducersBlockTakenInTheWinnersPlaceIsSound_ItIsCommitted()
        {
            await StartElection();
            var height = Globals.LastBlock.Height + 1;
            var inItsPlace = Block(_second, "sound");
            Globals.HttpClientFactory = new Producer(inItsPlace);

            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _second.Address, inItsPlace, ProducerIp);

            Assert.Equal(height, Globals.LastBlock.Height);
        }

        /// <summary>A block whose transaction list holds an entry that is no transaction is refused like any other: validation answers, and nothing escapes it.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockWithAnEntryThatIsNoTransaction_IsRefused_AndValidationAnswers(bool validateOnly)
        {
            await StartElection();
            var block = Block(_first, "sound");
            var root = block.MerkleRoot;
            block.Transactions.Add(null!);
            if (!validateOnly)
                Globals.CasterApprovedBlockHashDict[block.Height] = block.Hash; // the casters agreed on it: the commit judges it

            Assert.False(await BlockValidatorService.ValidateBlock(block, false, validateOnly: validateOnly));

            Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            block.Transactions.RemoveAt(1);
            Assert.Equal(root, block.MerkleRootOf());
            Assert.True(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));
        }

        // ── Honest producers ────────────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("sound")]
        [InlineData("a-transfer")]
        public async Task ASoundBlock_IsTakenAtTheFetchAndCommitted(string kind)
        {
            await StartElection();
            var height = Globals.LastBlock.Height + 1;
            Globals.HttpClientFactory = new Producer(Block(_first, kind));

            var (served, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.True(served);
            Assert.False(ProofUtility.NotTakenOnThisNodesAccount(_first.Address, height));
            Assert.True(ProofUtility.WasServedByItsProducer(draft));
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);

            Assert.True(height == Globals.LastBlock.Height, string.Join(", ", BlockDiagnostics.RollbackSnapshot().TakeLast(3).Select(r => $"{r.Location} {r.Message}")));
            Assert.False(BlockValidatorService.WasRefusedForItsContents(height, draft!.Hash));
        }

        /// <summary>
        /// The signature is outside the block hash, so a copy passed on can lose it and keep the hash the casters agreed on.
        /// The producer served this node the sound block; the copy the round ends up with is refused, and the producer stays in.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("spoiled")]
        public async Task ACopyPassedOnWithItsSignatureSpoiled_DoesNotLeaveItsProducerOut(string? signature)
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var height = tip + 1;
            var sound = Block(_first, "sound");
            Globals.HttpClientFactory = new Producer(sound);
            var (served, _) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.True(served);

            var passedOn = JsonConvert.DeserializeObject<VfxBlock>(JsonConvert.SerializeObject(sound))!;
            passedOn.ValidatorSignature = signature == null ? null! : SignatureService.CreateSignature(sound.Hash, _caster.Key, _caster.Pub);
            Assert.Equal(sound.Hash, passedOn.GetBlockHash());
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, passedOn, ProducerIp);

            Assert.Equal(tip, Globals.LastBlock.Height); // the copy is refused
            Assert.False(BlockValidatorService.WasRefusedForItsContents(height, sound.Hash));
            Assert.False(ProofUtility.ProducedARefusedBlockAt(_first.Address, height));
            Assert.Equal(_first.Address, await Elected());

            // And its own copy is still taken.
            var (again, draft) = await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height);
            Assert.True(again);
            await BlockcasterNode.SettleAgreedRoundAsync(height, _first.Address, _first.Address, draft, ProducerIp);
            Assert.Equal(height, Globals.LastBlock.Height);
        }

        /// <summary>A failure of this node while it judges a sound block's transactions says nothing about the block.</summary>
        [Fact]
        public async Task AFaultOfThisNodeWhileABlocksContentsAreJudged_IsNotHeldAgainstItsProducer()
        {
            await StartElection();
            var block = Block(_first, "a-transfer");
            var reached = 0;
            BlockValidatorService.BlockGuardForTests = _ => { reached++; throw new IOException("this node's disk"); };

            Assert.False(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));

            Assert.Equal(1, reached);
            Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            BlockValidatorService.BlockGuardForTests = null;
            Assert.True(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));
        }

        /// <summary>Nor does a throw before the block's own contents are judged: what is read until then can differ between copies of one block.</summary>
        [Fact]
        public async Task AThrowBeforeABlocksContentsAreJudged_IsNotHeldAgainstItsProducer()
        {
            await StartElection();
            var block = Block(_first, "sound");
            var calls = 0;
            SignatureService.BeforeVerifyForTests = () => { if (calls++ == 0) throw new InvalidOperationException("thrown where the block's signature is checked"); };

            Assert.False(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));

            Assert.True(calls >= 1);
            Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            SignatureService.BeforeVerifyForTests = null;
            Assert.True(await BlockValidatorService.ValidateBlock(block, false, validateOnly: true));
        }

        // ── What is counted against a candidate's reachability ─────────────────────────────────────────────────

        private async Task<Proof> ProofOf(V producer) =>
            (await ProofUtility.GenerateProofs()).Single(p => p.Address == producer.Address);

        /// <summary>
        /// A candidate whose block is not on this node's tip is not counted for it. When it later fails the check at the same
        /// height for a reason of its own (it says it is not ready, its version is out of date), that failure is counted.
        /// </summary>
        [Theory]
        [InlineData("not-ready")]
        [InlineData("old-version")]
        public async Task AFailureOfTheCandidatesOwn_IsCounted_AfterABlockNotTakenForThisNodesTip(string then)
        {
            await StartElection();
            var height = Globals.LastBlock.Height + 1;
            var node = new Producer(Block(_first, "another-predecessor"));
            Globals.HttpClientFactory = node;
            var proof = await ProofOf(_first);
            var candidate = Globals.NetworkValidators[_first.Address];

            Assert.False((await ProofUtility.VerifyWinnerAvailability(proof, height)).Item1);
            Assert.False(BlockcasterNode.CountsAgainstCandidate(candidate, _first.Address, height));

            if (then == "not-ready")
            {
                node.Ready = "false";
                Assert.False((await ProofUtility.VerifyWinnerAvailability(proof, height)).Item1);
            }
            else
            {
                node.Version = "0.0.1";
                Assert.False((await ProofUtility.VerifyValAvailability(ProducerIp, _first.Address, height)).Item1);
            }
            Assert.True(BlockcasterNode.CountsAgainstCandidate(candidate, _first.Address, height));
        }

        /// <summary>A failure while a judged block is written to this node's store is this node's: it is not held against the producer.</summary>
        [Fact]
        public async Task AFailureToStoreASoundBlock_IsNotHeldAgainstItsProducer()
        {
            await StartElection();
            var tip = Globals.LastBlock.Height;
            var block = Block(_first, "sound");
            Globals.CasterApprovedBlockHashDict[block.Height] = block.Hash; // the casters agreed on it: the commit judges it
            BlockchainData.FailBlockInsertForTests = () => true;
            try
            {
                Assert.False(await BlockValidatorService.ValidateBlock(block, false));
            }
            finally { BlockchainData.FailBlockInsertForTests = null; }

            Assert.Equal(tip, Globals.LastBlock.Height);
            Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            Assert.True(await BlockValidatorService.ValidateBlock(block, false));
            Assert.Equal(tip + 1, Globals.LastBlock.Height);
        }

        private sealed class CasterAnswers : HttpMessageHandler
        {
            private readonly string _body;
            public CasterAnswers(string body) => _body = body;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body, System.Text.Encoding.UTF8, "application/json") });
        }

        /// <summary>The producer's node as the fetch reaches it, and the other casters' votes for the block it serves.</summary>
        private sealed class Producer : IHttpClientFactory
        {
            private readonly string _block, _vote;
            /// <summary>What the node answers when asked for its version, and whether it is ready to produce.</summary>
            public string Version = "999.0.0", Ready = "true";
            public Producer(VfxBlock block)
            {
                _block = JsonConvert.SerializeObject(block).Replace("\\u0085", "\u0085"); // served as it is, not as this node writes it
                _vote = JsonConvert.SerializeObject(new { block.Hash, block.Validator, block.Height, Committed = false });
            }
            public HttpClient CreateClient(string name) => new HttpClient(new Handler(this));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Producer _node;
                public Handler(Producer node) => _node = node;
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                {
                    var path = request.RequestUri!.AbsolutePath;
                    var body = path.Contains("/GetWalletVersion") ? _node.Version : path.Contains("/ProducerReady") ? _node.Ready
                        : path.Contains("/VerifyBlock/") ? _node._block : path.Contains("/GetBlockHash/") ? _node._vote : "0";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
                }
            }
        }
    }
}
