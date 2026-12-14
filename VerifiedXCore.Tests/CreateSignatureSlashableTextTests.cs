using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The local API's CreateSignature route signs any text with any wallet key. From the slashable-message height (and,
    /// for finality votes, the finality vote height) it refuses the texts two of which are slashing evidence, for every
    /// key, the validator's included; ordinary messages still sign, and below the gates nothing changes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CreateSignatureSlashableTextTests : IDisposable
    {
        private const long V2Gate = 1_000;
        private const long FinalityGate = 2_000;
        private static readonly string Genesis = new('a', 64);
        private static readonly string Chain = "testnet:" + Genesis + ":0";
        private static readonly string HashB = new('b', 64);
        private static readonly string HashC = new('c', 64);
        private static readonly string HashD = new('d', 64);

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly long _priorV2Height = Globals.SlashableMessageV2Height;
        private readonly long _priorFinalityHeight = Globals.FinalityVoteHeight;
        private readonly long _priorEpochBlocks = Globals.FinalityEpochBlocks;

        private readonly string _validator;
        private readonly string _wallet;

        public CreateSignatureSlashableTextTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"create_sig_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();

            _validator = AddAccount();
            _wallet = AddAccount();
            Globals.ValidatorAddress = _validator;

            Globals.SlashableMessageV2Height = V2Gate;
            Globals.FinalityVoteHeight = FinalityGate;
            Globals.FinalityEpochBlocks = 50;
        }

        public void Dispose()
        {
            Globals.SlashableMessageV2Height = _priorV2Height;
            Globals.FinalityVoteHeight = _priorFinalityHeight;
            Globals.FinalityEpochBlocks = _priorEpochBlocks;
            Globals.ValidatorAddress = _priorValidator;
            Globals.LastBlock = _priorLastBlock;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string AddAccount()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = address, PublicKey = pub, PrivateKey = key.secret.ToString("x"), Balance = 0M });
            return address;
        }

        private static void TipAt(long height) => Globals.LastBlock = new Block { Height = height };

        private static string Attestation(long height) =>
            AttestationV2.Build(new AttestationV2Fields(Chain, height, HashB, "xWinner1", HashC, 1_700_000_000, AttestationV2.None,
                Array.Empty<GaveUpEntry>(), AttestationV2.None));

        private static string Election(long effective) =>
            ElectionTextV2.Build(Chain, new CasterMembershipRecord
            {
                RecordSeq = 4, EffectiveFromHeight = effective, PrevRecordHash = HashC, ChangeType = VreeElection.EmergencyElectionChangeType,
                ChangedAddress = "", EpochHash = HashD, Rung = 0, SchemeVersion = 1, LapseHeight = effective + 100,
                Casters = new[] { "xCasterA", "xCasterB", "xCasterC" }.Select(a => new CasterInfo { Address = a }).ToList(),
            });

        /// <summary>A finality vote whose target checkpoint is at <paramref name="targetHeight"/> (a multiple of 50).</summary>
        private string Finality(long targetHeight) =>
            FinalityVote.Build(Chain, targetHeight / 50 - 1, HashB, targetHeight / 50, HashC, HashD, _validator);

        private string Text(string kind, long height) => kind switch
        {
            "attestation" => Attestation(height),
            "election" => Election(height),
            "finality" => Finality(height),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        private string Key(string who) => who == "validator" ? _validator : _wallet;

        private static long Gate(string kind) => kind == "finality" ? FinalityGate : V2Gate;

        private static async Task<string> Sign(string message, string address) => await new V1Controller().CreateSignature(message, address);

        private static void AssertSigned(string signature, string message, string address)
        {
            Assert.False(signature.StartsWith("ERROR"), signature);
            Assert.True(SignatureService.VerifySignature(address, message, signature));
        }

        private static void AssertRefused(string answer) => Assert.StartsWith("ERROR - This text is a ", answer);

        public static TheoryData<string, string> KindsAndKeys()
        {
            var data = new TheoryData<string, string>();
            foreach (var kind in new[] { "attestation", "election", "finality" })
                foreach (var who in new[] { "validator", "wallet" })
                    data.Add(kind, who);
            return data;
        }

        [Fact]
        public void TheTextsBuiltHereAreTheSlashableKinds()
        {
            Assert.True(AttestationV2.TryParse(Attestation(V2Gate), out _));
            Assert.StartsWith(ElectionTextV2.Tag + "|", Election(V2Gate));
            Assert.True(FinalityVote.TryParse(Finality(FinalityGate), out _, out _));
        }

        [Theory]
        [MemberData(nameof(KindsAndKeys))]
        public async Task ASlashableText_IsRefusedWhenTheNextBlockIsAtTheGate(string kind, string who)
        {
            var gate = Gate(kind);
            TipAt(gate - 1);

            AssertRefused(await Sign(Text(kind, gate), Key(who)));
        }

        [Theory]
        [MemberData(nameof(KindsAndKeys))]
        public async Task ASlashableText_IsRefusedAboveTheGate(string kind, string who)
        {
            var gate = Gate(kind);
            TipAt(gate + 500);

            AssertRefused(await Sign(Text(kind, gate + 450), Key(who)));
        }

        [Theory]
        [MemberData(nameof(KindsAndKeys))]
        public async Task BelowTheGate_ATextForAHeightPastIt_IsRefused(string kind, string who)
        {
            // Signed early, it would become evidence once the chain reached its height.
            var gate = Gate(kind);
            TipAt(gate - 200);

            AssertRefused(await Sign(Text(kind, gate + 50), Key(who)));
        }

        [Theory]
        [MemberData(nameof(KindsAndKeys))]
        public async Task BelowTheGate_ATextBelowIt_IsSignedAsBefore(string kind, string who)
        {
            var gate = Gate(kind);
            TipAt(gate - 200);
            var text = Text(kind, gate - 100);

            AssertSigned(await Sign(text, Key(who)), text, Key(who));
        }

        [Theory]
        [MemberData(nameof(KindsAndKeys))]
        public async Task WithTheGatesUnset_EveryTextIsSignedAsBefore(string kind, string who)
        {
            Globals.SlashableMessageV2Height = long.MaxValue;
            Globals.FinalityVoteHeight = long.MaxValue;
            TipAt(5_000);
            var text = Text(kind, 5_000);

            AssertSigned(await Sign(text, Key(who)), text, Key(who));
        }

        [Fact]
        public async Task AFinalityVote_FollowsTheFinalityGate_NotTheV2Gate()
        {
            TipAt(FinalityGate - 200);   // past the V2 gate, below the finality gate
            var below = Finality(FinalityGate - 100);

            AssertSigned(await Sign(below, _validator), below, _validator);
            AssertRefused(await Sign(Finality(FinalityGate), _validator));
        }

        [Theory]
        [InlineData("validator")]
        [InlineData("wallet")]
        public async Task AnOrdinaryMessage_IsStillSignedAboveTheGates(string who)
        {
            TipAt(FinalityGate + 500);

            foreach (var message in new[] { "hello", "I own this address 2026-12-10", "VFX_ATTEST_V2|not an attestation", "VFX_FINALITY_V1|nor a vote" })
                AssertSigned(await Sign(message, Key(who)), message, Key(who));
        }

        [Fact]
        public async Task AnUnknownAddress_IsStillAnsweredAsBefore()
        {
            TipAt(V2Gate + 10);

            Assert.Equal("ERROR - Account not associated with wallet.", await Sign("hello", "xNotInThisWallet"));
        }
    }
}
