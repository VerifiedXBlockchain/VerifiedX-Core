using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SeatRolesHeight a public vault's cancellation voters are counted from the seats in force at the block: its key
    /// holders that are seats, or every seat for a vault with no holder list. An S3C vault's voters are its owner's
    /// validators, never seats, and keep the active-set rule. VBTCCancellationVoting.ActiveVoters is what the vote's
    /// validation and its tally both read.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SeatCancellationVotersTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);

        public SeatCancellationVotersTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"seatvoters_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.SeatPopulationHeight = 0;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatRolesHeight = 500;
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = 400, Members = new List<string> { "xA", "xB", "xC", "xD" }, Reference = 4 });
        }

        public void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = _prior;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Vault(string uid, IEnumerable<string>? holders, bool isS3C = false) =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = "xMinter", OwnerAddress = "xMinter",
                ContractData = VbtcTestContracts.VaultContractData(uid, "xMinter", "bc1qexample", isS3C: isS3C, snapshot: holders),
            });

        [Fact]
        public void APublicVaultsVoters_AreItsHoldersThatAreSeats()
        {
            Vault("v:1", new[] { "xA", "xB", "xGone" });
            Assert.Equal(new[] { "xA", "xB" }, VBTCCancellationVoting.ActiveVoters("v:1", 499).OrderBy(a => a, StringComparer.Ordinal));
        }

        [Fact]
        public void BelowTheHeight_TheActiveSetRuleHolds()
        {
            Vault("v:1", new[] { "xA", "xB", "xGone" });
            Assert.Empty(VBTCCancellationVoting.ActiveVoters("v:1", 498));    // nobody active in the registry here
        }

        [Fact]
        public void AnS3CVaultsVoters_KeepTheActiveSetRule()
        {
            Vault("s:1", new[] { "xA", "xOwnersValidator" }, isS3C: true);
            Assert.Empty(VBTCCancellationVoting.ActiveVoters("s:1", 499));    // not judged against the seats: nobody active
        }
    }
}
