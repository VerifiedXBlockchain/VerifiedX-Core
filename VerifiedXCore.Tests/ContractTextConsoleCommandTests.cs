using System;
using System.IO;
using System.Text;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Contract text is code, never a console command: a one-line body starting with '#' (such as "#load path") does not
    /// read a file or change the interpreter, whichever helper runs it. Only "#reset", which the helpers send themselves,
    /// still clears the interpreter's earlier submissions. The operator's console keeps every command.
    /// </summary>
    public class ContractTextConsoleCommandTests
    {
        private static string Packed(string text) =>
            Convert.ToBase64String(SmartContractUtility.Compress(Encoding.Unicode.GetBytes(text)));

        private static string ConsoleOutputOf(Action run)
        {
            var before = Console.Out;
            var captured = new StringWriter();
            Console.SetOut(captured);
            try { run(); }
            catch (Exception) { /* the helper's own failure on a body that is not a contract is not what is tested */ }
            finally { Console.SetOut(before); }
            return captured.ToString();
        }

        [Fact]
        public void AnEvolveHelper_GivenALoadCommandAsContractText_ReadsNoFile()
        {
            var missing = Path.Combine(Path.GetTempPath(), "vfx-load-" + Guid.NewGuid().ToString("N") + ".tr");
            var body = Packed("#load " + missing);

            var printed = ConsoleOutputOf(() => EvolvingFeature.GetNewSpecificState(body, 1).GetAwaiter().GetResult());
            printed += ConsoleOutputOf(() => EvolvingFeature.GetNewEvolveState(body).GetAwaiter().GetResult());
            printed += ConsoleOutputOf(() => EvolvingFeature.GetNewDevolveState(body).GetAwaiter().GetResult());

            Assert.DoesNotContain("file does not exist", printed);
            Assert.DoesNotContain(missing, printed);
        }

        [Fact]
        public void TheInterpreter_RunsNoConsoleCommandButReset_AndTheConsoleKeepsThemAll()
        {
            var script = Path.Combine(Path.GetTempPath(), "vfx-load-" + Guid.NewGuid().ToString("N") + ".tr");
            File.WriteAllText(script, "function Loaded() : string { return \"loaded\" }");
            try
            {
                var repl = new TrilliumRepl();
                Assert.Null(repl.Run("#load " + script));
                var call = repl.Run("Loaded()");
                Assert.True(call == null || call.Value == null, "a '#load' given as code defined the loaded file's function");

                // #reset still clears what was run before, as the evolve helpers expect.
                repl.Run("function Before() : string { return \"before\" }");
                Assert.Equal("before", repl.Run("Before()")!.Value!.ToString());
                repl.Run("#reset");
                var afterReset = repl.Run("Before()");
                Assert.True(afterReset == null || afterReset.Value == null);

                // The operator's console still loads a file.
                var console = new TrilliumRepl();
                console.RunConsoleCommand("#load " + script);
                Assert.Equal("loaded", console.Run("Loaded()")!.Value!.ToString());
            }
            finally { File.Delete(script); }
        }
    }
}
