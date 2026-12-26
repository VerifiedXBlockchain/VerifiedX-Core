using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's key ceremony is led by an account that holds, on chain, what the vault's creation costs (nothing is
    /// charged). And what a ceremony holds in memory on a validator is counted, with the room taken for what it is about
    /// to hold; what the rooms allow is tested in FrostCeremonyRoomSizeTests and through the routes in FrostDkgStartSignatureReuseTests.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostCeremonyMemoryTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly List<string> _sessions = new();

        public FrostCeremonyMemoryTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"ceremony_memory_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
        }

        public void Dispose()
        {
            foreach (var id in _sessions) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            Globals.FrostFFIAvailable = _priorLibrary;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // -----------------------------------------------------------------------------------------------------------
        // The leader's balance
        // -----------------------------------------------------------------------------------------------------------

        [Fact]
        public void The_leader_holds_what_the_largest_vault_creation_costs_and_nothing_is_charged()
        {
            Assert.Equal(0.00512M, FrostSessionStorage.MinDkgLeaderBalance); // 256 KB at 0.00002 VFX a KB
            Assert.Equal(VerifiedXCore.Services.FeeCalcService.CalculateFeeForBytes(Globals.MaxVbtcVaultTxSizeBytes), FrostSessionStorage.MinDkgLeaderBalance);

            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xFunded", Balance = FrostSessionStorage.MinDkgLeaderBalance, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "xShort", Balance = 0.001M, Nonce = 0 });

            Assert.Null(FrostSessionStorage.LeaderBalanceRefusal("xFunded"));
            Assert.Contains("nothing is charged", FrostSessionStorage.LeaderBalanceRefusal("xShort"));
            Assert.Contains("nothing is charged", FrostSessionStorage.LeaderBalanceRefusal("xMadeUpForTheOccasion"));
            Assert.Equal(FrostSessionStorage.MinDkgLeaderBalance, StateData.GetSpecificAccountStateTrei("xFunded")!.Balance); // nothing moved
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void The_start_route_asks_the_leader_balance_rule_for_every_vault_ceremony()
        {
            // The rule's production caller: the non-re-key branch of the start route's leader check.
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "VerifiedXCore", "Bitcoin", "FROST", "FrostStartup.cs"));
            Assert.Contains("string.IsNullOrEmpty(request.RekeyOf) ? FrostSessionStorage.LeaderBalanceRefusal(request.LeaderAddress)", source);
        }

        /// <summary>The repository holding this test file, wherever the build output is.</summary>
        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        // -----------------------------------------------------------------------------------------------------------
        // Memory all ceremonies hold
        // -----------------------------------------------------------------------------------------------------------

        private DKGSession Receiving()
        {
            var now = TimeUtil.GetTime();
            var s = new DKGSession
            {
                SessionId = $"receiving-{Guid.NewGuid():N}", SmartContractUID = "sc-receiving", LeaderAddress = "xLeader", LeaderSigned = false,
                ParticipantAddresses = new List<string> { "x1", "x2" }, StartTimestamp = now, LastProgressTimestamp = now, Round1SecretPackage = "secret",
            };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
            _sessions.Add(s.SessionId);
            return s;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ABodyKeepsItsBytes_OnlyARekeyKeepsItsPlaceDuringTheWait(bool rekey)
        {
            var session = Receiving();
            if (rekey) session.RekeyOf = "existing-vault";
            var start = session.StartTimestamp;
            var later = start + FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 1;
            Assert.Null(FrostSessionStorage.MakeRoomForDkgBody(session, 512, start, out var body));
            using (body)
            {
                Assert.True(FrostSessionStorage.DkgIsUnderWay(session, start));
                Assert.Equal(rekey, FrostSessionStorage.DkgIsUnderWay(session, later));
                Assert.Equal(rekey, FrostSessionStorage.DkgIsUnderWay(session, start + FrostSessionStorage.DKG_LEADER_CAP_WINDOW_SECONDS + 1));
                Assert.Equal(1, FrostSessionStorage.DkgReservedCount);
                Assert.Null(FrostSessionStorage.MakeRoomForDkgState(session, 256, later, out var step));
                using (step)
                {
                    Assert.True(FrostSessionStorage.DkgIsUnderWay(session, later));
                    step!.Answering();
                    step.Answering();
                    Assert.Equal(rekey, FrostSessionStorage.DkgIsUnderWay(session, later));
                    Assert.Equal(1, FrostSessionStorage.DkgReservedCount);
                }
                Assert.Equal(1, FrostSessionStorage.DkgReservedCount);
            }
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount);
            Assert.False(FrostSessionStorage.DkgIsUnderWay(session, later));
        }

        [Fact]
        public void ACreationThatFinishesAStepAfterTheRead_HasItsUsualProgressWindow()
        {
            var session = Receiving();
            var start = session.StartTimestamp;
            var later = start + FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 1;
            Assert.Null(FrostSessionStorage.MakeRoomForDkgBody(session, 512, start, out var body));
            using (body)
            {
                Assert.False(FrostSessionStorage.DkgIsUnderWay(session, later));
                Assert.Null(FrostSessionStorage.MakeRoomForDkgState(session, 256, later, out var step));
                using (step)
                {
                    FrostSessionStorage.MarkDkgStage(session, FrostSessionStorage.DkgStage.Round2, later);
                    step!.Answering();
                }
                Assert.True(FrostSessionStorage.DkgIsUnderWay(session, later + FrostSessionStorage.DKG_UNPROGRESSED_SECONDS));
                Assert.False(FrostSessionStorage.DkgIsUnderWay(session, later + FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 1));
            }
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount);
        }

        [Fact]
        public void Room_taken_for_a_ceremony_is_given_back_once_and_holds_its_place_until_then()
        {
            var now = TimeUtil.GetTime();
            var session = Receiving();
            Assert.Null(FrostSessionStorage.MakeRoomForDkgState(session, 100_000, now, out var first));
            Assert.Null(FrostSessionStorage.MakeRoomForDkgState(session, 0, now, out var second)); // for no bytes: nothing to hold
            Assert.Equal(1, FrostSessionStorage.DkgReservedCount);
            var later = now + FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 1;

            first!.Dispose();
            first.Dispose(); // giving it back twice gives back nothing more
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount);
            Assert.True(FrostSessionStorage.DkgIsUnderWay(session, later)); // the other is still held
            second!.Dispose();
            Assert.False(FrostSessionStorage.DkgIsUnderWay(session, later));
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void The_rounds_give_back_taken_room_as_soon_as_the_state_is_kept()
        {
            // Production callers: the room is given back where the state is stored, before the answer is written.
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "VerifiedXCore", "Bitcoin", "FROST", "FrostStartup.cs"));
            var stored = source.IndexOf("FrostSessionStorage.MarkDkgStage(session, FrostSessionStorage.DkgStage.Round2);", StringComparison.Ordinal);
            Assert.True(stored > 0);
            Assert.InRange(source.IndexOf("round2Reserved?.Dispose();", stored, StringComparison.Ordinal) - stored, 1, 200);
            var kept = source.IndexOf("var round1Kept = session.Round1Commitments.TryAdd", StringComparison.Ordinal);
            Assert.InRange(source.IndexOf("round1Reserved?.Dispose();", kept, StringComparison.Ordinal) - kept, 1, 200);
        }

        [Fact]
        public void What_a_ceremony_holds_counts_its_commitments_shares_and_secrets()
        {
            var s = new DKGSession { Round1SecretPackage = new string('s', 100), Round2Secret = new string('r', 50), GeneratedSharesJson = new string('g', 200) };
            s.Round1Commitments["x1"] = new string('c', 1000);
            s.ReceivedSharesJson["x2"] = new string('h', 300);
            // Seven texts (two of them the tables' keys), each with what a kept text holds beside its characters, and the session itself.
            Assert.Equal(FrostSessionStorage.DkgSessionBaseBytes + 2L * (100 + 50 + 200 + 1000 + 300 + 2 + 2) + 7 * FrostSessionStorage.DkgTextOverheadBytes,
                FrostSessionStorage.DkgHeldBytes(s));
        }
    }
}
