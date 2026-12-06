using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator checks that it can reach its own ports. Checks that fail, however many in a row, do not stop it:
    /// its accounts stay validating, its validator records stay, the loop keeps checking, and the pass that finds the
    /// ports open carries on. Driven through the validator's own loop (ValidatorService.StartupValidators) with the
    /// port check and the waits replaced.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ValidatorSelfPortCheckTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly string _priorReportedIP = Globals.ReportedIP;
        private readonly bool _priorPortsOpened = Globals.PortsOpened;
        private readonly Func<string, int, bool> _priorCheck = ValidatorService.SelfPortCheck;
        private readonly (TimeSpan, TimeSpan, TimeSpan) _priorWaits = ValidatorService.StartupWaits;
        private const string Address = "xValidatorUnderTest";

        public ValidatorSelfPortCheckTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"selfport_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();

            AccountData.GetAccounts().InsertSafe(new Account { Address = Address, IsValidating = true, PublicKey = "pk", PrivateKey = "sk" });
            Validators.Validator.GetAll().InsertSafe(new Validators { Address = Address, UniqueName = "under-test" });
            Globals.ValidatorAddress = Address;
            Globals.ReportedIP = "203.0.113.7";
            Globals.PortsOpened = true;
            ValidatorService.StartupWaits = (TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));
        }

        public void Dispose()
        {
            ValidatorService.SelfPortCheck = _priorCheck;
            ValidatorService.StartupWaits = _priorWaits;
            Globals.ValidatorAddress = _priorValidatorAddress;
            Globals.ReportedIP = _priorReportedIP;
            Globals.PortsOpened = _priorPortsOpened;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static bool StillValidating() =>
            AccountData.GetAccounts().FindOne(x => x.Address == Address)?.IsValidating == true
            && Validators.Validator.GetAll().FindAll().Any(v => v.Address == Address);

        [Fact]
        public async Task ManyFailedChecksInARow_DoNotStopTheValidator_AndTheLoopKeepsChecking()
        {
            var passes = 0;
            var stateAtEachPass = new List<bool>();
            ValidatorService.SelfPortCheck = (host, port) =>
            {
                if (port == Globals.ValPort)
                {
                    stateAtEachPass.Add(StillValidating());
                    // Ten failed passes, well past the three after which the validator used to stop; then the test ends the loop.
                    if (++passes == 10) Globals.ValidatorAddress = "";
                }
                return false;
            };

            await ValidatorService.StartupValidators().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(10, passes);
            Assert.All(stateAtEachPass, Assert.True);
            Assert.True(StillValidating());
            Assert.False(Globals.PortsOpened);
        }

        [Fact]
        public async Task Heartbeats_StopWhileThePortsReadClosed_AndGoOnWhenTheyOpenAgain()
        {
            var priorLibrary = Globals.FrostFFIAvailable;
            Globals.FrostFFIAvailable = true;
            try
            {
                // A heartbeat of this validator is already waiting in the pool, which is as far as a send goes when
                // nothing stops it: it answers that the heartbeat is taken care of.
                TransactionData.GetPool().InsertSafe(new Transaction
                {
                    Hash = "waiting-heartbeat", FromAddress = Address, ToAddress = "Validator_Base",
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, Data = "{}",
                });

                Globals.PortsOpened = true;
                Assert.True(await VBTCValidatorHeartbeatService.SendHeartbeatTransaction());

                Globals.PortsOpened = false;
                Assert.False(await VBTCValidatorHeartbeatService.SendHeartbeatTransaction());

                Globals.PortsOpened = true;
                Assert.True(await VBTCValidatorHeartbeatService.SendHeartbeatTransaction());
            }
            finally { Globals.FrostFFIAvailable = priorLibrary; }
        }

        [Fact]
        public async Task ThePassThatFindsThePortsOpenAgain_CarriesOn()
        {
            var passes = 0;
            ValidatorService.SelfPortCheck = (host, port) =>
            {
                if (port == Globals.ValPort) passes++;
                if (passes <= 5) return false;
                // Open from the sixth pass; the loop is ended once that pass is through.
                if (port == Globals.FrostValidatorPort) Globals.ValidatorAddress = "";
                return true;
            };

            await ValidatorService.StartupValidators().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(6, passes);
            Assert.True(Globals.PortsOpened);
            Assert.True(StillValidating());
        }
    }
}
