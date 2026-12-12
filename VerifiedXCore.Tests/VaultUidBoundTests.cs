using System;
using System.IO;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's UID is made from its owner's address (FrostDkgAttestation.NewContractUid(owner)), and from
    /// Globals.VaultUidBoundHeight a creation is refused unless its UID was made for the address creating it. A front-runner
    /// that saw an owner's key ceremony created a vault under its UID first: the owner's creation then failed, and a node
    /// with no record of the vault handed out the front-runner's deposit address under that UID.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VaultUidBoundTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly long _priorBound = Globals.VaultUidBoundHeight;
        private readonly long _priorBurn = Globals.VaultBurnRuleHeight;
        private const string Owner = "xOwner0000000000000000000000000001";
        private const string FrontRunner = "xFrontRunner00000000000000000000001";

        public VaultUidBoundTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vault_uid_bound_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.VaultBurnRuleHeight = 1;
        }

        public void Dispose()
        {
            Globals.VaultUidBoundHeight = _priorBound;
            Globals.VaultBurnRuleHeight = _priorBurn;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Transaction Creation(string from) => new() { FromAddress = from, Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE };

        [Fact]
        public void AUidMadeForItsOwner_IsBoundToThatOwnerOnly()
        {
            var uid = FrostDkgAttestation.NewContractUid(Owner);
            Assert.Matches("^[0-9a-f]{32}:[0-9]+$", uid);                       // the same form as before
            Assert.True(FrostDkgAttestation.UidBoundTo(uid, Owner));
            Assert.False(FrostDkgAttestation.UidBoundTo(uid, FrontRunner));
            Assert.False(FrostDkgAttestation.UidBoundTo(FrostDkgAttestation.NewContractUid(), Owner));   // a random one
            var colon = uid.LastIndexOf(':');
            Assert.False(FrostDkgAttestation.UidBoundTo(uid[..colon] + ":" + (long.Parse(uid[(colon + 1)..]) + 1), Owner)); // another time
            Assert.False(FrostDkgAttestation.UidBoundTo(uid.ToUpperInvariant(), Owner));
            Assert.NotEqual(uid, FrostDkgAttestation.NewContractUid(Owner));   // two in one second differ
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AFrontRunnersCreationUnderAnOwnersUid_IsRefused_FromTheHeight(bool fromTheHeight)
        {
            Globals.VaultUidBoundHeight = fromTheHeight ? 100 : long.MaxValue;
            var uid = FrostDkgAttestation.NewContractUid(Owner);
            Assert.Null(LedgerIntegrityRules.VaultUidIsNew(Creation(Owner), uid, 100));
            var refusal = LedgerIntegrityRules.VaultUidIsNew(Creation(FrontRunner), uid, 100);
            if (fromTheHeight) Assert.Contains("made from its owner's address", refusal);
            else Assert.Null(refusal);
            // A random UID (as every UID was made before) is refused from the height, for anyone.
            var random = FrostDkgAttestation.NewContractUid();
            Assert.Equal(fromTheHeight, LedgerIntegrityRules.VaultUidIsNew(Creation(Owner), random, 100) != null);
            Assert.Null(LedgerIntegrityRules.VaultUidIsNew(Creation(FrontRunner), uid, 99));          // below the height
        }
    }
}
