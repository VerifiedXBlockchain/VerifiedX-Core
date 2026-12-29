using System;
using System.IO;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a caster shows of its round on the screen never ends the round. On Windows a node without a console (a service, or
    /// output that is redirected, as in a test process) cannot move the cursor, clear the screen or ask how wide it is.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CasterScreenOutputTests : IDisposable
    {
        private readonly (bool Log, bool Stop, bool StopVal, TextWriter Out) _prior = (Globals.CasterLogEnabled, Globals.StopConsoleOutput, Globals.StopValConsoleOutput, Console.Out);
        private readonly StringWriter _shown = new();

        public CasterScreenOutputTests()
        {
            (Globals.CasterLogEnabled, Globals.StopConsoleOutput, Globals.StopValConsoleOutput) = (true, false, false);
            Console.SetOut(_shown);
        }

        public void Dispose()
        {
            Console.SetOut(_prior.Out);
            (Globals.CasterLogEnabled, Globals.StopConsoleOutput, Globals.StopValConsoleOutput) = (_prior.Log, _prior.Stop, _prior.StopVal);
        }

        [Fact]
        public void ARoundsStep_IsShownWithoutAConsole()
        {
            new CasterRoundAudit(77).AddStep("Generating proofs", true);
            Assert.Contains("Block Height: 77", _shown.ToString());
            Assert.Contains("Step Message: Generating proofs", _shown.ToString());
        }

        [Fact]
        public void AValidatorsLines_AreShownWithoutAConsole()
        {
            ConsoleWriterService.Clear();
            ConsoleWriterService.OutputVal("one");
            ConsoleWriterService.OutputValCaster("two");
            Assert.Contains("one", _shown.ToString());
            Assert.Contains("two", _shown.ToString());
        }
    }
}
