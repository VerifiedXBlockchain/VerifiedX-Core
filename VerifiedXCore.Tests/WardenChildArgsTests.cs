using System.Linq;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>The warden starts its child node with each argument intact and logs no credential.</summary>
    public class WardenChildArgsTests
    {
        [Fact]
        public void EachArgument_ReachesTheChildWhole()
        {
            var info = WardenService.ChildStartInfo("dotnet", new[] { "VerifiedXCore.dll", "apitoken=two words", "encpass=p a=ss", "testnet" }, "/tmp");

            Assert.Equal(new[] { "VerifiedXCore.dll", "apitoken=two words", "encpass=p a=ss", "testnet" }, info.ArgumentList.ToArray());
            Assert.Equal("", info.Arguments);
        }

        /// <summary>The child is looked at every few seconds for as long as it runs: nothing of a look stays behind with the process.</summary>
        [Fact]
        public async System.Threading.Tasks.Task AChildLookedAtOften_KeepsOneWaitForItsEnd()
        {
            if (System.OperatingSystem.IsWindows()) return;
            using var child = System.Diagnostics.Process.Start("sleep", "60")!;
            try
            {
                var exited = child.WaitForExitAsync();
                for (var i = 0; i < 50; i++) Assert.False(await WardenService.EndedWithinAsync(child, exited, System.TimeSpan.FromMilliseconds(1)));
                var waits = (System.Delegate)typeof(System.Diagnostics.Process).GetField("_onExited", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(child)!;
                Assert.Single(waits.GetInvocationList());
            }
            finally { child.Kill(); }
            Assert.True(await WardenService.EndedWithinAsync(child, child.WaitForExitAsync(), System.TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public void TheLoggedArguments_HideTheCredentials()
        {
            var logged = WardenService.RedactCredentials(new[] { "apitoken=secret", "--encpass=pw", "testnet" }).ToArray();

            Assert.Equal(new[] { "apitoken=***", "encpass=***", "testnet" }, logged);
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoStartLine_LogsTheRawArguments()
        {
            var dir = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "VerifiedXCore", "Services", "WardenService.cs")))
                dir = dir.Parent;
            var source = System.IO.File.ReadAllText(System.IO.Path.Combine(dir!.FullName, "VerifiedXCore", "Services", "WardenService.cs"));

            Assert.DoesNotContain("string.Join(\" \", args)", source);
            Assert.DoesNotContain("string.Join(\" \", allArgs)", source);
        }
    }
}