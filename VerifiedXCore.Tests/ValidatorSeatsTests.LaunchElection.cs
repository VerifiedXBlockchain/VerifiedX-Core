using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The elections of a new chain with every launch setting on together (CustomTestNetHeightsTests.AllLaunchSettings). The electors, their
    /// addresses, bonds and seats, the seeds and the records in force are read from the chain's own blocks and state; only the
    /// network, the clock and which validator answers are the test's.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private static string LaunchHash(string of) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(of))).ToLowerInvariant();

        /// <summary>The validators of a new chain, one process standing in for all their nodes.</summary>
        private sealed class LaunchNetwork : IDisposable
        {
            private readonly Func<(string Address, PrivateKey? Key, string PublicKey)> _priorKey = VreeService.LocalKey;
            private readonly Func<string, string, Task<string?>> _priorGet = VreeService.HttpGet;
            private readonly Func<string, string, string, Task<string?>> _priorPost = VreeService.HttpPost;
            private readonly Func<string, long, Task<MembershipRecordResponse?>> _priorFetch = CasterDiscoveryService.FetchMembershipResponse;
            private readonly AsyncLocal<V?> _answers = new();
            private readonly CustomTestNetHeightsTests.AllLaunchSettings _settings;
            private readonly string _chain = Guid.NewGuid().ToString("N");
            private readonly IReadOnlyList<V> _validators;
            private readonly Block _genesis = new() { Height = 0, PrevHash = "Genesis Block", StateRoot = "root0", Validator = "", Version = 1, Timestamp = TimeUtil.GetTime() - 100_000, Transactions = new List<Transaction>() };

            public LaunchNetwork(IReadOnlyList<V> validators)
            {
                _validators = validators;
                _genesis.MerkleRoot = _genesis.MerkleRootOf();
                _genesis.Hash = _genesis.GetBlockHash();
                _settings = new CustomTestNetHeightsTests.AllLaunchSettings(_genesis.Hash);
                Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>();
                Globals.IsChainSynced = true;
                Globals.IsResyncing = Globals.IsBlockCaster = false;
                Globals.LastBlockAddedTimestamp = 0;
                VreeService.LocalKey = () => _answers.Value is { } v ? (v.Address, v.Key, v.Pub) : ("", null, "");
                VreeService.HttpPost = (_, _, _) => Task.FromResult<string?>("Appended");
                VreeService.HttpGet = (ip, path) =>
                {
                    var parts = path.Split('/', '?');
                    if (parts[0] != "GetElectionSignature" || _validators.FirstOrDefault(v => Ip(v) == ip) is not { } asked) return Task.FromResult<string?>(null);
                    _answers.Value = asked;
                    return Task.FromResult<string?>(JsonConvert.SerializeObject(VreeService.AnswerSignature(long.Parse(parts[1]), int.Parse(parts[2]),
                        asked: path.Contains("asked=") ? Uri.UnescapeDataString(path.Split("asked=")[1].Split('&')[0]) : null)));
                };
                CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(null);
                Forget();
            }

            private static void Forget()
            {
                ConsensusMessageFormatter.ForgetGenesisForTests();
                CasterMembershipStore.ClearAllForOperatorReset(); // the first record asks for certificates once in a process
                MembershipChain.ResetForTests();
                VreeElection.ClearCachesForTests();
                VreeService.ResetForTests();
                VrfSeed.ClearCacheForTests();
                CarriedRecordCompletion.ResetForTests();
                SigningRecord.ResetForTests();
                AttestationGuard.ResetForTests();
            }

            public void Dispose()
            {
                (VreeService.LocalKey, VreeService.HttpGet, VreeService.HttpPost, CasterDiscoveryService.FetchMembershipResponse) = (_priorKey, _priorGet, _priorPost, _priorFetch);
                Forget();
                _settings.Dispose();
                Globals.SyncKnownCastersFromBlockCasters();
            }

            private string Hash(long height) => height == 0 ? _genesis.Hash : LaunchHash($"{_chain}|{height}");
            private string Ip(V v) => $"8.8.8.{10 + _validators.ToList().FindIndex(x => x.Address == v.Address)}";
            public V Of(string address) => _validators.First(v => v.Address == address);
            public IEnumerable<V> Members(CasterMembershipRecord record) => record.Casters.Select(c => Of(c.Address));

            /// <summary>A registration or heartbeat of every validator, each at an address of its own.</summary>
            public Transaction[] All(TransactionType type) => _validators.Select(v =>
            {
                var tx = LifecycleTx(v, type);
                var data = JObject.Parse(tx.Data!);
                data["IPAddress"] = Ip(v);
                tx.Data = data.ToString(Formatting.None);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
                return tx;
            }).ToArray();

            /// <summary>The next block as a producer leaves it, <paramref name="age"/> seconds old. From the mix rule on it has a mix.</summary>
            public Block Next(long height, long age = 5, params Transaction[] txs)
            {
                var block = new Block
                {
                    Height = height, Hash = Hash(height), PrevHash = Globals.LastBlock.Height == height - 1 ? Globals.LastBlock.Hash : Hash(height - 1),
                    StateRoot = "root" + height, Validator = _validators[0].Address, Version = 4, Timestamp = TimeUtil.GetTime() - age, Transactions = txs.ToList(),
                };
                if (BlockVrf.Active(height)) block.VrfMix = LaunchHash($"{_chain}|mix|{height}");
                return block;
            }

            /// <summary>Block 0 and the record the seeds sign there, and block 1, which carries the anchor.</summary>
            public async Task Start()
            {
                await Take(_genesis);
                var seeds = _validators.Take(CasterMembershipStore.GenesisMinSeedSignatures).ToList();
                foreach (var seed in seeds) Globals.BootstrapCasterAddresses.Add(seed.Address); // keys of the test's own that may sign as seeds
                try
                {
                    var made = CasterMembershipStore.BuildGenesisRecord(CasterMembershipStore.GenesisBoundaryMargin);
                    var text = CasterMembershipStore.CanonicalPayload(made);
                    made.Signatures = seeds.Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(text, s.Key, s.Pub) }).ToList();
                    Assert.True(CasterMembershipStore.TryAppend(made, out var why), why);
                }
                finally { foreach (var seed in seeds) Globals.BootstrapCasterAddresses.Remove(seed.Address); }
                var first = Next(1);
                MembershipChain.AttachPending(first);
                await Take(first);
                Assert.NotEqual(long.MaxValue, Globals.CertEnforceHeight);
            }

            /// <summary>Stores a block and applies it, in the order a node does. It arrived when it was made.</summary>
            public async Task Take(Block block)
            {
                MembershipChain.WriteRow(block);
                BlockchainData.GetBlocks().InsertSafe(block);
                Assert.True(await StateData.UpdateTreis(block));
                Globals.LastBlock = block;
                Globals.LastBlockAddedTimestamp = block.Timestamp;
                MembershipChain.AfterCommit(block);
            }

            /// <summary>The rung that is open at the tip, collected by its first member from the electors, as its node does.</summary>
            public async Task<(VreeElection.ElectionView View, CasterMembershipRecord Record)> Elect()
            {
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: true);
                var view = VreeService.CurrentView();
                Assert.NotNull(view);
                var first = Of(VreeElection.RungMembers(view!.Epoch.Ranked, 0)[0]);
                Globals.ValidatorAddress = first.Address;
                _answers.Value = first;
                var own = VreeService.SignRung(view, 0, view.ReplacesUnreachable(0) ? new List<string>() : null);
                Assert.True(own.Signature != null, own.Refusal);
                await VreeService.CollectRungAsync(view, 0, first.Address, view.ReplacesUnreachable(0) ? new List<string>() : null);
                var record = CasterMembershipStore.GetCurrent()!;
                Assert.True(VreeElection.IsElectionRecord(record), $"nothing was elected: the newest record is a {record.ChangeType}");
                Assert.Equal((0, view.EffectiveFor(0), view.Epoch.RatifyNeeded), (record.Rung, record.EffectiveFromHeight, record.Signatures.Count));
                return (view, record);
            }

            /// <summary>
            /// The first block of an elected committee: made by a validator's node as it makes its own, given the record by the casters that certify
            /// it, and judged whole and taken by a node that does not hold the record. With a certificate of validators it did not elect it is not taken.
            /// </summary>
            public async Task TakeTheFirstBlockOf(CasterMembershipRecord elected, V producer)
            {
                var before = Globals.LastBlock;
                Assert.Null(VrfSeed.Ineligibility(producer.Address, before.Height + 1));
                var block = await Made(before, producer);
                Assert.Null(BlockVrf.Refusal(block, BlockVrf.PreviousOf(block)));

                VreeElection.AttachRecord(block);
                Assert.Equal(elected.RecordHash, block.MembershipRecord?.RecordHash);
                Certify(block, _validators.Except(Members(elected)).Take(3));
                Assert.False(ConsensusCertificateVerifier.HasValidCertificate(block)); // validators it did not elect
                var notElected = Relayed(block);
                Certify(block, Members(elected).Take(3));

                Assert.True(CasterMembershipStore.RestoreRecordsFrom(elected, new List<CasterMembershipRecord>())); // a node the news has not reached
                Assert.NotEqual(elected.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                Assert.Equal(VreeElection.CarriedVerdict.Valid, VreeElection.JudgeCarried(block));
                Assert.Null(VreeElection.PrepareBlockRecord(block));
                Assert.True(ConsensusCertificateVerifier.HasValidCertificate(block));
                Assert.False(await BlockValidatorService.ValidateBlock(notElected, false));
                Assert.Equal("BlockValidatorService.ValidateBlock()-cert", BlockDiagnostics.MostRecentRollbackTag());
                Assert.Equal(before.Hash, Globals.LastBlock.Hash);
                Assert.NotEqual(elected.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                var taken = await BlockValidatorService.ValidateBlock(Relayed(block), false);
                Assert.True(taken, BlockDiagnostics.MostRecentRollbackTag());
                Assert.Equal((block.Height, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                Assert.Equal(block.Height, StateData.StateAppliedThrough); // in full, or the node would hold its state for repair
                Assert.Equal(elected.RecordHash, BlockchainData.GetBlockByHeight(block.Height)!.MembershipRecord?.RecordHash);
                Assert.Equal(elected.RecordHash, MembershipChain.RecordFor(block.Height + 1)!.RecordHash);
                Assert.Equal(elected.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            }

            private static Block Relayed(Block block) => JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(block))!;

            /// <summary>The next block as the node of <paramref name="producer"/> makes it: with its reward, its answer for the round and its proof, checked by itself.</summary>
            private static async Task<Block> Made(Block before, V producer)
            {
                var height = before.Height + 1;
                AccountData.GetAccounts().InsertSafe(new Account { Address = producer.Address, PublicKey = producer.Pub, PrivateKey = producer.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = producer.Address;
                var answer = ProofUtility.ComputeVrf(producer.Pub, height, VrfSeed.ThirdInput(height, before.Hash) ?? before.Hash).ProofHash;
                var block = await BlockchainData.CraftBlock_V5(producer.Address, 0, answer, height, validateOnly: true);
                Assert.True(block != null, BlockDiagnostics.MostRecentRollbackTag());
                Assert.Equal(before.Hash, block!.PrevHash);
                return block;
            }

            /// <summary>The certificate of these casters, in the text the block's height asks for.</summary>
            private static void Certify(Block block, IEnumerable<V> casters)
            {
                var names = AttestationV2.ExpectedFor(block)!;
                var text = AttestationV2.Build(new AttestationV2Fields(names.Chain, names.Height, names.Block, names.Winner, names.Prev, block.Timestamp, names.Committee,
                    new List<GaveUpEntry>(), names.Digest!));
                block.ConsensusCertificate = new ConsensusCertificate
                {
                    BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                    Attestations = casters.Select(v => new CasterAttestation { CasterAddress = v.Address, Signature = SignatureService.CreateSignature(text, v.Key, v.Pub), Text = text }).ToList(),
                };
            }
        }

        /// <summary>
        /// The seeds' committee serves until the end of the first drawn term, and the seats elect the next one. That one falls silent in the
        /// second epoch, whose anchor block has a mix, and the seats elect again. Both committees begin.
        /// </summary>
        [Fact]
        public async Task LaunchValues_TheSeatsReplaceTheSeedsCommittee_AndThenOneThatFellSilent()
        {
            ResetForFirstSeats();
            var validators = _old.Concat(_late).ToList();
            using var network = new LaunchNetwork(validators);
            await network.Start();
            var seeds = MembershipChain.RecordFor(2)!;
            Assert.Equal("Genesis", seeds.ChangeType);

            var founders = Launch(nameof(Globals.ValidatorBondGrandfatherHeight));
            await network.Take(network.Next(founders, txs: network.All(TransactionType.VBTC_V2_VALIDATOR_REGISTER)));
            foreach (var height in new[] { founders + 1, Globals.ValidatorBondHeight, Globals.ValidatorBondHeight + 1, Globals.SeatPopulationHeight }) await network.Take(network.Next(height));
            Assert.Equal(validators.Count, Members(Globals.SeatPopulationHeight).Count);

            // The first drawn term. Its rotation opens before the end, and its committee follows the seeds' after it.
            var term = VreeElection.TermOf(seeds, MembershipChain.BySeqAt(Globals.SeatPopulationHeight + 1))!;
            Assert.Equal(Globals.SeatPopulationHeight + Globals.SeatChangePointBlocks, term.LapseHeight);
            await network.Take(network.Next(VreeElection.RotationOpensAt(term) - 1, txs: network.All(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)));
            await network.Take(network.Next(VreeElection.RotationOpensAt(term)));
            var (rotation, drawn) = await network.Elect();
            Assert.True(rotation.IsRotation);
            Assert.Equal(validators.Count, rotation.Epoch.Electors.Count);
            Assert.Equal(term.LapseHeight + VreeElection.HandoverBlocks, drawn.EffectiveFromHeight);
            await network.Take(network.Next(term.LapseHeight));
            Assert.Equal(validators.Count, Members(term.LapseHeight).Count);
            await network.Take(network.Next(drawn.EffectiveFromHeight - 1));
            await network.TakeTheFirstBlockOf(drawn, validators[0]);

            // The second epoch, inside the drawn committee's term. Its anchor is above the mix rule's start.
            var anchor = VrfSeed.AnchorHeight(Globals.VrfSeedHeight + Globals.VrfEpochBlocks);
            Assert.True(anchor > drawn.EffectiveFromHeight);
            await network.Take(network.Next(anchor - 1, txs: network.All(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)));
            await network.Take(network.Next(anchor));
            var stall = Globals.VrfSeedHeight + Globals.VrfEpochBlocks + 50;
            await network.Take(network.Next(stall, age: VreeElection.ElectSeconds + 60));
            var (emergency, elected) = await network.Elect();
            Assert.False(emergency.IsRotation);
            Assert.False(emergency.GoverningLapsed);
            Assert.Equal(drawn.RecordHash, emergency.Prev.RecordHash);
            Assert.Equal(anchor, emergency.Epoch.Anchor);
            Assert.Equal(BlockchainData.GetBlockByHeight(anchor)!.VrfMix, emergency.Epoch.Seed);
            Assert.Empty(elected.Casters.Select(c => c.Address).Intersect(drawn.Casters.Select(c => c.Address)));
            await network.TakeTheFirstBlockOf(elected, network.Members(elected).First());
        }
    }
}
