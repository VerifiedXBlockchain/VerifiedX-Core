using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.SlashableMessageV2Height a caster's block attestation and an election record name their chain: the
    /// network and the hash of its genesis block. A signature made for one chain is then valid on no other, so it can never
    /// be shown as evidence against its signer on another chain. Below the height the V1 forms are signed and verified as
    /// before, every signer and verifier reading them from ConsensusMessageFormatter.FormatAttestation. From it a verifier
    /// reads the text each signer carried (AttestationV2), and no text is rebuilt.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ChainNamingMessageTests : IDisposable
    {
        private const long Height = 50;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorCertEnforce = Globals.CertEnforceHeight;
        private readonly long _priorGate = Globals.SlashableMessageV2Height;
        private readonly bool _priorTestNet = Globals.IsTestNet;
        private readonly bool _priorCustom = Globals.IsCustomTestNet;
        private readonly string _priorCustomName = Globals.CustomTestNetName;
        private readonly ConcurrentBag<Peers> _priorBag = Globals.BlockCasters;
        private readonly bool _priorIsCaster = Globals.IsBlockCaster;
        private readonly List<(PrivateKey Key, string Pub, string Address)> _members = new();
        private readonly string _genesis = new string('9', 64);

        public ChainNamingMessageTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"chain_naming_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            ConsensusMessageFormatter.ForgetGenesisForTests();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = _genesis, Transactions = new List<Transaction>() });
            CasterMembershipStore.InvalidateCache();
            Globals.CertEnforceHeight = 1;
            Globals.IsBlockCaster = false;
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            Globals.LastBlock = new Block { Height = Height - 1, Timestamp = TimeUtil.GetTime() };
            Globals.BlockCasters = new ConcurrentBag<Peers>();
            for (var i = 0; i < 3; i++)
            {
                var m = NewKey();
                _members.Add(m);
                Globals.BlockCasters.Add(new Peers { ValidatorAddress = m.Address, PeerIP = "" });
            }
        }

        public void Dispose()
        {
            Globals.LastBlock = _priorLastBlock;
            Globals.CertEnforceHeight = _priorCertEnforce;
            Globals.SlashableMessageV2Height = _priorGate;
            Globals.IsTestNet = _priorTestNet;
            Globals.IsCustomTestNet = _priorCustom;
            Globals.CustomTestNetName = _priorCustomName;
            Globals.BlockCasters = _priorBag;
            Globals.IsBlockCaster = _priorIsCaster;
            CasterMembershipStore.InvalidateCache();
            ConsensusMessageFormatter.ForgetGenesisForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static Block NewBlock() => new()
        {
            Height = Height, Version = ConsensusCertificateRules.MinBlockVersion, Hash = new string('a', 64), PrevHash = new string('b', 64),
            Validator = "xProducer", Timestamp = TimeUtil.GetTime(),
        };

        private Block Certified(Func<Block, string> message, bool carried = false)
        {
            var block = NewBlock();
            block.ConsensusCertificate = new ConsensusCertificate
            {
                BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = block.Validator, PrevHash = block.PrevHash,
                Attestations = _members.Select(m => new CasterAttestation
                {
                    CasterAddress = m.Address, Timestamp = TimeUtil.GetTime(), Signature = SignatureService.CreateSignature(message(block), m.Key, m.Pub),
                    Text = carried ? message(block) : null,
                }).ToList(),
            };
            return block;
        }

        private static string V1(Block b) => ConsensusMessageFormatter.FormatAttestationV1(b.Height, b.Hash, b.Validator, b.PrevHash);
        /// <summary>The six-field form that named the chain before the ten-field text; nothing in the node builds it any more.</summary>
        private static string V2(Block b) => $"VFX_ATTEST_V2|{ConsensusMessageFormatter.ChainId}|{b.Height}|{b.Hash.ToLowerInvariant()}|{b.Validator}|{b.PrevHash.ToLowerInvariant()}";

        /// <summary>The ten-field text a caster signs for <paramref name="b"/> where no membership chain judges its height.</summary>
        private static string Text(Block b) => AttestationV2.Build(new AttestationV2Fields(ConsensusMessageFormatter.ChainIdAt(b.Height), b.Height, b.Hash,
            b.Validator, b.PrevHash, b.Timestamp, AttestationV2.None, new List<GaveUpEntry>(), AttestationV2.None));

        [Fact]
        public void BelowTheHeight_TheAttestationIsTheV1Form_AndAV1CertificateVerifies()
        {
            Globals.SlashableMessageV2Height = Height + 1;
            var b = NewBlock();
            Assert.Equal(V1(b), ConsensusMessageFormatter.FormatAttestation(b.Height, b.Hash, b.Validator, b.PrevHash));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(V1)));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(V2)));
        }

        [Fact]
        public void FromTheHeight_TheAttestationNamesTheChain_AndOnlyACertificateCarryingItsSignedTextsVerifies()
        {
            Globals.SlashableMessageV2Height = Height;
            var b = NewBlock();
            Assert.StartsWith("VFX_ATTEST_V2|mainnet:" + _genesis + ":0|" + Height + "|", Text(b));
            Assert.True(ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(Text, carried: true)));
            // No text is rebuilt from the block: signatures without their text, or over the V1 or six-field forms, count for nothing.
            Assert.Throws<InvalidOperationException>(() => ConsensusMessageFormatter.FormatAttestation(b.Height, b.Hash, b.Validator, b.PrevHash));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(Text)));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(V2)));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(V2, carried: true)));
            Assert.False(ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(V1)));
        }

        [Fact]
        public void TheChainIsTheNetworkAndItsGenesis_SoTheSameBlockOnAnotherNetworkIsAnotherMessage()
        {
            Globals.SlashableMessageV2Height = 0;
            var b = NewBlock();
            var mainnet = V2(b);
            Globals.IsTestNet = true;
            var testnet = V2(b);
            Globals.IsCustomTestNet = true;
            Globals.CustomTestNetName = "Marigold";
            var marigold = V2(b);
            Assert.Equal("testnet-marigold", ConsensusMessageFormatter.NetworkName);
            Assert.Equal(3, new[] { mainnet, testnet, marigold }.Distinct().Count());

            // Another genesis is another chain.
            ConsensusMessageFormatter.ForgetGenesisForTests();
            BlockchainData.GetBlocks().DeleteMany(x => x.Height == 0);
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = new string('8', 64), Transactions = new List<Transaction>() });
            Assert.NotEqual(marigold, V2(b));
        }

        [Fact]
        public void ANodeWithoutItsGenesisBlock_SignsAndVerifiesNothingThatNamesTheChain()
        {
            Globals.SlashableMessageV2Height = Height;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            BlockchainData.GetBlocks().DeleteMany(x => x.Height == 0);
            var b = NewBlock();
            Assert.Throws<NodeStateFaultException>(() => AttestationV2.ExpectedFor(b));
            Assert.Throws<NodeStateFaultException>(() => ConsensusCertificateVerifier.VerifyOrNotRequired(Certified(V1)));
            // Below the height nothing changes.
            Globals.SlashableMessageV2Height = Height + 1;
            Assert.Equal(V1(b), ConsensusMessageFormatter.FormatAttestation(b.Height, b.Hash, b.Validator, b.PrevHash));
        }

        [Fact]
        public void AnElectionRecordInForceFromTheHeight_NamesTheChain_AndOneBeforeItKeepsItsNetworkWord()
        {
            var record = new CasterMembershipRecord
            {
                RecordSeq = 7, EffectiveFromHeight = 1_000, PrevRecordHash = new string('c', 64), ChangeType = VreeElection.EmergencyElectionChangeType,
                ChangedAddress = "", Casters = new List<CasterInfo> { new() { Address = "xCaster1", PeerIP = "10.0.0.1", PublicKey = "04aa" } },
                EpochHash = new string('d', 64), Rung = 1, SchemeVersion = 1,
            };
            Globals.SlashableMessageV2Height = 1_001;
            var before = CasterMembershipStore.CanonicalPayload(record);
            Assert.Contains("|VREE-V1|mainnet|", before);
            // From the height it is the V2 election text, which names the chain with its epoch at the record's height.
            Globals.SlashableMessageV2Height = 1_000;
            var after = CasterMembershipStore.CanonicalPayload(record);
            Assert.StartsWith("VFX_ELECT_V2|mainnet:" + _genesis + ":0|", after);
            Assert.NotEqual(CasterMembershipStore.ComputeRecordHash(record), ComputeAt(record, 1_001));

            // A maintenance hold keeps the suffix form at the height.
            record.ChangeType = VreeElection.MaintenanceHoldChangeType;
            Assert.Contains("|VREE-V2|mainnet:" + _genesis + "|", CasterMembershipStore.CanonicalPayload(record));
        }

        private static string ComputeAt(CasterMembershipRecord r, long gate)
        {
            var prior = Globals.SlashableMessageV2Height;
            Globals.SlashableMessageV2Height = gate;
            try { return CasterMembershipStore.ComputeRecordHash(r); }
            finally { Globals.SlashableMessageV2Height = prior; }
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryAttestationSignerAndVerifier_ReadsTheFormFromTheSharedFormatter()
        {
            // The V1 form is named in one place only: the shared formatter that picks the form by height.
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !Directory.Exists(Path.Combine(root.FullName, "VerifiedXCore", "Services"))) root = root.Parent;
            Assert.NotNull(root);
            var callers = Directory.GetFiles(Path.Combine(root!.FullName, "VerifiedXCore"), "*.cs", SearchOption.AllDirectories)
                .Where(f => File.ReadAllText(f).Contains("FormatAttestationV1("))
                .Select(Path.GetFileName).ToList();
            Assert.Equal(new[] { "ConsensusMessageFormatter.cs" }, callers);
        }
    }
}
