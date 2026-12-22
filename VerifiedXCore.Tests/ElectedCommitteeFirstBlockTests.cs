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
    /// draft carries none, so a block fetched for a round keeps a record only when it is the valid election for that block.
    /// Here the membership chain runs, an election two thirds of the electorate signed takes effect at the next block, this
    /// node is one of the five elected casters and the other four sign the copy they fetch as this node's own code has it.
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
        /// The membership chain runs from block 90 under a committee that is leaving, and a ratified election takes effect at
        /// the next block. <paramref name="namedCommittee"/>: attestations name the committee they are made under.
        /// </summary>
        private async Task StartAtAnElection(bool namedCommittee)
        {
            await Start();
            var tip = Globals.LastBlock;
            tip.Hash = Sha("tip");
            VrfSeed.BlockHashAt = h => h == tip.Height ? tip.Hash : Sha($"block-{h}");
            VreeElection.BlockAt = h => h == Globals.LastBlock.Height ? Globals.LastBlock : new VfxBlock { Height = h, Hash = VrfSeed.BlockHashAt(h)!, Timestamp = tip.Timestamp - 1_000 };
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
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 90, Hash = Sha("block-90"), Transactions = new List<VfxTx>() });
            DbContext.DB!.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(
                new MembershipChain.ChainRow { Id = 90, BlockHash = Sha("block-90"), IsRun = true, Records = new List<CasterMembershipRecord> { _old } });
            Globals.MembershipChainHeight = 90;
            Globals.MembershipAnchorRecordHash = _old.RecordHash;
            MembershipChain.ResetForTests();
            Assert.True(MembershipChain.ActiveAt(tip.Height + 1));

            var view = VreeElection.ViewAt(_old, tip.Height, tip.Hash, 400, CasterMembershipStore.GetBySeq, 400)!;
            _elected = view.Build(0);
            var payload = CasterMembershipStore.CanonicalPayload(_elected);
            var electors = _candidates.Concat(Signers.Take(2)).Where(v => view.Epoch.Electors.ContainsKey(v.Address) && v.Address != _elected.Casters[0].Address)
                .Take(view.Epoch.RatifyNeeded).ToList();
            Assert.Equal(view.Epoch.RatifyNeeded, electors.Count);
            _elected.Signatures = electors.Select(m => new RecordSignature { SignerAddress = m.Address, Signature = SignatureService.CreateSignature(payload, m.Key, m.Pub) }).ToList();
            Hold(_elected);
            Assert.Equal(_elected.RecordHash, CasterMembershipStore.GetForHeight(tip.Height + 1)!.RecordHash);

            var members = _elected.Casters.Select(c => _candidates.First(v => v.Address == c.Address)).ToList();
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

        private VfxBlock Draft()
        {
            var height = Globals.LastBlock.Height + 1;
            var reward = new VfxTx { FromAddress = "Coinbase_BlkRwd", ToAddress = _producer.Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Amount = 0.0M };
            reward.Build();
            var block = new VfxBlock
            {
                Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = Globals.LastBlock.Hash, Validator = _producer.Address, ChainRefId = "test-chain",
                Transactions = new List<VfxTx> { reward }, Timestamp = TimeUtil.GetTime(), NumOfTx = 1, ValidatorAnswer = ProofUtility.ComputeVrf(_producer.Pub, height, Globals.LastBlock.Hash).ProofHash,
            };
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
            ProofUtility.KeepOnlyAValidRecord(copy);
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
        [InlineData(true, "none")]
        [InlineData(true, "empty")]
        [InlineData(true, "extends-nothing-held")]
        [InlineData(true, "the-election")]
        [InlineData(false, "none")]
        [InlineData(false, "empty")]
        [InlineData(false, "extends-nothing-held")]
        [InlineData(false, "the-election")]
        public async Task TheFirstBlockOfAnElectedCommittee_IsCertifiedUnderTheElection_WhateverRecordTheCopyServedCarries(bool namedCommittee, string record)
        {
            await StartAtAnElection(namedCommittee);
            var height = Globals.LastBlock.Height + 1;
            var draft = Draft();
            draft.MembershipRecord = record switch
            {
                "none" => null,
                "empty" => new CasterMembershipRecord(),
                "extends-nothing-held" => ExtendsNothingHeld(height),
                _ => _elected,
            };
            var served = JsonConvert.SerializeObject(draft);
            Globals.HttpClientFactory = new Node(served, (peer, hash) => hash == draft.Hash && peer >= 0 && peer < _peers.Count ? JsonConvert.SerializeObject(new[] { PeerSigns(peer, served) }) : "[]");

            var (taken, fetched) = await ProofUtility.VerifyValAvailability(ProducerIp, _producer.Address, height);
            Assert.True(taken);
            Assert.Equal(record == "the-election" ? _elected.RecordHash : null, fetched!.MembershipRecord?.RecordHash);
            await BlockcasterNode.SettleAgreedRoundAsync(height, _producer.Address, _producer.Address, fetched, ProducerIp);

            Assert.True(Globals.LastBlock.Height == height, string.Join(" | ", BlockDiagnostics.RollbackSnapshot().OrderByDescending(r => r.TimeUtc).Take(3).Select(r => $"{r.Location} {r.Message}")));
            Assert.Equal(draft.Hash, Globals.LastBlock.Hash);
            Assert.Equal(_elected.RecordHash, Globals.LastBlock.MembershipRecord?.RecordHash);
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
